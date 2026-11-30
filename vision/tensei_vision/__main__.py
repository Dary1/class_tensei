"""CLI: python -m tensei_vision <command> ...

serve            run the FastAPI service (127.0.0.1:8931)
render-refs      write the fiducial reference PNGs/JSON for Unity
printables       write the real-size A4 PDFs (marker sheets, piece nets, calibration target)
calib-target     write the calibration target PDF and the full-screen target PNG
calibrate        lens calibration from a directory of captured images
mount-check      mounting check from captured scan-screen images
sim-eval         run the simulation accuracy evaluation (default CI subset)
"""
from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

import cv2
import numpy as np

HERE = Path(__file__).resolve().parent
REPO = HERE.parent.parent

CI_SUBSET = None  # computed from scenario flags


def _git_commit() -> str:
    try:
        return subprocess.run(["git", "-C", str(REPO), "rev-parse", "--short", "HEAD"], capture_output=True, text=True).stdout.strip()
    except Exception:
        return ""


def cmd_serve(a):
    import uvicorn
    from .service import VisionService, create_app
    src = json.loads(a.source_json) if a.source_json else None
    svc = VisionService(Path(a.state) if a.state else None, source_override=src)
    uvicorn.run(create_app(svc), host=a.host, port=a.port, log_level="info")


def cmd_render_refs(a):
    from .fiducials import write_references
    for p in write_references(Path(a.out), a.fid_white):
        print(p)


def cmd_printables(a):
    from .printables import write_all
    for p in write_all(Path(a.out)):
        print(p)


def cmd_calib_target(a):
    from . import calib
    from .printables import calib_target_pdf
    out = Path(a.out)
    out.mkdir(parents=True, exist_ok=True)
    print(calib_target_pdf(out / "calibration_target_charuco_a4.pdf"))
    p = out / "calibration_screen_target_3840x2160.png"
    cv2.imwrite(str(p), calib.screen_target_image())
    print(p)


def cmd_calibrate(a):
    from . import calib
    from .geometry import Geometry
    geo = Geometry(sheet_thickness_mm=a.sheet_t, sheet_index=a.sheet_n, pitch_mm=a.pitch)
    views, size = [], None
    for p in sorted(Path(a.images).iterdir()):
        img = cv2.imread(str(p), cv2.IMREAD_GRAYSCALE)
        if img is None:
            continue
        size = (img.shape[1], img.shape[0])
        for kind in ("a4", "screen"):
            v = calib.detect_view(img, kind, geo.pitch_mm)
            if v is not None:
                views.append(v)
                print(f"{p.name}: {kind} {len(v.obj)} corners")
    intr, info = calib.calibrate(views, size, geo)
    calib.save_intrinsics(Path(a.out), intr, info)
    print(json.dumps({"rms_px": info["rms_px"], "views": info["views"], "out": a.out}))


def cmd_mount_check(a):
    from . import calib
    from .detect import Detector
    from .geometry import Geometry
    from .scan import ScanAccumulator
    from .service import VisionService
    intr = calib.load_intrinsics(Path(a.intrinsics))
    geo = Geometry(piece_top_mm=a.piece_top, sheet_thickness_mm=a.sheet_t)
    det = Detector()
    acc = ScanAccumulator(intr, geo)
    for p in sorted(Path(a.images).iterdir()):
        img = cv2.imread(str(p))
        if img is not None:
            acc.add(det.detect(img))
    bp = VisionService._median_pose(None, acc)
    if bp is None:
        print(json.dumps({"ok": False, "advice": ["基準マーカーが2個以上見えません。"]}, ensure_ascii=False))
        return 1
    rep = calib.mount_check(bp.pose, intr, geo, bp.reproj_px, bp.fid_ids)
    print(json.dumps(rep, ensure_ascii=False, indent=1))


def cmd_sim_eval(a):
    cv2.setNumThreads(1)
    from .sim.pool import term_as_exit
    term_as_exit()   # SIGTERM unwinds run_eval, so the worker pool is shut down (REQ-0017)
    from .sim.evaluate import markdown_report, run_eval
    from .sim.scenarios import SCENARIOS
    if a.scenarios:
        names = a.scenarios.split(",")
    elif a.subset == "ci":
        names = [n for n, s in SCENARIOS.items() if s.ci]
    else:
        names = list(SCENARIOS)
    seeds = [int(s) for s in a.seeds.split(",")]
    out = Path(a.out)
    rep = run_eval(names, seeds, out, workers=a.workers, detect_scale=a.detect_scale)
    rep["generated"] = datetime.now(timezone.utc).astimezone().isoformat(timespec="seconds")
    rep["commit"] = _git_commit()
    rep["subset"] = a.subset if not a.scenarios else "custom"
    rep["seeds"] = seeds
    rep["limits"] = limits_from(rep)
    (out / "accuracy_report.json").write_text(json.dumps(rep, indent=1, ensure_ascii=False))
    (out / "accuracy_report.md").write_text(markdown_report(rep, "Vision simulation accuracy report"))
    o = rep["overall"]
    print(json.dumps({"targets": o["targets"], "false_ok": o["false_ok_total"], "exceptions": len(rep["exceptions"]),
                      "elapsed_s": rep["elapsed_s"]}, indent=1))
    return 0 if not rep["exceptions"] else 2


def cmd_coverage_table(a):
    from .calib import coverage_table
    cv2.setNumThreads(2)
    from .geometry import Geometry, Intrinsics, focal_from_diag_fov
    from .sim.scenarios import CAMERAS
    lenses = {}
    for fov in (95.0, 88.0):
        f = focal_from_diag_fov(3840, 2160, fov)
        lenses[f"pinhole{fov:.0f}"] = Intrinsics(np.array([[f, 0, 1919.5], [0, f, 1079.5], [0, 0, 1]]), np.zeros(5), 3840, 2160)
    lenses["sim_cam95"] = CAMERAS["cam95"].intrinsics()
    lenses["sim_cam88"] = CAMERAS["cam88"].intrinsics()
    heights = [int(h) for h in a.heights.split(",")]
    rows = coverage_table(lenses, heights, Geometry(piece_top_mm=a.piece_top), tolerance=(a.tol_mm, a.tol_deg))
    if a.json:
        Path(a.json).write_text(json.dumps(rows, indent=1))
    print(f"| lens | camera height mm | image long side along | min piece-centre distance from edge, ideal mount (mm) |"
          f" with +-{a.tol_mm:g} mm / +-{a.tol_deg:g} deg mount error (mm) | marker px centre / corner |")
    print("|---|---|---|---|---|---|")
    for r in rows:
        print(f"| {r['lens']} | {r['height_mm']} | {'board x' if r['yaw_deg'] == 0 else 'board y'} | {r['ideal_min_inset_mm']} |"
              f" {r['tolerant_min_inset_mm']} | {r['marker_px_centre']} / {r['marker_px_corner']} |")


def cmd_height_study(a):
    from .height_study import main as hs
    cv2.setNumThreads(2)
    rows = hs(Path(a.out), a.sim_report)
    print((Path(a.out) / "height_study.md").read_text())
    return 0


def cmd_class_nets(a):
    from .printables import class_nets
    from .printables import verify_class_nets
    paths = class_nets(Path(a.art), Path(a.out), Path(a.student_art) if a.student_art else None)
    for p in paths:
        print(p)
    res = verify_class_nets(Path(a.out) / "piece_nets_class.pdf", json.loads((Path(a.out) / "nets_index.json").read_text()))
    (Path(a.out) / "nets_check.json").write_text(json.dumps(res, ensure_ascii=False, indent=1))
    bad = [r for r in res if not r["ok"]]
    print(f"verified {len(res) - len(bad)}/{len(res)} pages", bad[:3])
    return 1 if bad else 0


def cmd_dev_setup(a):
    """Dev/demo instance: a live synthetic camera driven by a placement file (contract §8) with the class's marker
    ids, the simulated installation's lens calibration and the scan geometry, written into the state dir."""
    from .calib import save_intrinsics
    from .sim.evaluate import simulate_calibration
    from .sim.placement import sim_calibration_dir
    from .sim.scenarios import SCENARIOS
    lo, _, hi = a.ids.partition("-")
    ids = list(range(int(lo), int(hi or lo) + 1))
    state = Path(a.state)
    state.mkdir(parents=True, exist_ok=True)
    # same spots as the former fake vision service: interior cells, 120 px per cell, centre of the cell
    pieces = [{"id": i, "x": (3 + i % 12) * 120 + 60, "y": (3 + i // 12 * 3) * 120 + 60, "heading_deg": (i * 90) % 360}
              for i in ids]
    pl = {"format": "tensei-placement/1", "units": "px", "pieces": pieces, "expected_ids": ids,
          "knobs": {"scenario": a.scenario, "seed": 1}}
    (state / "dev_placement.json").write_text(json.dumps(pl, indent=1))
    sc = SCENARIOS[a.scenario]
    intr, info = simulate_calibration(sc.camera, sim_calibration_dir())
    save_intrinsics(state / "calibration" / "intrinsics.json", intr, {"rms_px": info.get("rms_px"),
                                                                       "source": "simulated installation (dev)"})
    cfg_path = state / "config.json"
    cfg = json.loads(cfg_path.read_text()) if cfg_path.exists() else {}
    cfg["source"] = {"kind": "synthetic", "placement": str(state / "dev_placement.json"), "fps": a.fps,
                     "idle_fps": a.idle_fps, "ss": 1, "screen_mode": "scan"}
    geo = cfg.setdefault("geometry", {})
    geo["cover_sheet"] = {"thickness_mm": sc.sheet_t, "refractive_index": sc.sheet_n}
    geo["piece_top_mm"] = 100.0 + sc.sheet_t + 1.0
    from .sim.scenarios import CAMERAS
    geo["camera_height_mm"] = CAMERAS[sc.camera].rec_height
    cfg_path.write_text(json.dumps(cfg, indent=1))
    print(json.dumps({"state": str(state), "ids": ids, "camera": sc.camera, "calibration_rms_px": info.get("rms_px")}))
    return 0


def cmd_render_placement(a):
    cv2.setNumThreads(2)
    from .sim.placement import render_placement
    t = render_placement(a.placement, Path(a.out), frames=a.frames or None)
    print(json.dumps({"out": a.out, "frames": t["frames"], "pieces": len(t["pieces"])}))


def limits_from(rep: dict) -> list[str]:
    """Human-readable operating limits derived from scenario outcomes."""
    out = []
    sc = rep["scenarios"]
    for name, s in sc.items():
        if s["expect"] in ("any", "any_error") or s["decision_correct"] < s["scans"]:
            pr = s["pos_ray_plane_mm"]
            out.append(f"{name} ({s['title_ja']}): ok {s['ok_scans']}/{s['scans']}, codes {s['error_codes']}, "
                       f"id recall {s['id_recall']}, missed {s['missed_ids'][:10]}, pos p95/max {pr.get('p95')}/{pr.get('max')} mm"
                       + (f" — {s['notes']}" if s.get("notes") else ""))
    return out


def main(argv=None):
    ap = argparse.ArgumentParser(prog="tensei_vision")
    sub = ap.add_subparsers(dest="cmd", required=True)
    p = sub.add_parser("serve")
    p.add_argument("--host", default="127.0.0.1")
    p.add_argument("--port", type=int, default=8931)
    p.add_argument("--state", default=None)
    p.add_argument("--source-json", default=None, help='e.g. {"kind":"synthetic","scenario":"nominal_95"}')
    p.set_defaults(f=cmd_serve)
    p = sub.add_parser("render-refs")
    p.add_argument("--out", default=str(HERE.parent / "reference"))
    p.add_argument("--fid-white", type=int, default=128)
    p.set_defaults(f=cmd_render_refs)
    p = sub.add_parser("printables")
    p.add_argument("--out", default=str(REPO / "hardware" / "printables"))
    p.set_defaults(f=cmd_printables)
    p = sub.add_parser("calib-target")
    p.add_argument("--out", default=str(REPO / "hardware" / "printables"))
    p.set_defaults(f=cmd_calib_target)
    p = sub.add_parser("calibrate")
    p.add_argument("--images", required=True)
    p.add_argument("--out", required=True)
    p.add_argument("--sheet-t", type=float, default=0.0)
    p.add_argument("--sheet-n", type=float, default=1.5)
    p.add_argument("--pitch", type=float, default=0.2854)
    p.set_defaults(f=cmd_calibrate)
    p = sub.add_parser("mount-check")
    p.add_argument("--images", required=True)
    p.add_argument("--intrinsics", required=True)
    p.add_argument("--piece-top", type=float, default=104.0)
    p.add_argument("--sheet-t", type=float, default=0.0)
    p.set_defaults(f=cmd_mount_check)
    p = sub.add_parser("coverage-table")
    p.add_argument("--heights", default="600,620,640,660,680,700,720,740,760,780,800")
    p.add_argument("--piece-top", type=float, default=104.0)
    p.add_argument("--tol-mm", type=float, default=15.0)
    p.add_argument("--tol-deg", type=float, default=1.5)
    p.add_argument("--json", default="")
    p.set_defaults(f=cmd_coverage_table)
    p = sub.add_parser("height-study", help="camera height vs edge coverage / marker size / parallax (hardware guide 5)")
    p.add_argument("--out", required=True)
    p.add_argument("--sim-report", default="", help="accuracy_report.json of a sweep with the height_* scenarios")
    p.set_defaults(f=cmd_height_study)
    p = sub.add_parser("class-nets", help="personalised piece nets from a tensei-piece-art/1 bake + marker sheets")
    p.add_argument("--art", required=True, help="bake dir with manifest.json and art/<id>/<side>.png")
    p.add_argument("--out", required=True)
    p.add_argument("--student-art", default="", help="content/students (own drawings take precedence)")
    p.set_defaults(f=cmd_class_nets)
    p = sub.add_parser("dev-setup", help="dev instance: live synthetic camera from a placement of the class ids")
    p.add_argument("--state", required=True)
    p.add_argument("--ids", default="0-24")
    p.add_argument("--scenario", default="phone_1080p")
    p.add_argument("--fps", type=float, default=4.0)
    p.add_argument("--idle-fps", type=float, default=0.0, help="0 = no frames between scans (a scan or snapshot wakes the camera)")
    p.set_defaults(f=cmd_dev_setup)
    p = sub.add_parser("render-placement", help="placement file -> replay frame directory (+ truth, intrinsics)")
    p.add_argument("--placement", required=True)
    p.add_argument("--out", required=True)
    p.add_argument("--frames", type=int, default=0)
    p.set_defaults(f=cmd_render_placement)
    p = sub.add_parser("sim-eval")
    p.add_argument("--subset", choices=["ci", "full"], default="ci")
    p.add_argument("--scenarios", default="")
    p.add_argument("--seeds", default="1")
    p.add_argument("--out", required=True)
    p.add_argument("--workers", type=int, default=2)
    p.add_argument("--detect-scale", type=float, default=1.0)
    p.set_defaults(f=cmd_sim_eval)
    a = ap.parse_args(argv)
    return a.f(a) or 0


if __name__ == "__main__":
    sys.exit(main())
