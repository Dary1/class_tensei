"""Frozen conventions of docs/design/vision-interface.md section 1 (test vectors)."""
import math

import numpy as np
import pytest

from tensei_vision.geometry import (Pose, apparent_points, front_from_heading, heading_diff, heading_from_corners,
                                    heading_from_front, marker_corners_board, refract_ray_to_plane)


@pytest.mark.parametrize("top_edge_dir,expected", [((0, -1), 180.0), ((1, 0), 270.0), ((0, 1), 0.0), ((-1, 0), 90.0)])
def test_heading_test_vectors(top_edge_dir, expected):
    # marker drawn with its top edge pointing to top_edge_dir (board coords, y down)
    ux, uy = top_edge_dir
    rx, ry = -uy, ux  # image right
    c = np.array([100.0, 100.0])
    u, r = np.array([ux, uy], float), np.array([rx, ry], float)
    corners = np.array([c - 10 * r + 10 * u, c + 10 * r + 10 * u, c + 10 * r - 10 * u, c - 10 * r - 10 * u])
    assert heading_from_corners(corners) == pytest.approx(expected % 360, abs=1e-9)


def test_upright_marker_corner_order_matches_image_axes():
    # heading 180: marker printed upright (top row toward -y): TL is top-left on the screen
    c = marker_corners_board(50, 60, 180.0)
    np.testing.assert_allclose(c, [[40, 50], [60, 50], [60, 70], [40, 70]], atol=1e-9)


def test_heading_roundtrip():
    for h in np.linspace(0, 359.5, 720):
        assert abs(heading_diff(heading_from_corners(marker_corners_board(0, 0, h)), h)) < 1e-9
        fx, fy = front_from_heading(h)
        assert abs(heading_diff(heading_from_front(fx, fy), h)) < 1e-9


def test_heading_zero_faces_top_of_board():
    fx, fy = front_from_heading(0.0)
    assert (fx, fy) == pytest.approx((0.0, -1.0))
    fx, fy = front_from_heading(90.0)
    assert (fx, fy) == pytest.approx((1.0, 0.0))


def test_pose_looking_down_describe():
    p = Pose.looking_down((300, 310, -650), yaw_deg=90)
    d = p.describe()
    assert d["height_mm"] == pytest.approx(650)
    assert d["tilt_deg"] == pytest.approx(0, abs=1e-6)
    assert d["yaw_deg"] == pytest.approx(90)
    # the board point under the camera projects to the optical axis
    Xc = p.R @ np.array([300, 310, 0.0]) + p.t
    assert Xc[0] == pytest.approx(0, abs=1e-9) and Xc[1] == pytest.approx(0, abs=1e-9) and Xc[2] == pytest.approx(650)


def test_refraction_consistency():
    C = np.array([300.0, 300.0, -680.0])
    Q = np.array([[0, 0, 0], [616, 616, 0], [300, 300, 0], [100, 500, 0]], float)
    P = apparent_points(Q, C, 3.0, 1.5)
    assert np.allclose(P[:, 2], -3.0)
    d = P - C
    d /= np.linalg.norm(d, axis=1, keepdims=True)
    back = refract_ray_to_plane(C, d, 3.0, 1.5)
    np.testing.assert_allclose(back, Q[:, :2], atol=1e-6)
    # at the corner the exit point lies ~1.1 mm from the pixel (3 mm glass, n=1.5)
    shift = np.linalg.norm(P[0, :2] - Q[0, :2])
    assert 0.8 < shift < 1.4
    assert np.linalg.norm(P[2, :2] - Q[2, :2]) < 1e-6
