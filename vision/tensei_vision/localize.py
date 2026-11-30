"""Board pose from the screen fiducials and piece localisation (three methods)."""
from __future__ import annotations

import math
from dataclasses import dataclass

import cv2
import numpy as np

from . import fiducials as F
from .detect import MarkerObs
from .geometry import (Geometry, Intrinsics, Pose, apparent_points, heading_from_corners,
                       undistort_normalized)


@dataclass
class BoardPose:
    pose: Pose
    reproj_px: float
    fid_ids: list[int]
    H_norm_to_board: np.ndarray  # homography normalized undistorted image coords -> board mm (z=0)


def solve_board_pose(fids: list[MarkerObs], intr: Intrinsics, geo: Geometry,
                     min_fiducials: int = 2, robust: bool = True) -> BoardPose | None:
    """PnP on all visible fiducials. A tile partly hidden by a piece can still decode with displaced
    corners (seen in the simulation: reprojection 1.5-3 px, errors up to 2.8 mm); with >= 3 tiles the
    worst tile is dropped while that clearly improves the fit."""
    fids = [f for f in fids if f.id in F.TILES]
    best = _solve_board_pose(fids, intr, geo, min_fiducials)
    while robust and best is not None and best.reproj_px > 0.8 and len(fids) >= 3:
        cands = []
        for k in range(len(fids)):
            sub = fids[:k] + fids[k + 1:]
            bp = _solve_board_pose(sub, intr, geo, min_fiducials)
            if bp is not None:
                cands.append((bp.reproj_px, k, bp))
        if not cands:
            break
        err, k, bp = min(cands, key=lambda c: c[0])
        if err > 0.6 * best.reproj_px:
            break
        fids = fids[:k] + fids[k + 1:]
        best = bp
    return best


def _solve_board_pose(fids: list[MarkerObs], intr: Intrinsics, geo: Geometry,
                      min_fiducials: int = 2) -> BoardPose | None:
    if len(fids) < min_fiducials:
        return None
    img = np.concatenate([f.corners for f in fids]).astype(np.float64)
    Q = np.concatenate([np.column_stack([F.corners_mm(f.id, geo.pitch_mm), np.zeros(4)]) for f in fids])
    obj = Q.copy()
    pose = None
    for it in range(4):
        if pose is None:
            ok, rvec, tvec = cv2.solvePnP(obj, img, intr.K, intr.dist, flags=cv2.SOLVEPNP_IPPE)
        else:
            ok, rvec, tvec = cv2.solvePnP(obj, img, intr.K, intr.dist, rvec=pose.rvec.reshape(3, 1).copy(),
                                          tvec=pose.t.reshape(3, 1).copy(), useExtrinsicGuess=True,
                                          flags=cv2.SOLVEPNP_ITERATIVE)
        if not ok:
            return None
        rvec, tvec = cv2.solvePnPRefineLM(obj, img, intr.K, intr.dist, rvec, tvec)
        pose = Pose.from_rt(rvec, tvec)
        if pose.centre[2] > 0:  # camera must be above the screen (negative z)
            return None
        if geo.sheet_thickness_mm <= 0:
            break
        obj = apparent_points(Q, pose.centre, geo.sheet_thickness_mm, geo.sheet_index)
    proj, _ = cv2.projectPoints(obj, pose.rvec, pose.t, intr.K, intr.dist)
    err = float(np.sqrt(np.mean(np.sum((proj.reshape(-1, 2) - img) ** 2, axis=1))))
    n = undistort_normalized(img, intr)
    Hn, _ = cv2.findHomography(n, obj[:, :2], 0)
    return BoardPose(pose, err, sorted(f.id for f in fids), Hn)


def _diag_intersection(p: np.ndarray) -> np.ndarray:
    """Intersection of the diagonals TL-BR and TR-BL (projective image of the square centre)."""
    a, b, c, d = p
    x1 = np.cross(np.append(a, 1), np.append(c, 1))
    x2 = np.cross(np.append(b, 1), np.append(d, 1))
    x = np.cross(x1, x2)
    if abs(x[2]) < 1e-12:
        return p.mean(axis=0)
    return x[:2] / x[2]


@dataclass
class PieceObs:
    id: int
    x: float  # ray_plane (default), board mm
    y: float
    heading: float
    upright: bool
    side_ratio: float  # mean projected side / marker size
    pnp_xy: tuple[float, float]
    pnp_height: float
    scale_xy: tuple[float, float]
    img_side_px: float
    corners_board: np.ndarray


def localize_marker(obs: MarkerObs, bp: BoardPose, intr: Intrinsics, geo: Geometry) -> PieceObs:
    pose = bp.pose
    z = -geo.piece_top_mm
    n = undistort_normalized(obs.corners, intr)  # (4,2) normalized pinhole coords
    pts = np.vstack([n, _diag_intersection(n)])
    d_cam = np.column_stack([pts, np.ones(len(pts))])
    d = (pose.R.T @ d_cam.T).T
    C = pose.centre
    s = (z - C[2]) / d[:, 2]
    P = C[None, :2] + s[:, None] * d[:, :2]
    corners_b = P[:4]
    cx, cy = P[4]
    heading = heading_from_corners(corners_b)
    sides = np.linalg.norm(np.roll(corners_b, -1, axis=0) - corners_b, axis=1)
    diag = np.linalg.norm(corners_b[0] - corners_b[2]), np.linalg.norm(corners_b[1] - corners_b[3])
    side_ratio = float(np.mean(sides) / geo.marker_mm)
    upright = bool(np.all(np.abs(sides / geo.marker_mm - 1) < 0.14)
                   and abs(diag[0] / diag[1] - 1) < 0.12)

    # cross-check 1: per-marker solvePnP (IPPE_SQUARE), into the board frame
    s2 = geo.marker_mm / 2
    obj = np.array([[-s2, s2, 0], [s2, s2, 0], [s2, -s2, 0], [-s2, -s2, 0]], dtype=np.float64)
    ok, rv, tv = cv2.solvePnP(obj, obs.corners.astype(np.float64), intr.K, intr.dist,
                              flags=cv2.SOLVEPNP_IPPE_SQUARE)
    if ok:
        Xb = pose.R.T @ (tv.reshape(3) - pose.t)
        pnp_xy, pnp_h = (float(Xb[0]), float(Xb[1])), float(-Xb[2])
    else:
        pnp_xy, pnp_h = (float("nan"), float("nan")), float("nan")

    # cross-check 2: spec 4.4 approximation: z=0 homography then scale toward the image centre
    def hmap(p):
        v = bp.H_norm_to_board @ np.array([p[0], p[1], 1.0])
        return v[:2] / v[2]
    pz = hmap(pts[4])
    nadir = hmap((0.0, 0.0))
    Hc = geo.camera_height_mm
    k = (Hc - geo.piece_top_mm) / (Hc - geo.sheet_thickness_mm)  # homography plane = apparent fiducial plane
    sc = nadir + (pz - nadir) * k

    side_px = float(np.mean(np.linalg.norm(np.roll(obs.corners, -1, axis=0) - obs.corners, axis=1)))
    return PieceObs(obs.id, float(cx), float(cy), heading, upright, side_ratio, pnp_xy, pnp_h,
                    (float(sc[0]), float(sc[1])), side_px, corners_b)
