"""CLI of the prism pipeline (REQ-0018): `tools/prism/prism.sh <command> ...` (= python -m tensei_vision.prism).

  fixture-units --roster R --content C [--vrm id=path ...] [--extra id:marker:name[:vrm] ...] --out units.json
  plan   --units U --ids "1,3,5-9" [layout options]                -> JSON (selection, errors, sheets, pages)
  make   --units U --ids ... --out job.pdf [--renderer unity|placeholder] [--player P] [--cache D] [--dpi 300]
         [--previews DIR] [--faces-dir DIR] [--progress] [--verify] [layout options]
  verify job.pdf [--raster] [--physical] [--out DIR]
  faces  --units U [--ids all] --faces-dir DIR [--renderer ...]   -> thumbnails for /admin/prism (REQ-0019)
  folds                                                            -> fold simulation report
layout options: --margin 5 --gap 3 --guide on|off --paper auto|portrait|landscape --no-share-cuts

Machine-readable output: progress lines `PROGRESS <0..1> <message>` and one final line `RESULT <json>` on stdout.
Exit code 0 = success, 2 = bad input (errors in the RESULT), 1 = failure.
"""
from __future__ import annotations

import argparse
import json
import shutil
import subprocess
import sys
import time
from pathlib import Path


def _layout_args(p):
    p.add_argument("--margin", type=float, default=5.0)
    p.add_argument("--gap", type=float, default=3.0)
    p.add_argument("--guide", choices=["on", "off"], default="on")
    p.add_argument("--paper", choices=["auto", "portrait", "landscape"], default="auto")
    p.add_argument("--no-share-cuts", action="store_true")


def _result(obj, code=0):
    print("RESULT " + json.dumps(obj, ensure_ascii=False), flush=True)
    return code


def _progress_fn(enabled):
    def f(frac, msg):
        if enabled:
            print(f"PROGRESS {frac:.3f} {msg}", flush=True)
    return f


def cmd_fixture_units(a):
    from .units import fixture_units, write_units
    vrm = dict(v.split("=", 1) for v in a.vrm or [])
    extra = []
    for e in a.extra or []:
        parts = e.split(":")
        extra.append({"id": parts[0], "marker_id": int(parts[1]), "display_name": parts[2] if len(parts) > 2 else parts[0],
                      "vrm": parts[3] if len(parts) > 3 and parts[3] else None})
    units = fixture_units(Path(a.roster), Path(a.content) if a.content else None, vrm, extra)
    write_units(units, Path(a.out))
    return _result({"ok": True, "units": len(units), "out": a.out})


def _select(a):
    from .units import load_units, parse_ids
    units = load_units(Path(a.units))
    sel, errs = parse_ids(a.ids, units)
    return units, sel, errs


def _split_unavailable(sel):
    """REQ-0019 D4: units whose avatar cannot be used are left out with a Japanese warning; the rest prints."""
    ok = [u for u in sel if not u.get("unavailable")]
    warn = [f"{u['display_name']}（{u['id']}・マーカー{u['marker_id']}）は使えないため除きました：{u['unavailable']}"
            for u in sel if u.get("unavailable")]
    return ok, warn


def cmd_plan(a):
    from .pack import plan_job
    try:
        units, sel, errs = _select(a)
    except Exception as e:  # noqa: BLE001
        return _result({"ok": False, "errors": [f"ユニットの一覧を読めません：{e}"]}, 2)
    if errs:
        return _result({"ok": False, "errors": errs, "selected": [u["id"] for u in sel]}, 2)
    sel, warn = _split_unavailable(sel)
    if not sel:
        return _result({"ok": False, "errors": warn + ["印刷できるユニットがありません。"], "warnings": warn}, 2)
    plan = plan_job(len(sel), a.margin, a.gap, a.paper, a.guide == "on", not a.no_share_cuts)
    return _result({"ok": True, "errors": [], "warnings": warn, "plan": plan,
                    "selected": [{"id": u["id"], "display_name": u["display_name"], "marker_id": u["marker_id"]} for u in sel]})


def cmd_make(a):
    from . import compose, render, verify
    from .pack import plan_job
    prog = _progress_fn(a.progress)
    try:
        units, sel, errs = _select(a)
    except Exception as e:  # noqa: BLE001
        return _result({"ok": False, "errors": [f"ユニットの一覧を読めません：{e}"]}, 2)
    if errs:
        return _result({"ok": False, "errors": errs}, 2)
    sel, warn = _split_unavailable(sel)
    if not sel:
        return _result({"ok": False, "errors": warn + ["印刷するユニットがありません。"]}, 2)
    t0 = time.time()
    prog(0.02, f"{len(sel)} 体の画像を準備")
    ents = render.render_units(sel, a.renderer, Path(a.cache), Path(a.player), a.dpi, a.ss, progress=prog)
    for u in [u for u in sel if "failed" in ents[u["id"]]]:
        warn.append(f"{u['display_name']}（{u['id']}・マーカー{u['marker_id']}）は除きました：{ents[u['id']]['failed']}")
    sel = [u for u in sel if "failed" not in ents[u["id"]]]
    if not sel:
        return _result({"ok": False, "errors": warn + ["印刷できるユニットがありません。"]}, 1)
    prog(0.82, "PDF を作成中")
    pieces = []
    for u in sel:
        art = render.load_art(ents[u["id"]], a.dpi)
        for e in render.stats_ok(art):
            warn.append(f"{u['id']}: {e}")
        pieces.append(compose.Piece(u["id"], u["display_name"], int(u["marker_id"]), art, private=bool(u.get("vrm"))))
    out = Path(a.out)
    layout = compose.compose(pieces, out, a.margin, a.gap, a.paper, a.guide == "on", not a.no_share_cuts)
    if a.faces_dir:
        fd = Path(a.faces_dir)
        fd.mkdir(parents=True, exist_ok=True)
        for u in sel:
            shutil.copyfile(ents[u["id"]]["face"], fd / f"{u['id']}.png")
    previews = []
    if a.previews:
        pd = Path(a.previews)
        pd.mkdir(parents=True, exist_ok=True)
        subprocess.run(["pdftoppm", "-r", "110", "-png", str(out), str(pd / out.stem)], check=True)
        previews = sorted(str(p) for p in pd.glob(out.stem + "-*.png"))
        if any(pc.private for pc in pieces):
            from .provenance import tag_png
            for f in previews:
                tag_png(f)
    res = {"ok": True, "pdf": str(out), "layout": str(out) + ".layout.json", "pages": layout["page_count"],
           "sheets": layout["sheets"], "per_sheet": layout["per_sheet"], "orientation": layout["orientation"],
           "guide": layout["plan"]["guide"], "pieces": [u["id"] for u in sel],
           "rendered": sum(0 if e["cached"] else 1 for e in ents.values()), "cached": sum(1 if e["cached"] else 0 for e in ents.values()),
           "warnings": warn, "seconds": round(time.time() - t0, 1), "previews": previews}
    if a.verify:
        prog(0.9, "PDF を検査中")
        chk = verify.check_pdf(out, layout)
        res["check"] = {"ok": chk["ok"], "errors": chk["errors"][:20], "checks": chk["checks"]}
        res["ok"] = chk["ok"]
    prog(1.0, "完了")
    return _result(res, 0 if res["ok"] else 1)


def cmd_faces(a):
    """Thumbnails for the admin page (REQ-0019 D5): render (cached) and copy `<id>.png` into --faces-dir."""
    from . import render
    prog = _progress_fn(a.progress)
    try:
        units, sel, errs = _select(a)
    except Exception as e:  # noqa: BLE001
        return _result({"ok": False, "errors": [f"ユニットの一覧を読めません：{e}"]}, 2)
    if errs:
        return _result({"ok": False, "errors": errs}, 2)
    sel, warn = _split_unavailable(sel)
    fd = Path(a.faces_dir)
    fd.mkdir(parents=True, exist_ok=True)
    done = []
    if sel:
        ents = render.render_units(sel, a.renderer, Path(a.cache), Path(a.player), a.dpi, a.ss, progress=prog)
        for u in sel:
            e = ents[u["id"]]
            if "failed" in e:
                warn.append(f"{u['id']}: {e['failed']}")
                continue
            tmp = fd / f".{u['id']}.png.tmp"
            shutil.copyfile(e["face"], tmp)
            tmp.replace(fd / f"{u['id']}.png")
            done.append(u["id"])
    prog(1.0, "完了")
    return _result({"ok": True, "faces": done, "warnings": warn})


def cmd_verify(a):
    from . import verify
    pdf = Path(a.pdf)
    rep = {"pdf": verify.check_pdf(pdf)}
    if a.raster:
        rep["raster"] = verify.raster_roundtrip(pdf, work=Path(a.out) / "raster" if a.out else None)
    if a.physical:
        rep["physical"] = verify.physical_roundtrip(pdf, out_dir=Path(a.out) / "physical" if a.out else None)
    ok = rep["pdf"]["ok"] and rep.get("raster", {"ok": True})["ok"] and rep.get("physical", {"ok": True})["ok"]
    rep["ok"] = ok
    if a.out:
        Path(a.out).mkdir(parents=True, exist_ok=True)
        (Path(a.out) / "verify.json").write_text(json.dumps(rep, ensure_ascii=False, indent=1, default=str))
    return _result(rep, 0 if ok else 1)


def cmd_folds(a):
    from . import verify
    rep = verify.fold_report()
    return _result(rep, 0 if rep["ok"] else 1)


def main(argv=None) -> int:
    from .render import DEFAULT_CACHE, DEFAULT_PLAYER
    ap = argparse.ArgumentParser(prog="prism", description="キャラ角柱（駒の展開図）PDF")
    sub = ap.add_subparsers(dest="cmd", required=True)
    p = sub.add_parser("fixture-units")
    p.add_argument("--roster", required=True)
    p.add_argument("--content")
    p.add_argument("--vrm", action="append")
    p.add_argument("--extra", action="append")
    p.add_argument("--out", required=True)
    p = sub.add_parser("plan")
    p.add_argument("--units", required=True)
    p.add_argument("--ids", required=True)
    _layout_args(p)
    p = sub.add_parser("make")
    p.add_argument("--units", required=True)
    p.add_argument("--ids", required=True)
    p.add_argument("--out", required=True)
    p.add_argument("--renderer", choices=["unity", "placeholder"], default="unity")
    p.add_argument("--player", default=str(DEFAULT_PLAYER))
    p.add_argument("--cache", default=str(DEFAULT_CACHE))
    p.add_argument("--dpi", type=int, default=300)
    p.add_argument("--ss", type=int, default=2)
    p.add_argument("--previews")
    p.add_argument("--faces-dir")
    p.add_argument("--progress", action="store_true")
    p.add_argument("--verify", action="store_true")
    _layout_args(p)
    p = sub.add_parser("verify")
    p.add_argument("pdf")
    p.add_argument("--raster", action="store_true")
    p.add_argument("--physical", action="store_true")
    p.add_argument("--out")
    p = sub.add_parser("faces")
    p.add_argument("--units", required=True)
    p.add_argument("--ids", default="all")
    p.add_argument("--faces-dir", required=True)
    p.add_argument("--renderer", choices=["unity", "placeholder"], default="unity")
    p.add_argument("--player", default=str(DEFAULT_PLAYER))
    p.add_argument("--cache", default=str(DEFAULT_CACHE))
    p.add_argument("--dpi", type=int, default=300)
    p.add_argument("--ss", type=int, default=2)
    p.add_argument("--progress", action="store_true")
    sub.add_parser("folds")
    a = ap.parse_args(argv)
    try:
        return {"fixture-units": cmd_fixture_units, "plan": cmd_plan, "make": cmd_make, "verify": cmd_verify, "faces": cmd_faces,
                "folds": cmd_folds}[a.cmd](a)
    except Exception as e:  # noqa: BLE001 - the caller (server job) gets the reason
        import traceback
        traceback.print_exc(file=sys.stderr)
        return _result({"ok": False, "errors": [f"{type(e).__name__}: {e}"]}, 1)


if __name__ == "__main__":
    sys.exit(main())
