"""Scene building blocks: printed piece textures, pieces, arms, board textures, calibration targets."""
from __future__ import annotations

import math
from dataclasses import dataclass

import cv2
import numpy as np

from .. import fiducials as F
from ..geometry import BOARD_PX, FACE_MM, MARKER_MM, PIECE_HEIGHT_MM, PITCH_MM, SCREEN_H_PX, SCREEN_W_PX, front_from_heading
from .render import Box, Capsule, Face, srgb_to_linear

PAPER = 0.85
INK = 0.035
TOP_PX_PER_MM = 24


@dataclass
class PieceGT:
    id: int
    x: float
    y: float
    heading: float
    upright: bool = True
    present: bool = True
    marker_dx: float = 0.0  # sticker placement error (mm, in marker image axes)
    marker_dy: float = 0.0
    marker_rot: float = 0.0  # deg
    foreign_dict: str | None = None  # draw a marker from another dictionary


_tex_cache: dict = {}
_TEX_CACHE_MAX = 160  # entries (~6 MB per top texture): the glue error makes every scan's keys new


def _cache_put(key, tex):
    if len(_tex_cache) >= _TEX_CACHE_MAX:  # bounded: an unbounded cache grew a worker to 6 GB (REQ-0001 log)
        for k in list(_tex_cache)[: _TEX_CACHE_MAX // 2]:
            del _tex_cache[k]
    _tex_cache[key] = tex


def marker_top_texture(mid: int, dx=0.0, dy=0.0, rot=0.0, dict_id=None) -> np.ndarray:
    key = ("top", mid, round(dx, 3), round(dy, 3), round(rot, 3), dict_id)
    if key in _tex_cache:
        return _tex_cache[key]
    s = TOP_PX_PER_MM
    face = int(FACE_MM * s)
    msz = int(MARKER_MM * s)
    d = cv2.aruco.getPredefinedDictionary(cv2.aruco.DICT_4X4_50 if dict_id is None else dict_id)
    m = cv2.aruco.generateImageMarker(d, mid, msz, borderBits=1).astype(np.float32) / 255.0
    m = INK + (PAPER - INK) * m
    tex = np.full((face, face), PAPER, np.float32)
    c = face / 2
    M = cv2.getRotationMatrix2D((msz / 2, msz / 2), -rot, 1.0)
    M[0, 2] += c - msz / 2 + dx * s
    M[1, 2] += c - msz / 2 + dy * s
    tex = cv2.warpAffine(m, M, (face, face), dst=tex, flags=cv2.INTER_LINEAR, borderMode=cv2.BORDER_TRANSPARENT)
    # paper fibre texture + slight print non-uniformity
    rng = np.random.default_rng(mid * 7 + 1)
    tex = tex * (1 + 0.015 * cv2.GaussianBlur(rng.standard_normal(tex.shape).astype(np.float32), (0, 0), 2))
    tex = np.repeat(tex[..., None], 3, axis=2).astype(np.float32)
    _cache_put(key, tex)
    return tex


def side_texture(seed: int, which: int) -> np.ndarray:
    key = ("side", seed, which)
    if key in _tex_cache:
        return _tex_cache[key]
    rng = np.random.default_rng(seed * 13 + which)
    w, h = 240, 800
    base = rng.uniform(0.15, 0.8, 3)
    top = rng.uniform(0.15, 0.8, 3)
    g = np.linspace(0, 1, h, dtype=np.float32)[:, None, None]
    img = (base[None, None] * (1 - g) + top[None, None] * g) * np.ones((h, w, 3), np.float32)
    img = (img * 255).astype(np.uint8)
    skin = tuple(int(v) for v in rng.uniform(140, 230, 3))
    cloth = tuple(int(v) for v in rng.uniform(20, 230, 3))
    hair = tuple(int(v) for v in rng.uniform(10, 160, 3))
    cv2.ellipse(img, (120, 470), (85, 260), 0, 0, 360, cloth, -1)
    cv2.circle(img, (120, 190), 62, skin, -1)
    cv2.ellipse(img, (120, 160), (70, 50), 0, 180, 360, hair, -1)
    for _ in range(6):
        p = tuple(int(v) for v in rng.integers(0, [w, h]))
        cv2.circle(img, p, int(rng.integers(6, 30)), tuple(int(v) for v in rng.uniform(0, 255, 3)), -1)
    cv2.rectangle(img, (0, 720), (w, 800), (240, 240, 240), -1)
    cv2.putText(img, f"#{seed}", (40, 778), cv2.FONT_HERSHEY_SIMPLEX, 1.6, (30, 30, 30), 3)
    tex = cv2.GaussianBlur(srgb_to_linear(img), (0, 0), 0.8) * 0.9
    _cache_put(key, tex)
    return tex


def piece_box(gt: PieceGT, base_z: float, dict_id=None) -> Box:
    """base_z: height of the piece bottom above the display plane (sheet + felt), mm."""
    fx, fy = front_from_heading(gt.heading)
    up = np.array([-fx, -fy, 0.0])  # marker up = piece back
    right = np.array([-up[1], up[0], 0.0])
    hf = FACE_MM / 2
    top = marker_top_texture(gt.id, gt.marker_dx, gt.marker_dy, gt.marker_rot, dict_id)
    sides = {k: side_texture(gt.id, k) for k in range(4)}
    if gt.upright:
        axes = np.array([right, up, [0, 0, -1.0]])
        half = np.array([hf, hf, PIECE_HEIGHT_MM / 2])
        centre = np.array([gt.x, gt.y, -(base_z + PIECE_HEIGHT_MM / 2)])
        faces = {
            (2, 1): Face(top, 0, 1, 1, -1),
            (0, 1): Face(sides[0], 1, 1, 2, -1),
            (0, -1): Face(sides[1], 1, -1, 2, -1),
            (1, 1): Face(sides[2], 0, -1, 2, -1),
            (1, -1): Face(sides[3], 0, 1, 2, -1),
        }
    else:
        # lying on its back side: long axis along the piece's former "up" (back direction)
        long_ax = up
        axes = np.array([right, [0, 0, -1.0], long_ax])
        half = np.array([hf, hf, PIECE_HEIGHT_MM / 2])
        centre = np.array([gt.x, gt.y, -(base_z + hf)])
        faces = {
            (2, 1): Face(top, 0, 1, 1, -1),  # marker on the end face, now vertical
            (1, 1): Face(sides[0], 0, 1, 2, -1),
            (0, 1): Face(sides[1], 1, 1, 2, -1),
            (0, -1): Face(sides[2], 1, -1, 2, -1),
        }
    return Box(centre, axes, half, faces, (0.6, 0.6, 0.6), tag=f"piece{gt.id}")


def arm(hand_xy, hand_z, from_side: str, board_mm: float, rng: np.random.Generator, sleeve=None) -> list[Capsule]:
    hx, hy = hand_xy
    if from_side == "bottom":
        sx, sy = hx + rng.uniform(-80, 80), board_mm + 350
    elif from_side == "top":
        sx, sy = hx + rng.uniform(-80, 80), -350
    elif from_side == "left":
        sx, sy = -350, hy + rng.uniform(-80, 80)
    else:
        sx, sy = board_mm + 350, hy + rng.uniform(-80, 80)
    shoulder = np.array([sx, sy, hand_z - 120.0])
    hand = np.array([hx, hy, hand_z])
    sl = sleeve if sleeve is not None else tuple(float(v) for v in rng.uniform(0.05, 0.6, 3))
    skin = tuple(float(v) for v in (np.array([0.33, 0.42, 0.62]) * rng.uniform(0.6, 1.2)))
    wrist = hand + (shoulder - hand) / np.linalg.norm(shoulder - hand) * 90
    return [Capsule(shoulder, wrist, 42.0, sl), Capsule(wrist, hand, 38.0, skin)]


def bright_game_board(seed: int = 3) -> np.ndarray:
    """A colourful, high-contrast game board (terrain, road, UI) as BGR 2160x2160 uint8."""
    rng = np.random.default_rng(seed)
    n = BOARD_PX
    low = rng.standard_normal((27, 27, 3)).astype(np.float32)
    low = cv2.resize(low, (n, n), interpolation=cv2.INTER_CUBIC)
    base = np.array([60, 150, 90], np.float32)  # grass (BGR)
    img = np.clip(base + 45 * low, 0, 255)
    det = rng.standard_normal((n // 4, n // 4)).astype(np.float32)
    img += cv2.resize(det, (n, n))[..., None] * 18
    img = np.clip(img, 0, 255).astype(np.uint8)
    pts = np.array([[0, 300], [700, 420], [900, 1100], [1500, 1300], [1700, 1900], [2160, 2000]], np.int32)
    cv2.polylines(img, [pts], False, (150, 190, 215), 150)
    cv2.polylines(img, [pts], False, (110, 150, 180), 8)
    for _ in range(40):
        c = tuple(int(v) for v in rng.integers(0, n, 2))
        col = tuple(int(v) for v in rng.integers(0, 255, 3))
        if rng.random() < 0.5:
            cv2.rectangle(img, c, (c[0] + int(rng.integers(40, 160)), c[1] + int(rng.integers(40, 160))), col, -1)
        else:
            cv2.circle(img, c, int(rng.integers(20, 90)), col, -1)
    for _ in range(25):
        c = tuple(int(v) for v in rng.integers(0, n - 200, 2))
        cv2.rectangle(img, c, (c[0] + 180, c[1] + 26), (20, 20, 20), -1)
        cv2.rectangle(img, (c[0] + 3, c[1] + 3), (c[0] + int(rng.integers(20, 177)), c[1] + 23), (40, 40, 230), -1)
        cv2.putText(img, "HP", (c[0], c[1] - 6), cv2.FONT_HERSHEY_SIMPLEX, 1.0, (255, 255, 255), 2)
    for _ in range(12):  # checker-like UI icons (marker-ish distractors)
        c = rng.integers(100, n - 200, 2)
        sz = int(rng.integers(50, 110))
        bits = rng.integers(0, 2, (4, 4))
        cv2.rectangle(img, tuple(int(v) for v in c), tuple(int(v) for v in c + sz), (0, 0, 0), -1)
        cell = sz / 6
        for i in range(4):
            for j in range(4):
                if bits[i, j]:
                    p0 = (int(c[0] + (j + 1) * cell), int(c[1] + (i + 1) * cell))
                    cv2.rectangle(img, p0, (int(p0[0] + cell), int(p0[1] + cell)), (255, 255, 255), -1)
    return img


def screen_texture(mode: str, fid_white: int = F.FID_WHITE_DEFAULT) -> np.ndarray:
    """Full 3840x2160 BGR screen content."""
    if mode == "scan":
        g = F.scan_screen(fid_white)
        return np.repeat(g[..., None], 3, axis=2)
    if mode in ("bright", "bright_nofid"):
        scr = np.zeros((SCREEN_H_PX, SCREEN_W_PX, 3), np.uint8)
        board = bright_game_board()
        if mode == "bright":
            board = F.overlay_fiducials(board, fid_white)
        scr[:, :BOARD_PX] = board
        scr[:, BOARD_PX:] = (70, 50, 40)
        for k in range(12):
            cv2.rectangle(scr, (2250, 120 + 160 * k), (3750, 240 + 160 * k), (200, 200, 200), -1)
        return scr
    if mode == "dark":
        return np.full((SCREEN_H_PX, SCREEN_W_PX, 3), F.SCAN_BG, np.uint8)
    raise ValueError(mode)


def target_box(tex_gray: np.ndarray, size_mm: tuple, centre, rot_xyz_deg) -> Box:
    """A flat printed target (e.g. ChArUco on paper/board), texture face toward the camera."""
    rx, ry, rz = (math.radians(a) for a in rot_xyz_deg)
    Rx = np.array([[1, 0, 0], [0, math.cos(rx), -math.sin(rx)], [0, math.sin(rx), math.cos(rx)]])
    Ry = np.array([[math.cos(ry), 0, math.sin(ry)], [0, 1, 0], [-math.sin(ry), 0, math.cos(ry)]])
    Rz = np.array([[math.cos(rz), -math.sin(rz), 0], [math.sin(rz), math.cos(rz), 0], [0, 0, 1]])
    R = Rz @ Ry @ Rx
    axes = (R @ np.array([[1, 0, 0], [0, 1, 0], [0, 0, -1.0]]).T).T
    tex = tex_gray.astype(np.float32) / 255.0
    tex = INK + (PAPER - INK) * tex
    tex = np.repeat(tex[..., None], 3, axis=2)
    faces = {(2, 1): Face(tex, 0, 1, 1, 1)}
    return Box(np.asarray(centre, float), axes, np.array([size_mm[0] / 2, size_mm[1] / 2, 1.0]), faces, (0.3, 0.3, 0.3), "target")
