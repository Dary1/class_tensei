"""Placement file -> synthetic camera (hardware-simulation chain of 80-test-strategy §5).

Format (JSON, documented in docs/design/vision-interface.md §8):
{
  "format": "tensei-placement/1",
  "units": "lu",                          # "lu" (default, 18000 per board side) | "px" | "mm"
  "pieces": [{"id": 3, "x": 5400, "y": 9000, "heading_deg": 90, "state": "upright"}, ...],
                                          # state: upright (default) | toppled | absent
                                          # optional "dict": "DICT_5X5_50" (a foreign marker)
  "expected_ids": [...],                  # optional; default = ids of all pieces (any state)
  "knobs": {"scenario": "nominal_95", "seed": 1, "frames": 8, ...}   # see KNOBS
}
"""
from __future__ import annotations

import json
import math
import os
from dataclasses import replace
from pathlib import Path

import cv2
import numpy as np

from ..geometry import BOARD_PX, PITCH_MM, Intrinsics
from . import scenarios as S
from .render import Lamp, Lighting, Screen
from .scene import PieceGT, screen_texture

LU_PER_BOARD = 18000
FORMAT = "tensei-placement/1"
# knob -> Scenario field
KNOBS = {"camera": "camera", "height_mm": "height", "yaw_deg": "yaw", "offset_mm": "offset_xy", "tilt_deg": "tilt",
         "lux": "lux", "cct": "cct", "hands_frac": "hands_frac", "sheet_thickness_mm": "sheet_t", "screen": "screen_mode",
         "peak_nits": "peak_nits", "frames": "frames", "vibration_deg": "vibration_deg", "defocus_px": "defocus",
         "motion_px": "motion_px", "exposure_ev": "ev", "auto_exposure": "auto_exposure", "glue_sigma_mm": "glue_sigma_mm"}
DICTS = {"DICT_5X5_50": cv2.aruco.DICT_5X5_50, "DICT_6X6_50": cv2.aruco.DICT_6X6_50,
         "DICT_ARUCO_ORIGINAL": cv2.aruco.DICT_ARUCO_ORIGINAL, "DICT_4X4_50": cv2.aruco.DICT_4X4_50}


def to_mm(v: float, units: str, pitch: float = PITCH_MM) -> float:
    if units == "lu":
        return v * BOARD_PX / LU_PER_BOARD * pitch
    if units == "px":
        return v * pitch
    if units == "mm":
        return float(v)
    raise ValueError(f"units must be lu|px|mm, not {units}")


def from_mm(v: float, units: str, pitch: float = PITCH_MM) -> float:
    return v / to_mm(1.0, units, pitch)


def load(p) -> dict:
    d = json.loads(Path(p).read_text()) if not isinstance(p, dict) else p
    if d.get("format", FORMAT) != FORMAT:
        raise ValueError(f"unsupported placement format {d.get('format')}")
    ids = [int(q["id"]) for q in d.get("pieces", [])]
    for q in d.get("pieces", []):
        if q.get("state", "upright") not in ("upright", "toppled", "absent"):
            raise ValueError(f"bad state {q.get('state')}")
        if q.get("dict", "DICT_4X4_50") not in DICTS:
            raise ValueError(f"unknown dict {q.get('dict')}")
    return d


def build_from_placement(pl: dict) -> "S.ScanSetup":
    pl = load(pl)
    k = dict(pl.get("knobs", {}))
    base = S.SCENARIOS[k.pop("scenario", "nominal_95")]
    seed = int(k.pop("seed", 1))
    glare = bool(k.pop("glare", False))
    kw = {}
    for name, v in k.items():
        if name not in KNOBS:
            raise ValueError(f"unknown knob {name}")
        kw[KNOBS[name]] = tuple(v) if isinstance(v, list) else v
    sc = replace(base, name=base.name, n_pieces=0, missing=0, foreign=0, foreign_other_dict=0, duplicate=0,
                 toppled=0, moved=False, **kw)
    if glare:
        sc = replace(sc, lamps=[Lamp((308.0, 650.0, -1500.0), (1200.0, 300.0), 6000.0)])
    st = S.build(sc, seed)
    rng = np.random.default_rng(seed + 7)
    units = pl.get("units", "lu")
    pieces, other = [], []
    for q in pl["pieces"]:
        g = PieceGT(int(q["id"]), to_mm(q["x"], units), to_mm(q["y"], units), float(q.get("heading_deg", 180.0)) % 360,
                    upright=q.get("state", "upright") != "toppled", present=q.get("state", "upright") != "absent",
                    marker_dx=float(rng.normal(0, sc.glue_sigma_mm)), marker_dy=float(rng.normal(0, sc.glue_sigma_mm)),
                    marker_rot=float(rng.normal(0, sc.glue_sigma_deg)))
        d = q.get("dict", "DICT_4X4_50")
        if d != "DICT_4X4_50":
            other.append((g, DICTS[d]))
        else:
            pieces.append(g)
    st.pieces = pieces
    st.other_dict_markers = other
    st.expected_ids = sorted(int(i) for i in pl.get("expected_ids", [p.id for p in pieces]))
    st.scenario = sc
    return st


def sim_calibration_dir() -> Path:
    return Path(os.environ.get("TENSEI_VISION_SIM_CALIB",
                               str(Path.home() / "class_tensei_state" / "vision" / "sim_calib")))


def render_placement(pl, out: Path, frames: int | None = None, ss: int = 2) -> dict:
    """Render the frames of one scan into `out` (+ truth.json, intrinsics.json, vision_config.json)."""
    from .evaluate import renderer_for, simulate_calibration
    st = build_from_placement(load(pl))
    out.mkdir(parents=True, exist_ok=True)
    r = renderer_for(st.scenario.camera, ss)
    rng = np.random.default_rng(st.seed + 99)
    n = frames or st.scenario.frames
    poses = []
    for k in range(n):
        scene, pose, gts = S.frame_scene(st, k, rng)
        cv2.imwrite(str(out / f"frame_{k:03d}.png"), r.render(scene, pose, st.pipe, rng))
        poses.append(pose.describe())
    intr, info = simulate_calibration(st.scenario.camera, sim_calibration_dir())
    (out / "intrinsics.json").write_text(json.dumps(intr.to_json() | {"info": {"rms_px": info.get("rms_px"),
                                                                                 "source": "simulated installation"}}))
    units = load(pl).get("units", "lu")
    truth = {
        "format": "tensei-placement-truth/1", "camera": st.scenario.camera, "frames": n, "camera_poses": poses,
        "expected_ids": st.expected_ids,
        "pieces": [{"id": p.id, "x_mm": round(p.x, 3), "y_mm": round(p.y, 3), "x_px": round(p.x / PITCH_MM, 2),
                    "y_px": round(p.y / PITCH_MM, 2), "x_lu": round(from_mm(p.x, "lu"), 1), "y_lu": round(from_mm(p.y, "lu"), 1),
                    "heading_deg": round(p.heading, 3), "state": "absent" if not p.present else ("upright" if p.upright else "toppled")}
                   for p in st.pieces],
        "foreign": [{"x_mm": g.x, "y_mm": g.y} for g, _ in st.other_dict_markers],
    }
    (out / "truth.json").write_text(json.dumps(truth, indent=1))
    vision_cfg = {"source": {"kind": "replay", "path": str(out), "fps": 8, "loop": True},
                  "geometry": {"piece_top_mm": 100.0 + st.base_z, "pitch_mm": PITCH_MM,
                               "cover_sheet": {"thickness_mm": st.screen.sheet_thickness, "refractive_index": st.screen.sheet_index},
                               "camera_height_mm": float(-st.pose0.centre[2])},
                  "intrinsics": str(out / "intrinsics.json")}
    (out / "vision_config.json").write_text(json.dumps(vision_cfg, indent=1))
    return truth
