"""Mounting check against spec 5.5 (analytic, true lens models of the simulator)."""
import numpy as np

from tensei_vision.calib import mount_check
from tensei_vision.geometry import BOARD_PX, PITCH_MM, Geometry, Pose
from tensei_vision.sim.scenarios import CAMERAS

BM = BOARD_PX * PITCH_MM


def check(cam, H, **kw):
    intr = CAMERAS[cam].intrinsics()
    pose = Pose.looking_down((BM / 2 + kw.get("dx", 0), BM / 2 + kw.get("dy", 0), -H), tilt_x_deg=kw.get("tilt", 0))
    return mount_check(pose, intr, Geometry(piece_top_mm=104.0), 0.2, list(range(8)))


def test_spec_height_cuts_edge_pieces_and_advises_raise():
    r = check("cam95", 620)
    assert not r["ok"]
    assert max(r["edge_min_piece_inset_mm"].values()) > 20  # pieces near the short-side edges are cut
    # a true-95-deg-diagonal barrel lens has a narrower short side than a pinhole: ~+15 cm needed
    assert r["camera_raise_needed_mm"] is not None and 120 <= r["camera_raise_needed_mm"] <= 200
    assert any("上げて" in a for a in r["advice"])


def test_recommended_heights_pass():
    for cam, H in (("cam95", CAMERAS["cam95"].rec_height), ("cam88", CAMERAS["cam88"].rec_height)):
        r = check(cam, H)
        assert r["ok"], r["advice"]
        assert max(r["edge_min_piece_inset_mm"].values()) <= 15.5
        assert r["marker_px_min"] >= 50


def test_offset_and_tilt_are_reported():
    r = check("cam95", 690, dx=45, tilt=4)
    assert not r["ok"]
    txt = " ".join(r["advice"])
    assert "傾いて" in txt and "ずれて" in txt
