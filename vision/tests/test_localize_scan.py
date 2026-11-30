"""Localisation and scan decision on exactly projected corners (no renderer involved)."""
import math

import numpy as np
import pytest

from tensei_vision import fiducials as F
from tensei_vision.detect import FrameDetections, MarkerObs
from tensei_vision.geometry import (BOARD_PX, PITCH_MM, Geometry, Intrinsics, Pose, apparent_points, heading_diff,
                                    marker_corners_board, project)
from tensei_vision.localize import localize_marker, solve_board_pose
from tensei_vision.scan import ScanAccumulator

BM = BOARD_PX * PITCH_MM


def cam(dist=(-0.18, 0.05, 0.0004, -0.0003, -0.004)):
    f = 2018.0
    K = np.array([[f, 0, 1922.6], [0, f, 1077.1], [0, 0, 1]])
    return Intrinsics(K, np.array(dist, float), 3840, 2160)


def fid_obs(pose, intr, geo, ids=range(8), noise=0.0, rng=None):
    out = []
    for i in ids:
        Q = np.column_stack([F.corners_mm(i, geo.pitch_mm), np.zeros(4)])
        P = apparent_points(Q, pose.centre, geo.sheet_thickness_mm, geo.sheet_index)
        img = project(P, pose, intr)
        if noise:
            img = img + rng.normal(0, noise, img.shape)
        out.append(MarkerObs(i, img))
    return out


def piece_obs(pid, x, y, h, pose, intr, top, noise=0.0, rng=None):
    c = marker_corners_board(x, y, h)
    pts = np.column_stack([c, np.full(4, -top)])
    img = project(pts, pose, intr)
    if noise:
        img = img + rng.normal(0, noise, img.shape)
    return MarkerObs(pid, img)


@pytest.mark.parametrize("sheet", [0.0, 3.0, 5.0])
def test_board_pose_exact(sheet):
    intr = cam()
    geo = Geometry(sheet_thickness_mm=sheet)
    pose = Pose.looking_down((310, 300, -690), yaw_deg=1.5, tilt_x_deg=2.0, tilt_y_deg=-1.0)
    bp = solve_board_pose(fid_obs(pose, intr, geo), intr, geo)
    assert bp.reproj_px < 1e-3
    assert np.linalg.norm(bp.pose.centre - pose.centre) < 1e-3


def test_partly_hidden_fiducial_is_dropped():
    rng = np.random.default_rng(3)
    intr = cam()
    geo = Geometry(sheet_thickness_mm=3.0)
    pose = Pose.looking_down((310, 300, -780), tilt_x_deg=0.5)
    obs = fid_obs(pose, intr, geo, ids=[0, 2, 3, 5, 6], noise=0.05, rng=rng)
    obs[1].corners[0] += [6.0, 4.0]  # a piece covers one corner of tile 2: displaced corner
    bp = solve_board_pose(obs, intr, geo)
    assert 2 not in bp.fid_ids and bp.reproj_px < 0.3
    assert np.linalg.norm(bp.pose.centre - pose.centre) < 1.0
    raw = solve_board_pose(obs, intr, geo, robust=False)
    assert raw.reproj_px > 0.8


def test_localisation_methods_exact_projection():
    intr = cam()
    geo = Geometry(piece_top_mm=104.0, sheet_thickness_mm=3.0, camera_height_mm=690)
    pose = Pose.looking_down((308, 308, -690))
    bp = solve_board_pose(fid_obs(pose, intr, geo), intr, geo)
    for (x, y, h) in [(308, 308, 0), (40, 40, 33), (580, 300, 271), (300, 590, 123.4), (20, 590, 359)]:
        po = localize_marker(piece_obs(3, x, y, h, pose, intr, 104.0), bp, intr, geo)
        assert math.hypot(po.x - x, po.y - y) < 1e-3
        assert abs(heading_diff(po.heading, h)) < 1e-3
        assert po.upright
        assert math.hypot(po.pnp_xy[0] - x, po.pnp_xy[1] - y) < 0.05
        assert po.pnp_height == pytest.approx(104.0, abs=0.1)
        # the spec approximation is exact only for a camera exactly above the board centre
        assert math.hypot(po.scale_xy[0] - x, po.scale_xy[1] - y) < 1.0


def test_scale_centre_degrades_with_tilt_but_ray_plane_does_not():
    intr = cam()
    geo = Geometry(piece_top_mm=104.0, camera_height_mm=690)
    pose = Pose.looking_down((330, 290, -700), tilt_x_deg=3, tilt_y_deg=-2)
    bp = solve_board_pose(fid_obs(pose, intr, geo), intr, geo)
    po = localize_marker(piece_obs(3, 30, 30, 10, pose, intr, 104.0), bp, intr, geo)
    assert math.hypot(po.x - 30, po.y - 30) < 1e-3
    assert math.hypot(po.scale_xy[0] - 30, po.scale_xy[1] - 30) > 2.0


def test_upright_check_rejects_vertical_and_lifted_markers():
    intr = cam()
    geo = Geometry(piece_top_mm=104.0)
    pose = Pose.looking_down((308, 308, -690))
    bp = solve_board_pose(fid_obs(pose, intr, geo), intr, geo)
    # marker on a vertical face of a toppled piece, 15 mm above the board, facing +x
    c = np.array([[500, 290, -25], [500, 310, -25], [500, 310, -5], [500, 290, -5]], float)
    po = localize_marker(MarkerObs(4, project(c, pose, intr)), bp, intr, geo)
    assert not po.upright
    # marker held in a hand 250 mm above the board
    po = localize_marker(piece_obs(4, 300, 300, 0, pose, intr, 250.0), bp, intr, geo)
    assert not po.upright
    # marker lying flat on the board (piece missing, sticker on the screen)
    po = localize_marker(piece_obs(4, 200, 300, 0, pose, intr, 0.0), bp, intr, geo)
    assert not po.upright


# ---------------------------------------------------------------- scan decision
def make_frames(pieces, n=6, drop=0.0, seed=0, fid_ids=range(8), moved=None, noise=0.08):
    rng = np.random.default_rng(seed)
    intr = cam()
    geo = Geometry(piece_top_mm=104.0, sheet_thickness_mm=3.0)
    pose = Pose.looking_down((308, 308, -690))
    acc = ScanAccumulator(intr, geo)
    for k in range(n):
        det = FrameDetections(fiducials=fid_obs(pose, intr, geo, fid_ids, noise, rng))
        for (pid, x, y, h, top) in pieces:
            if moved and pid == moved[0] and k >= n // 2:
                x, y = x + moved[1], y + moved[2]
            if rng.random() < drop:
                continue
            det.pieces.append(piece_obs(pid, x, y, h, pose, intr, top, noise, rng))
        acc.add(det)
    return acc


def layout(ids, top=104.0, seed=1):
    rng = np.random.default_rng(seed)
    out = []
    for k, i in enumerate(ids):
        r, c = divmod(k, 5)
        out.append((i, 60 + c * 120 + rng.uniform(-5, 5), 60 + r * 110 + rng.uniform(-5, 5), rng.uniform(0, 360), top))
    return out


def test_scan_ok_with_dropped_frames():
    ids = list(range(0, 50, 2))
    acc = make_frames(layout(ids), n=8, drop=0.4)
    r = acc.finalize(ids, debug=True)
    assert r["ok"], r["error_message"]
    assert r["error_code"] == "OK" and r["missing"] == [] and r["unexpected"] == []
    for p, (i, x, y, h, _) in zip(r["pieces"], layout(ids)):
        assert p["id"] == i
        assert math.hypot(p["x_mm"] - x, p["y_mm"] - y) < 0.5
        assert abs(heading_diff(p["heading_deg"], h)) < 1.0
        assert p["x_px"] == pytest.approx(p["x_mm"] / PITCH_MM, abs=0.06)


def test_scan_missing_and_unexpected():
    ids = list(range(10))
    acc = make_frames(layout(ids[:9] + [33]))
    r = acc.finalize(ids)
    assert not r["ok"]
    assert r["errors"] == ["MISSING_PIECES", "UNEXPECTED_PIECES"] and r["error_code"] == "MISSING_PIECES"
    assert r["missing"] == [9] and r["unexpected"] == [33]


def test_scan_duplicate_id():
    pcs = layout(range(6))
    pcs.append((2, 500, 520, 0, 104.0))
    r = make_frames(pcs).finalize(list(range(6)))
    assert not r["ok"] and "DUPLICATE_ID" in r["errors"] and r["duplicates"] == [2]


def test_scan_piece_moved_is_warning_not_error():
    ids = list(range(6))
    r = make_frames(layout(ids), n=8, moved=(3, 40, 0)).finalize(ids)
    assert r["ok"]
    assert "PIECE_MOVED:3" in r["warnings"]
    p = [p for p in r["pieces"] if p["id"] == 3][0]
    x = layout(ids)[3][1] + 40
    assert abs(p["x_mm"] - x) < 0.5  # the latest position wins


def test_scan_toppled_piece_fails():
    ids = list(range(5))
    pcs = layout(ids)
    pcs[4] = (4, pcs[4][1], pcs[4][2], 0, 250.0)  # marker not at the piece-top height
    r = make_frames(pcs).finalize(ids)
    assert not r["ok"] and r["error_code"] == "PIECE_NOT_UPRIGHT" and r["not_upright"] == [4]


def test_single_frame_impossible_decode_is_ignored():
    ids = list(range(5))
    acc = make_frames(layout(ids), n=6)
    intr, geo = acc.intr, acc.geo
    from tensei_vision.geometry import project
    pose = Pose.looking_down((308, 308, -690))
    # a skewed 8 mm quad decoded as id 37 in one frame only
    c = np.array([[300, 300, -104], [310, 302, -104], [306, 306, -104], [299, 305, -104]], float)
    acc.frames[2].pieces.append(MarkerObs(37, project(c, pose, intr)))
    r = acc.finalize(ids)
    assert r["ok"] and "IGNORED_SPURIOUS:37" in r["warnings"]
    # the same impossible marker in several frames is a toppled/held marker -> error
    for k in (3, 4):
        acc.frames[k].pieces.append(MarkerObs(37, project(c, pose, intr)))
    r = acc.finalize(ids)
    assert not r["ok"] and r["not_upright"] == [37]


def test_scan_board_not_found_and_occluded_fiducials():
    ids = list(range(5))
    r = make_frames(layout(ids), fid_ids=[3]).finalize(ids)
    assert not r["ok"] and r["error_code"] == "BOARD_NOT_FOUND"
    r = make_frames(layout(ids), fid_ids=[0, 6]).finalize(ids)
    assert r["ok"] and "FIDUCIAL_OCCLUDED:1" in r["warnings"]


def test_never_false_ok_fuzz():
    rng = np.random.default_rng(5)
    for trial in range(40):
        n = int(rng.integers(3, 12))
        ids = sorted(int(i) for i in rng.choice(50, n, replace=False))
        present = [i for i in ids if rng.random() > 0.15]
        extra = [int(i) for i in rng.choice([i for i in range(50) if i not in ids], int(rng.integers(0, 2)), replace=False)]
        acc = make_frames(layout(present + extra, seed=trial), n=4, drop=0.3, seed=trial)
        r = acc.finalize(ids)
        truth_ok = set(present) == set(ids) and not extra
        if r["ok"]:
            assert truth_ok, (ids, present, extra, r)
