"""Wall art for the prisms: the Unity bake on the headless Linux player (REQ-0018 D3) with a per-unit cache (D4).

Cache entry `<cache>/renders/<key>/{front,left,back,right}.png` (RGBA, transparent, supersampled), `face.png`,
`meta.json`; key = SHA-256 over (renderer version, player build id, avatar content hash or stand-in id+slot, pose
hash, dpi, supersampling). A unit is rendered again only when one of these changes. Only one render runs on the host
at a time (flock on `<cache>/render.lock`; a second caller waits).

The placeholder renderer (`views.placeholder_views`) needs no GPU and exists for tests and the web E2E.
"""
from __future__ import annotations

import fcntl
import hashlib
import json
import os
import shutil
import subprocess
import tempfile
import time
from pathlib import Path

import cv2
import numpy as np

from . import provenance, views
from .units import canonical_pose, file_hash, pose_hash

RENDER_VERSION = "prism-bake/1"
SIDES = ("front", "left", "back", "right")
DEFAULT_PLAYER = Path.home() / "class_tensei_state" / "builds" / "unity-latest" / "Tensei.x86_64"
DEFAULT_CACHE = Path.home() / "class_tensei_state" / "cache" / "prism"


def player_id(player: Path) -> str:
    dll = Path(player).parent / "Tensei_Data" / "Managed" / "Tensei.Cinematics.dll"
    return file_hash(dll) or "unknown"


def unit_key(u: dict, renderer: str, pid: str, dpi: int, ss: int) -> str:
    avatar = f"vrm:{file_hash(u['vrm'])}" if u.get("vrm") else f"standin:{u['id']}:{int(u['marker_id'])}"
    raw = json.dumps([RENDER_VERSION, renderer, pid, avatar, pose_hash(u.get("pose")), dpi, ss])
    return hashlib.sha256(raw.encode()).hexdigest()[:32]


def _private_dir(p: Path) -> Path:
    p.mkdir(parents=True, exist_ok=True)
    try:
        os.chmod(p, 0o700)
    except OSError:
        pass
    return p


def render_units(units: list[dict], renderer: str = "unity", cache: Path = DEFAULT_CACHE, player: Path = DEFAULT_PLAYER,
                 dpi: int = 300, ss: int = 2, progress=None, timeout_s: int = 1800) -> dict:
    """{unit id: {"art": {side: path}, "face": path, "meta": dict, "cached": bool}} — or {"failed": reason} for a
    unit whose VRM the player could not load (REQ-0019 D4: reported per unit, never printed as the stand-in)."""
    cache = _private_dir(Path(cache))
    rdir = _private_dir(cache / "renders")
    pid = player_id(player) if renderer == "unity" else "placeholder"
    out, todo = {}, []
    for u in units:
        k = unit_key(u, renderer, pid, dpi, ss)
        d = rdir / k
        if (d / "meta.json").is_file() and all((d / f"{s}.png").is_file() for s in SIDES):
            if u.get("vrm"):   # entries cached before the provenance tag existed (REQ-0018) get it now
                for f in list(d.glob("*.png")):
                    if not provenance.is_tagged(f):
                        provenance.tag_png(f)
            out[u["id"]] = _entry(d, cached=True)
        else:
            todo.append((u, k))
    if not todo:
        return out
    if renderer == "placeholder":
        for u, k in todo:
            v = views.placeholder_views(int(u["marker_id"]) + 1, dpi, ss, label=u["id"])
            tmp = Path(tempfile.mkdtemp(dir=rdir, prefix=".tmp-"))
            for s in SIDES:
                cv2.imwrite(str(tmp / f"{s}.png"), cv2.cvtColor(v[s], cv2.COLOR_RGBA2BGRA))
            cv2.imwrite(str(tmp / "face.png"), cv2.cvtColor(views.placeholder_face(int(u["marker_id"]) + 1), cv2.COLOR_RGB2BGR))
            (tmp / "meta.json").write_text(json.dumps({"renderer": "placeholder", "pose": canonical_pose(u.get("pose")),
                                                       "id": u["id"], "dpi": dpi, "ss": ss, "private": bool(u.get("vrm"))}))
            if u.get("vrm"):
                for f in list(tmp.glob("*.png")):
                    provenance.tag_png(f)
            _commit(tmp, rdir / k)
            out[u["id"]] = _entry(rdir / k, cached=False)
        return out
    with open(cache / "render.lock", "w") as lk:
        if progress:
            progress(0.05, "描画の順番待ち（同時に1件だけ描画します）")
        fcntl.flock(lk, fcntl.LOCK_EX)
        # another job may have rendered some of them while we waited
        still = [(u, k) for u, k in todo if not ((rdir / k) / "meta.json").is_file()]
        for u, k in todo:
            if (u, k) not in still:
                out[u["id"]] = _entry(rdir / k, cached=True)
        if still:
            failed = _unity_bake(still, rdir, Path(player), dpi, ss, progress, timeout_s)
            for u, k in still:
                out[u["id"]] = {"failed": failed[u["id"]]} if u["id"] in failed else _entry(rdir / k, cached=False)
    return out


def _entry(d: Path, cached: bool) -> dict:
    return {"art": {s: str(d / f"{s}.png") for s in SIDES}, "face": str(d / "face.png"),
            "meta": json.loads((d / "meta.json").read_text()), "cached": cached, "dir": str(d)}


def _commit(tmp: Path, dst: Path):
    if dst.exists():
        shutil.rmtree(tmp, ignore_errors=True)
        return
    os.chmod(tmp, 0o700)
    tmp.rename(dst)


def _unity_bake(todo, rdir: Path, player: Path, dpi: int, ss: int, progress, timeout_s: int):
    if not player.is_file():
        raise FileNotFoundError(f"Unity player not found: {player}")
    work = Path(tempfile.mkdtemp(dir=rdir, prefix=".bake-"))
    os.chmod(work, 0o700)
    try:
        roster = {"options": {"mode": "prism", "dpi": dpi, "supersample": ss, "light": "camera"},
                  "units": [{"id": u["id"], "display_name": u.get("display_name", u["id"]), "marker_id": int(u["marker_id"]),
                             "slot": int(u["marker_id"]), "vrm": u.get("vrm"), "pose": canonical_pose(u.get("pose"))}
                            for u, _ in todo]}
        (work / "roster.json").write_text(json.dumps(roster, ensure_ascii=False))
        log = work / "player.log"
        cmd = ["xvfb-run", "-a", "-s", "-screen 0 1280x1024x24 -nolisten tcp", "timeout", str(timeout_s), str(player),
               "-force-vulkan", "-screen-fullscreen", "0", "-screen-width", "1280", "-screen-height", "1024",
               "-logFile", str(log), "--tensei-bake-avatars", str(work / "roster.json"), str(work / "out")]
        if progress:
            progress(0.1, f"Unity で {len(todo)} 体を描画中")
        t0 = time.time()
        p = subprocess.Popen(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, start_new_session=True)
        n = len(todo)
        while p.poll() is None:
            time.sleep(1.0)
            done = len(list((work / "out" / "art").glob("*/left.png"))) if (work / "out" / "art").is_dir() else 0
            if progress:
                progress(0.1 + 0.7 * done / max(1, n), f"Unity で描画中（{done}/{n} 体）")
            if time.time() - t0 > timeout_s + 30:
                os.killpg(p.pid, 9)
                raise TimeoutError("Unity bake timed out")
        man_p = work / "out" / "manifest.json"
        if p.returncode != 0 or not man_p.is_file():   # REQ-0023: a non-zero exit fails the bake even with a manifest
            tail = log.read_text(errors="replace")[-3000:] if log.is_file() else ""
            what = "no manifest" if not man_p.is_file() else "manifest written but the player did not exit cleanly"
            raise RuntimeError(f"Unity bake failed (exit {p.returncode}): {what}. Log tail:\n{tail}")
        man = json.loads(man_p.read_text())
        entries = {e["id"]: e for e in man["students"]}
        failed = {}
        for u, k in todo:
            e = entries.get(u["id"])
            if e is None:
                failed[u["id"]] = "描画されませんでした"
                continue
            if u.get("vrm") and e.get("source") != "vrm":
                failed[u["id"]] = "VRMを読み込めませんでした（壊れているか、対応していない形式です）"
                continue
            if canonical_pose(e.get("pose")) != canonical_pose(u.get("pose")):
                raise RuntimeError(f"{u['id']}: the player applied another pose: {e.get('pose')} (asked {u.get('pose')})")
            tmp = Path(tempfile.mkdtemp(dir=rdir, prefix=".tmp-"))
            for s in SIDES:
                src = work / "out" / e["art"][s]
                im = cv2.imread(str(src), cv2.IMREAD_UNCHANGED)
                if im is None or im.shape[2] != 4:
                    raise RuntimeError(f"{u['id']}/{s}: bad render {src}")
                shutil.copyfile(src, tmp / f"{s}.png")
            shutil.copyfile(work / "out" / e["face"], tmp / "face.png")
            meta = {"renderer": "unity", "player": player_id(player), "id": u["id"], "dpi": dpi, "ss": ss,
                    "pose": canonical_pose(u.get("pose")), "source": e.get("source"), "fit": e.get("fit"),
                    "figure_height_m": e.get("figure_height_m"), "px_per_m": e.get("px_per_m"), "vrm": e.get("vrm"),
                    "private": bool(u.get("vrm"))}
            (tmp / "meta.json").write_text(json.dumps(meta, ensure_ascii=False))
            if u.get("vrm"):
                for f in list(tmp.glob("*.png")):
                    provenance.tag_png(f)
            _commit(tmp, rdir / k)
        return failed
    finally:
        shutil.rmtree(work, ignore_errors=True)


def load_art(entry: dict, dpi: int, bg=(255, 255, 255)) -> dict:
    """Cache entry -> {side: RGB uint8 30 x 100 mm at dpi} (flattened on bg, area-downscaled)."""
    return {s: views.prepare_art(entry["art"][s], dpi, bg) for s in SIDES}


def stats_ok(art: dict) -> list[str]:
    """Sanity checks on rendered wall art: a figure is present, nothing touches the side/top edges (cropped)."""
    errs = []
    for s, im in art.items():
        a = np.asarray(im)
        if a.ndim != 3:
            errs.append(f"{s}: not RGB")
            continue
        ink = np.any(a < 235, axis=2)
        if ink.mean() < 0.02:
            errs.append(f"{s}: no figure")
        if ink[0].any() or ink[:, 0].mean() > 0.01 or ink[:, -1].mean() > 0.01:
            errs.append(f"{s}: figure touches the edge (cropped)")
    return errs
