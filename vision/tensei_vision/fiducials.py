"""On-screen fiducials drawn by Unity during a scan (contract section 2)."""
from __future__ import annotations

import json
from dataclasses import dataclass
from pathlib import Path

import cv2
import numpy as np

from .geometry import BOARD_PX, SCREEN_H_PX, SCREEN_W_PX

FID_DICT_ID = cv2.aruco.DICT_APRILTAG_36h11
FID_DICT_NAME = "DICT_APRILTAG_36h11"
PIECE_DICT_ID = cv2.aruco.DICT_4X4_50
PIECE_DICT_NAME = "DICT_4X4_50"

CELL_PX = 16
MARKER_CELLS = 8  # 6x6 data + 1 border cell each side
MARKER_PX = CELL_PX * MARKER_CELLS  # 128
QUIET_PX = 2 * CELL_PX  # 32
TILE_PX = MARKER_PX + 2 * QUIET_PX  # 192
INSET_PX = 16

SCAN_BG = 16
FID_BLACK = 0
FID_WHITE_DEFAULT = 128

_far = BOARD_PX - INSET_PX - TILE_PX  # 1952
_mid = (BOARD_PX - TILE_PX) // 2  # 984
# id -> (name, tile u0, tile v0)
TILES = {
    0: ("top-left", INSET_PX, INSET_PX),
    1: ("top-right", _far, INSET_PX),
    2: ("bottom-right", _far, _far),
    3: ("bottom-left", INSET_PX, _far),
    4: ("top-middle", _mid, INSET_PX),
    5: ("right-middle", _far, _mid),
    6: ("bottom-middle", _mid, _far),
    7: ("left-middle", INSET_PX, _mid),
}
FID_IDS = tuple(sorted(TILES))


def fid_dictionary():
    return cv2.aruco.getPredefinedDictionary(FID_DICT_ID)


def piece_dictionary():
    return cv2.aruco.getPredefinedDictionary(PIECE_DICT_ID)


def marker_square_px(fid: int) -> tuple[int, int, int, int]:
    _, u0, v0 = TILES[fid]
    return u0 + QUIET_PX, v0 + QUIET_PX, u0 + QUIET_PX + MARKER_PX, v0 + QUIET_PX + MARKER_PX


def corners_px(fid: int) -> np.ndarray:
    """Outer black-square corners (TL, TR, BR, BL) in continuous board pixel coordinates."""
    a, b, c, d = marker_square_px(fid)
    return np.array([[a, b], [c, b], [c, d], [a, d]], dtype=np.float64)


def corners_mm(fid: int, pitch_mm: float) -> np.ndarray:
    return corners_px(fid) * pitch_mm


def marker_bits(fid: int) -> np.ndarray:
    """8x8 cell matrix, 1 = light, 0 = dark (border included)."""
    img = cv2.aruco.generateImageMarker(fid_dictionary(), fid, MARKER_CELLS, borderBits=1)
    return (img > 127).astype(np.uint8)


def tile_image(fid: int, fid_white: int = FID_WHITE_DEFAULT) -> np.ndarray:
    bits = marker_bits(fid)
    m = np.where(bits > 0, fid_white, FID_BLACK).astype(np.uint8)
    m = np.kron(m, np.ones((CELL_PX, CELL_PX), dtype=np.uint8))
    tile = np.full((TILE_PX, TILE_PX), fid_white, np.uint8)
    tile[QUIET_PX:QUIET_PX + MARKER_PX, QUIET_PX:QUIET_PX + MARKER_PX] = m
    return tile


def scan_board(fid_white: int = FID_WHITE_DEFAULT) -> np.ndarray:
    """2160x2160 grey scan board (uint8). Unity must reproduce it byte-exactly."""
    img = np.full((BOARD_PX, BOARD_PX), SCAN_BG, np.uint8)
    for fid, (_, u0, v0) in TILES.items():
        img[v0:v0 + TILE_PX, u0:u0 + TILE_PX] = tile_image(fid, fid_white)
    return img


def scan_screen(fid_white: int = FID_WHITE_DEFAULT) -> np.ndarray:
    img = np.full((SCREEN_H_PX, SCREEN_W_PX), SCAN_BG, np.uint8)
    img[:, :BOARD_PX] = scan_board(fid_white)
    return img


def overlay_fiducials(board_bgr: np.ndarray, fid_white: int = FID_WHITE_DEFAULT) -> np.ndarray:
    """Draw the fiducial tiles on top of any 2160x2160 board image (bright-board experiment)."""
    out = board_bgr.copy()
    for fid, (_, u0, v0) in TILES.items():
        t = tile_image(fid, fid_white)
        out[v0:v0 + TILE_PX, u0:u0 + TILE_PX] = t[..., None] if out.ndim == 3 else t
    return out


def spec_json(fid_white: int = FID_WHITE_DEFAULT) -> dict:
    return {
        "dictionary": FID_DICT_NAME, "cell_px": CELL_PX, "marker_px": MARKER_PX, "quiet_zone_px": QUIET_PX,
        "tile_px": TILE_PX, "inset_px": INSET_PX, "board_px": BOARD_PX,
        "colours_srgb": {"scan_background": [SCAN_BG] * 3, "fiducial_dark": [FID_BLACK] * 3,
                         "fiducial_light": [fid_white] * 3},
        "fiducials": [
            {"id": fid, "position": name, "tile_rect": [u0, v0, TILE_PX, TILE_PX],
             "marker_rect": list(marker_square_px(fid)),
             "corners_px": corners_px(fid).tolist(),
             "bits_light_is_1": marker_bits(fid).tolist()}
            for fid, (name, u0, v0) in sorted(TILES.items())
        ],
    }


def write_references(out_dir: Path, fid_white: int = FID_WHITE_DEFAULT) -> list[Path]:
    out_dir = Path(out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    written = []

    def w(name, img):
        p = out_dir / name
        cv2.imwrite(str(p), img, [cv2.IMWRITE_PNG_COMPRESSION, 9])
        written.append(p)

    w("scan_board_2160.png", scan_board(fid_white))
    w("scan_screen_3840x2160.png", scan_screen(fid_white))
    for fid in FID_IDS:
        w(f"fiducial_tile_{fid}.png", tile_image(fid, fid_white))
    p = out_dir / "fiducials.json"
    p.write_text(json.dumps(spec_json(fid_white), indent=1) + "\n")
    written.append(p)
    return written
