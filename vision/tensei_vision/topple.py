"""Toppled-piece finder (spec 4.4 / contract 3.2: a toppled piece is PIECE_NOT_UPRIGHT, not just "missing").

A piece lying on the screen turns its marker sideways, so the marker decoder usually never sees it and the
scan used to fail with MISSING_PIECES only (REQ-0012 hardware-chain finding). During a scan the board is a
dark single colour (spec 4.4), so anything bright and *static* on the board plane that is not explained by
a decoded piece, a fiducial tile or the image border is an object lying on the board. A 30x30x100 mm prism
lying on its side has a characteristic footprint (about 30-45 mm x 100-140 mm in the board-plane view).

Method (per scan, cheap: ~10 ms per frame on 960x540 thumbnails):
1. every frame's grey thumbnail is warped to a top view of the board plane (2 mm cells) with that frame's
   board pose and the lens model;
2. a low per-cell percentile over the frames keeps static objects and drops passing hands and arms;
3. cells covered by a decoded piece (base square up to its top square pushed outward by the parallax
   H/(H-h)) are masked;
4. the expected scan screen (background + fiducial tiles, contract §2.1) is fitted to the view with three
   grey levels (background, tile white, tile black) and compared with a 1-cell alignment tolerance, so a
   piece lying across a fiducial tile is still seen (Blender `bl_toppled_missing`: it hid fiducial 0);
5. cells that differ from the expected screen form blobs; a blob of lying-piece size that does not touch
   the image border is reported as a toppled-piece candidate.
"""
from __future__ import annotations

import math

import cv2
import numpy as np

from . import fiducials as F
from .geometry import FACE_MM, Geometry, Intrinsics, board_mm, front_from_heading, project

THUMB_W = 960
CELL_MM = 2.0
MAX_FRAMES = 12
PERCENTILE = 25
MIN_AREA_MM2 = 1200.0
MAX_AREA_MM2 = 9000.0
LYING_LEN_MM = (70.0, 170.0)
LYING_WID_MM = (22.0, 75.0)
MIN_FILL = 0.45  # blob area / its rotated bounding box: a lying prism is compact (sim 0.53-0.81, Blender 0.53)
DARK_BG_MAX = 150.0  # grey level; auto exposure lifts the dark scan screen to ~80 (phone simulation)
FLAT_MAD_MAX = 12.0  # a textured (game) board is not the uniform scan screen -> skip


def make_thumb(gray: np.ndarray) -> np.ndarray:
    s = THUMB_W / gray.shape[1]
    if s >= 1:
        return gray.copy()
    return cv2.resize(gray, None, fx=s, fy=s, interpolation=cv2.INTER_AREA)


def _grid(geo: Geometry) -> tuple[int, np.ndarray]:
    n = int(round(board_mm(geo.pitch_mm) / CELL_MM))
    xs = (np.arange(n) + 0.5) * CELL_MM
    gx, gy = np.meshgrid(xs, xs)
    return n, np.column_stack([gx.ravel(), gy.ravel(), np.zeros(gx.size)])


def top_view(thumb: np.ndarray, pose, intr: Intrinsics, geo: Geometry) -> tuple[np.ndarray, np.ndarray]:
    """Board-plane view (n x n cells of CELL_MM) and the mask of cells that are inside the image."""
    n, pts = _grid(geo)
    it = intr.scaled(thumb.shape[1], thumb.shape[0])
    uv = project(pts, pose, it).astype(np.float32)
    mx, my = uv[:, 0].reshape(n, n), uv[:, 1].reshape(n, n)
    tv = cv2.remap(thumb, mx, my, cv2.INTER_LINEAR, borderMode=cv2.BORDER_CONSTANT, borderValue=0)
    h, w = thumb.shape[:2]
    inside = (mx >= 2) & (my >= 2) & (mx <= w - 3) & (my <= h - 3)
    return tv, inside


def _square(x: float, y: float, heading: float, half: float) -> np.ndarray:
    fx, fy = front_from_heading(heading)
    u = np.array([fx, fy])
    v = np.array([-fy, fx])
    c = np.array([x, y])
    return np.array([c + half * (a * u + b * v) for a, b in ((1, 1), (1, -1), (-1, -1), (-1, 1))])


_EXPECTED: dict = {}


def expected_layers(n: int) -> tuple[np.ndarray, np.ndarray]:
    """Fractions of fiducial white and fiducial black per cell of the scan board (contract §2.1)."""
    if n not in _EXPECTED:
        b = F.scan_board(255)
        white = cv2.resize((b == 255).astype(np.float32), (n, n), interpolation=cv2.INTER_AREA)
        black = cv2.resize((b == F.FID_BLACK).astype(np.float32), (n, n), interpolation=cv2.INTER_AREA)
        _EXPECTED[n] = (white, black)
    return _EXPECTED[n]


def _min_shift_residual(obs: np.ndarray, pred: np.ndarray) -> np.ndarray:
    """|obs - pred| minimised over +-1 cell shifts of pred (pose and blur tolerance)."""
    pad = np.pad(pred, 1, mode="edge")
    n0, n1 = obs.shape
    best = None
    for dy in range(3):
        for dx in range(3):
            r = np.abs(obs - pad[dy:dy + n0, dx:dx + n1])
            best = r if best is None else np.minimum(best, r)
    return best


def known_mask(n: int, geo: Geometry, cam_xyz: np.ndarray, pieces_xyh: list[tuple[float, float, float]]) -> np.ndarray:
    m = np.zeros((n, n), np.uint8)
    H = float(-cam_xyz[2])
    k = H / max(H - geo.piece_top_mm, 1.0)
    C = np.asarray(cam_xyz[:2], float)
    for x, y, hd in pieces_xyh:
        base = _square(x, y, hd, FACE_MM / 2 + 3.0)
        top = C + (base - C) * k
        hull = cv2.convexHull((np.vstack([base, top]) / CELL_MM).astype(np.float32)).astype(np.int32)
        cv2.fillConvexPoly(m, hull, 255)
    return cv2.dilate(m, np.ones((5, 5), np.uint8))


def find_objects(thumbs: list[np.ndarray], poses: list, intr: Intrinsics, geo: Geometry,
                 pieces_xyh: list[tuple[float, float, float]]) -> tuple[list[dict], dict]:
    """Static unexplained objects on the board plane. Returns (objects, info)."""
    if not thumbs:
        return [], {"skipped": "no thumbnails"}
    if len(thumbs) > MAX_FRAMES:
        idx = np.linspace(0, len(thumbs) - 1, MAX_FRAMES).round().astype(int)
        thumbs = [thumbs[i] for i in idx]
        poses = [poses[i] for i in idx]
    views, insides = [], []
    for th, bp in zip(thumbs, poses):
        v, ins = top_view(th, bp.pose, intr, geo)
        views.append(v)
        insides.append(ins)
    low = np.percentile(np.stack(views).astype(np.float32), PERCENTILE, axis=0)
    inside = np.logical_and.reduce(insides)
    n = low.shape[0]
    cam = np.median(np.array([bp.pose.centre for bp in poses]), axis=0)
    known = known_mask(n, geo, cam, pieces_xyh)
    free = inside & (known == 0)
    info: dict = {"cells_free": round(float(free.mean()), 3)}
    if free.sum() < 0.25 * free.size:
        info["skipped"] = "too little free board in view"
        return [], info
    white, black = expected_layers(n)
    plain = free & (white < 0.01) & (black < 0.01)
    bg = float(np.median(low[plain]))
    mad = float(np.median(np.abs(low[plain] - bg)))
    info["bg"] = round(bg, 1)
    info["mad"] = round(mad, 2)
    if bg > DARK_BG_MAX or mad > FLAT_MAD_MAX:
        info["skipped"] = "board is not dark (scan screen not shown?)"
        return [], info
    # fit obs = bg + w * white + k * black on the free cells (robust: refit without the worst 20 %)
    A = np.column_stack([np.ones(int(free.sum())), white[free], black[free]])
    y = low[free]
    coef = np.linalg.lstsq(A, y, rcond=None)[0]
    r = np.abs(A @ coef - y)
    keep = r <= np.percentile(r, 80)
    coef = np.linalg.lstsq(A[keep], y[keep], rcond=None)[0]
    pred = coef[0] + coef[1] * white + coef[2] * black
    info["fit"] = [round(float(c), 1) for c in coef]
    res = _min_shift_residual(low, pred)
    noise = float(np.median(res[plain])) * 1.4826 + mad
    thr = max(18.0, 6.0 * noise)
    info["thr"] = round(thr, 1)
    fg = ((res > thr) & free).astype(np.uint8)
    fg = cv2.morphologyEx(fg, cv2.MORPH_OPEN, np.ones((3, 3), np.uint8))
    fg = cv2.morphologyEx(fg, cv2.MORPH_CLOSE, np.ones((5, 5), np.uint8))
    near_border = cv2.erode(inside.astype(np.uint8), np.ones((7, 7), np.uint8)) == 0
    nlab, lab, stats, _ = cv2.connectedComponentsWithStats(fg, connectivity=8)
    out = []
    for i in range(1, nlab):
        area = float(stats[i, cv2.CC_STAT_AREA]) * CELL_MM ** 2
        if area < MIN_AREA_MM2:
            continue
        comp = lab == i
        ys, xs = np.nonzero(comp)
        (cx, cy), (w, h), _ang = cv2.minAreaRect(np.column_stack([xs, ys]).astype(np.float32))
        L, W = max(w, h) * CELL_MM + CELL_MM, min(w, h) * CELL_MM + CELL_MM
        touches = bool((comp & near_border).any())
        lying = (not touches and LYING_LEN_MM[0] <= L <= LYING_LEN_MM[1]
                 and LYING_WID_MM[0] <= W <= LYING_WID_MM[1] and area <= MAX_AREA_MM2 and area / (L * W) >= MIN_FILL)
        out.append({"x_mm": round((cx + 0.5) * CELL_MM, 1), "y_mm": round((cy + 0.5) * CELL_MM, 1),
                    "length_mm": round(L, 1), "width_mm": round(W, 1), "area_mm2": round(area),
                    "touches_image_border": touches, "lying_piece": lying})
    return out, info
