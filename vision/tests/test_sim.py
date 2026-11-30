"""Renderer sanity and a small end-to-end simulated scan (calibrated from rendered views)."""
import math

import numpy as np
import pytest

from tensei_vision.geometry import project
from tensei_vision.sim import scenarios as S
from tensei_vision.sim.evaluate import lens_difference, run_scan, simulate_calibration
from tensei_vision.sim.render import Renderer


def test_renderer_geometry_matches_projection():
    """A rendered fiducial corner lands where the true camera model projects it (refraction incl.)."""
    from tensei_vision import fiducials as F
    from tensei_vision.detect import Detector
    from tensei_vision.geometry import apparent_points
    st = S.build(S.SCENARIOS["phone_1080p"], 2)
    st.pieces = []
    r = Renderer(st.intr_true, ss=2)
    rng = np.random.default_rng(0)
    scene, pose, _ = S.frame_scene(st, 0, rng)
    st.pipe.jpeg_quality = 0
    img = r.render(scene, pose, st.pipe, rng)
    d = Detector().detect(img)
    assert len(d.fiducials) == 8
    errs, cerrs = [], []
    for o in d.fiducials:
        Q = np.column_stack([F.corners_mm(o.id, 0.2854), np.zeros(4)])
        P = apparent_points(Q, pose.centre, st.screen.sheet_thickness, st.screen.sheet_index)
        pr = project(P, pose, st.intr_true)
        errs.append(np.abs(pr - o.corners).max())
        cerrs.append(np.linalg.norm(pr.mean(0) - o.corners.mean(0)))
    # corners move ~0.5 px toward the dark square (blurred edge seen through the sRGB curve),
    # the centre does not
    assert max(errs) < 1.0, errs
    assert max(cerrs) < 0.35, cerrs


@pytest.mark.slow
def test_sim_calibration_and_scan(tmp_path):
    intr, info = simulate_calibration("phone", tmp_path, n_a4=12)
    assert info["rms_px"] < 0.6
    # the image corners are never covered by the calibration views (k3 extrapolates there); the board region is
    # 1080p phone: up to ~2 px at the board region's far corners (positions stay ~1 mm, see the accuracy report)
    assert lens_difference(S.CAMERAS["phone"].intrinsics(), intr, (0.18, 0.0, 0.82, 1.0))["max"] < 2.5
    m = run_scan("phone_1080p", 4, intr, tmp_path)
    assert m["decision_correct"] and not m["false_ok"]
    assert m["fn"] == 0 and m["fp"] == 0
    assert max(e["ray_plane"] for e in m["errors_mm"]) < 6.0


@pytest.mark.slow
def test_calibrate_cli_and_replay_source_scan(tmp_path):
    """Installer path: captured images -> `calibrate` CLI -> service with a replay source."""
    import json
    import time

    import cv2

    from tensei_vision.__main__ import main
    from tensei_vision.service import VisionService
    caps = tmp_path / "caps"
    intr_mem, _ = simulate_calibration("phone", tmp_path / "mem", n_a4=12, capture_dir=caps)
    out = tmp_path / "intrinsics.json"
    assert main(["calibrate", "--images", str(caps), "--out", str(out), "--sheet-t", "3.0"]) == 0
    d = json.loads(out.read_text())
    assert d["info"]["rms_px"] < 0.6 and d["image_size"] == [1920, 1080]
    # record a short "camera" sequence and replay it through the service
    st = S.build(S.SCENARIOS["phone_1080p"], 5)
    r = Renderer(st.intr_true, ss=1)
    rng = np.random.default_rng(1)
    frames = tmp_path / "frames"
    frames.mkdir()
    for k in range(4):
        scene, pose, _ = S.frame_scene(st, k, rng)
        cv2.imwrite(str(frames / f"f{k:03d}.png"), r.render(scene, pose, st.pipe, rng))
    svc = VisionService(tmp_path / "state", source_override={"kind": "replay", "path": str(frames), "fps": 8, "loop": True})
    try:
        from tensei_vision.calib import load_intrinsics
        svc.set_intrinsics(load_intrinsics(out))
        svc.config["geometry"]["cover_sheet"] = {"thickness_mm": 3.0, "refractive_index": 1.5}
        for _ in range(50):
            if svc.source.latest() is not None:
                break
            time.sleep(0.1)
        res = svc.scan_blocking({"expected_ids": st.expected_ids, "duration_s": 1.5, "settle_s": 0.0})
        assert res["ok"], res["error_message"]
        gt = {p.id: p for p in st.pieces}
        assert max(math.hypot(p["x_mm"] - gt[p["id"]].x, p["y_mm"] - gt[p["id"]].y) for p in res["pieces"]) < 6.0
    finally:
        svc.close()


@pytest.mark.slow
def test_toppled_piece_is_reported_not_upright(tmp_path):
    """A lying piece hides its marker; the dark-board object finder must turn MISSING into PIECE_NOT_UPRIGHT
    (REQ-0012 hardware-chain finding), while a piece that is simply absent stays MISSING_PIECES."""
    intr, _ = simulate_calibration("phone", tmp_path, n_a4=12)
    m = run_scan("toppled_phone", 1, intr, tmp_path)
    assert m["error_code"] == "PIECE_NOT_UPRIGHT" and m["decision_correct"] and not m["false_ok"]
    assert len(m["result"]["toppled_candidates"]) == 1
    m = run_scan("phone_1080p", 3, intr, tmp_path)
    assert m["ok"] and m["result"]["toppled_candidates"] == []
