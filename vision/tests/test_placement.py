"""Placement file -> synthetic camera -> vision (hardware-simulation chain, 80-test-strategy §5)."""
import json
import math
import time

import pytest
from fastapi.testclient import TestClient

from tensei_vision.service import VisionService, create_app
from tensei_vision.sim import placement as PL


def placement(units="lu"):
    pcs = [{"id": 4, "x": 9000, "y": 9000, "heading_deg": 0}, {"id": 17, "x": 3000, "y": 4200, "heading_deg": 90},
           {"id": 22, "x": 14800, "y": 15000, "heading_deg": 233.5}, {"id": 30, "x": 6000, "y": 15600, "state": "absent"}]
    return {"format": "tensei-placement/1", "units": units, "pieces": pcs,
            "knobs": {"scenario": "phone_1080p", "seed": 2, "frames": 3}}


def test_units():
    assert PL.to_mm(18000, "lu") == pytest.approx(2160 * 0.2854)
    assert PL.to_mm(120, "px") == pytest.approx(120 * 0.2854)
    assert PL.from_mm(PL.to_mm(1234, "lu"), "lu") == pytest.approx(1234)
    with pytest.raises(ValueError):
        PL.load({"format": "tensei-placement/1", "pieces": [{"id": 1, "x": 0, "y": 0, "state": "flying"}]})


def test_render_placement_replay_scan(tmp_path, monkeypatch):
    monkeypatch.setenv("TENSEI_VISION_SIM_CALIB", str(tmp_path / "simcal"))
    out = tmp_path / "frames"
    truth = PL.render_placement(placement(), out)
    assert truth["expected_ids"] == [4, 17, 22, 30]
    assert len(list(out.glob("frame_*.png"))) == 3
    cfg = json.loads((out / "vision_config.json").read_text())
    svc = VisionService(tmp_path / "state", source_override=cfg["source"])
    try:
        c = TestClient(create_app(svc))
        assert c.put("/calibration/intrinsics", json=json.loads((out / "intrinsics.json").read_text())).json()["calibrated"]
        c.put("/config/geometry", json=cfg["geometry"])
        for _ in range(50):
            if svc.source.latest() is not None:
                break
            time.sleep(0.1)
        r = c.post("/scan", json={"expected_ids": truth["expected_ids"], "duration_s": 1.5, "settle_s": 0}).json()
        # piece 30 is absent -> the scan must fail with exactly that id missing
        assert r["ok"] is False and r["missing"] == [30] and r["unexpected"] == []
        gt = {p["id"]: p for p in truth["pieces"]}
        for p in r["pieces"]:
            g = gt[p["id"]]
            assert math.hypot(p["x_mm"] - g["x_mm"], p["y_mm"] - g["y_mm"]) < 5.0
            assert abs((p["heading_deg"] - g["heading_deg"] + 180) % 360 - 180) < 3.0
    finally:
        svc.close()


def test_live_synthetic_source_from_placement(tmp_path):
    pl = placement()
    pl["pieces"] = pl["pieces"][:3]
    svc = VisionService(tmp_path / "s", source_override={"kind": "synthetic", "placement": pl, "fps": 6, "ss": 1})
    try:
        from tensei_vision.sim.scenarios import CAMERAS
        svc.set_intrinsics(CAMERAS["phone"].intrinsics())
        svc.config["geometry"]["cover_sheet"] = {"thickness_mm": 3.0, "refractive_index": 1.5}
        for _ in range(100):
            if svc.source.latest() is not None:
                break
            time.sleep(0.1)
        r = svc.scan_blocking({"expected_ids": [4, 17, 22], "duration_s": 1.5, "settle_s": 0.0})
        assert r["ok"], r["error_message"]
    finally:
        svc.close()


def test_synthetic_source_idles_until_woken(tmp_path):
    """Dev instance: the live synthetic camera renders one frame and then waits (idle_fps 0) until a scan wakes it."""
    from tensei_vision.sources import SyntheticSource
    pl = placement()
    pl["pieces"] = pl["pieces"][:2]
    src = SyntheticSource(fps=8, ss=1, placement=pl, idle_fps=0.0, scale=0.25).start()
    try:
        f = src.wait_newer(0, timeout=60)
        assert f is not None
        time.sleep(1.0)
        assert src.latest().seq == f.seq  # idle: nothing new
        src.wake(2.0)
        g = src.wait_newer(f.seq, timeout=10)
        assert g is not None and g.seq > f.seq
    finally:
        src.stop()
