"""Camera-height study (REQ-0001 completion, input for the hardware guide §5 and vision-interface §6).

For each lens model and camera height (screen surface -> lens centre) it reports
- the board-plane field along the image short side and whether the board + 5 % margin fits (spec 5.5),
- the parallax shift of a piece top at the board edge and corner (spec 4.4: r x h / (H - h)),
- the marker size in pixels at the centre and in the corner (spec 5.5: >= 50 px),
- the smallest piece-centre distance d from the board edge at which the marker is still fully in the image,
  for an ideal mount and for the worst mount within +-10 mm / +-0.5 deg and +-15 mm / +-1.5 deg
  (d = 15 mm: a piece touching the edge; d = 34.25 mm: a piece centre on the boundary of the keep-out ring),
and optionally merges the measured detection rates of the simulation scenarios `height_<cm>_<lens>_{edge,ring}`.
"""
from __future__ import annotations

import json
import math
from pathlib import Path

import numpy as np

from .calib import edge_insets
from .geometry import BOARD_PX, Geometry, Intrinsics, Pose, focal_from_diag_fov, intersect_z, project

RING_MM = 34.25  # one cell (120 px) of the 18x18 grid, the keep-out ring (10-game-rules)
TOUCH_MM = 15.0  # a 30 mm piece touching the board edge
HEIGHTS = (620, 660, 700, 720, 760, 800, 840, 860, 880)
TOLS = {"ideal": None, "tol_10_0.5": (10.0, 0.5), "tol_15_1.5": (15.0, 1.5)}
SIM_KEYS = {"pinhole95": None, "sim_cam95": "95", "pinhole88": None, "sim_cam88": "88"}


def lenses() -> dict[str, Intrinsics]:
    from .sim.scenarios import CAMERAS
    out = {}
    for fov in (95.0, 88.0):
        f = focal_from_diag_fov(3840, 2160, fov)
        out[f"pinhole{fov:.0f}"] = Intrinsics(np.array([[f, 0, 1919.5], [0, f, 1079.5], [0, 0, 1]]), np.zeros(5), 3840, 2160)
    out["sim_cam95"] = CAMERAS["cam95"].intrinsics()
    out["sim_cam88"] = CAMERAS["cam88"].intrinsics()
    return dict(sorted(out.items(), key=lambda kv: ("88" in kv[0], "sim" in kv[0])))


LENS_LABEL = {"pinhole95": "95° low distortion", "sim_cam95": "95° barrel (sim cam95)",
              "pinhole88": "88° low distortion", "sim_cam88": "88° barrel (sim cam88)"}


def short_side_field_mm(intr: Intrinsics, H: float, bm: float) -> float:
    """Board-plane extent (z = 0) covered by the image short side through the image centre."""
    pose = Pose.looking_down((bm / 2, bm / 2, -H))
    cx = intr.K[0, 2]
    pts = np.array([[cx, 0.0], [cx, intr.height - 1.0]])
    g = intersect_z(pts, pose, intr, 0.0)
    return float(abs(g[1, 1] - g[0, 1]))


def study(heights=HEIGHTS, geo: Geometry | None = None, sim_report: dict | None = None) -> list[dict]:
    geo = geo or Geometry()
    bm = BOARD_PX * geo.pitch_mm
    h = geo.piece_top_mm
    L = lenses()
    rows = []
    for name, intr in L.items():
        for H in heights:
            # the board is square and the four tolerance poses cover both image axes, so yaw 0 suffices
            d = {}
            for key, tol in TOLS.items():
                poses = [Pose.looking_down((bm / 2, bm / 2, -H))]
                if tol:
                    o, tl = tol
                    poses = [Pose.looking_down((bm / 2 + dx, bm / 2 + dy, -H), tilt_x_deg=tx, tilt_y_deg=ty)
                             for dx, dy, tx, ty in ((o, 0, 0, tl), (-o, 0, 0, -tl), (0, o, -tl, 0), (0, -o, tl, 0))]
                d[key] = max(max(edge_insets(p, intr, geo, step=1.0).values()) for p in poses)
            pose0 = Pose.looking_down((bm / 2, bm / 2, -H))
            c = np.array([[bm / 2 - 10, bm / 2 - 10, -h], [bm / 2 + 10, bm / 2 - 10, -h]])
            px_c = float(np.linalg.norm(np.diff(project(c, pose0, intr), axis=0)))
            cc = np.array([[15, 15, -h], [35, 15, -h]])
            px_k = float(np.linalg.norm(np.diff(project(cc, pose0, intr), axis=0)))
            field = short_side_field_mm(intr, H, bm)
            r_edge = bm / 2 - TOUCH_MM
            row = {
                "lens": name, "label": LENS_LABEL[name], "height_mm": H,
                "short_side_field_mm": round(field, 1),
                "board_plus_5pct_fits": bool(field >= bm * 1.05),
                "parallax_edge_mm": round(r_edge * h / (H - h), 1),
                "parallax_corner_mm": round(r_edge * math.sqrt(2) * h / (H - h), 1),
                "marker_px_centre": round(px_c, 1), "marker_px_corner": round(px_k, 1),
                "d_ideal_mm": d["ideal"], "d_tol_10_0.5_mm": d["tol_10_0.5"], "d_tol_15_1.5_mm": d["tol_15_1.5"],
                "reads_buildable_area": {k: bool(v <= RING_MM) for k, v in d.items()},
            }
            lens_short = SIM_KEYS[name]
            if sim_report and lens_short:
                for kind in ("edge", "ring"):
                    sc = sim_report.get("scenarios", {}).get(f"height_{H // 10}_{lens_short}_{kind}")
                    if sc:
                        res = [x for x in sim_report["results"] if x["scenario"] == f"height_{H // 10}_{lens_short}_{kind}"]
                        tp = sum(x["tp"] for x in res)
                        gt = sum(x["gt_count"] for x in res)
                        row[f"sim_{kind}_read"] = f"{tp}/{gt}"
                        row[f"sim_{kind}_scan_ok"] = f"{sum(1 for x in res if x['ok'])}/{len(res)}"
            rows.append(row)
    return rows


def markdown(rows: list[dict]) -> str:
    out = ["| lens (true diag. FOV) | H mm | short-side field at board mm (board+5 % = 647) | parallax edge / corner mm |"
           " marker px centre / corner | d ideal | d ±10 mm/±0.5° | d ±15 mm/±1.5° | sim: edge pieces read (d=15) |"
           " sim: ring-boundary pieces read (d=36) |",
           "|---|---|---|---|---|---|---|---|---|---|"]
    for r in rows:
        fit = "fits" if r["board_plus_5pct_fits"] else "too small"
        out.append(f"| {r['label']} | {r['height_mm']} | {r['short_side_field_mm']:.0f} ({fit}) | "
                   f"{r['parallax_edge_mm']} / {r['parallax_corner_mm']} | {r['marker_px_centre']:.0f} / {r['marker_px_corner']:.0f} | "
                   f"{r['d_ideal_mm']} | {r['d_tol_10_0.5_mm']} | {r['d_tol_15_1.5_mm']} | {r.get('sim_edge_read', '–')} | "
                   f"{r.get('sim_ring_read', '–')} |")
    return "\n".join(out) + "\n"


def main(out: Path, sim_report_path: str = "") -> list[dict]:
    rep = json.loads(Path(sim_report_path).read_text()) if sim_report_path else None
    rows = study(sim_report=rep)
    out.mkdir(parents=True, exist_ok=True)
    (out / "height_study.json").write_text(json.dumps(rows, indent=1, ensure_ascii=False))
    (out / "height_study.md").write_text("# Camera-height study (REQ-0001)\n\n" + markdown(rows))
    return rows
