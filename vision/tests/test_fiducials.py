"""Fiducial layout (contract section 2): pixel-exact references, no dictionary cross-talk."""
from pathlib import Path

import cv2
import numpy as np
import pytest

from tensei_vision import fiducials as F
from tensei_vision.detect import Detector

REF = Path(__file__).resolve().parents[1] / "reference"


def test_layout_constants():
    assert (F.MARKER_PX, F.QUIET_PX, F.TILE_PX, F.INSET_PX) == (128, 32, 192, 16)
    rects = {i: (u0, v0) for i, (_, u0, v0) in F.TILES.items()}
    assert rects == {0: (16, 16), 1: (1952, 16), 2: (1952, 1952), 3: (16, 1952),
                     4: (984, 16), 5: (1952, 984), 6: (984, 1952), 7: (16, 984)}
    np.testing.assert_array_equal(F.corners_px(0), [[48, 48], [176, 48], [176, 176], [48, 176]])
    for i in F.FID_IDS:  # tiles inside the board, not overlapping
        a, b, c, d = F.marker_square_px(i)
        assert 0 < a < c <= 2160 and 0 < b < d <= 2160


def test_scan_board_matches_reference_png():
    img = F.scan_board(128)
    ref = cv2.imread(str(REF / "scan_board_2160.png"), cv2.IMREAD_UNCHANGED)
    assert ref is not None, "run: python -m tensei_vision render-refs"
    assert ref.shape == (2160, 2160) and ref.dtype == np.uint8
    assert np.array_equal(img, ref)
    for i in F.FID_IDS:
        t = cv2.imread(str(REF / f"fiducial_tile_{i}.png"), cv2.IMREAD_UNCHANGED)
        assert np.array_equal(t, F.tile_image(i, 128))
    assert set(np.unique(img)) == {0, 16, 128}


def test_scan_board_pixels_follow_spec():
    img = F.scan_board(128)
    assert img[0, 0] == F.SCAN_BG and img[1080, 1080] == F.SCAN_BG
    assert img[16, 16] == 128 and img[47, 47] == 128 and img[48, 48] == 0 and img[175, 175] == 0 and img[176, 176] == 128
    assert img[15, 15] == F.SCAN_BG and img[208, 208] == F.SCAN_BG


def test_fiducials_detected_and_piece_dictionary_silent():
    img = F.scan_screen(128)
    det = Detector(fid_scale=0.5)
    d = det.detect(img)
    assert sorted(o.id for o in d.fiducials) == list(range(8))
    assert d.pieces == []
    for o in d.fiducials:  # sub-pixel corners where the contract says
        exp = F.corners_px(o.id) - 0.5  # OpenCV pixel centres at integers
        assert np.abs(o.corners - exp).max() < 0.75


def test_piece_markers_never_decode_as_fiducials():
    from tensei_vision.fiducials import piece_dictionary
    big = np.full((900, 1800), 255, np.uint8)
    for k in range(50):
        m = cv2.aruco.generateImageMarker(piece_dictionary(), k, 96, borderBits=1)
        r, c = divmod(k, 10)
        big[20 + r * 170: 116 + r * 170, 20 + c * 175: 116 + c * 175] = m
    d = Detector().detect(big)
    assert d.fiducials == []
    assert sorted(o.id for o in d.pieces) == list(range(50))


def test_reference_json_is_consistent():
    import json
    spec = json.loads((REF / "fiducials.json").read_text())
    assert spec["dictionary"] == "DICT_APRILTAG_36h11"
    for f in spec["fiducials"]:
        assert f["corners_px"] == F.corners_px(f["id"]).tolist()
        assert np.array_equal(np.array(f["bits_light_is_1"]), F.marker_bits(f["id"]))
