"""Printables: physical dimensions verified from the PDF content streams (points -> mm)."""
import re

import cv2
import numpy as np
import pytest

from tensei_vision import calib, printables as P

pytestmark = pytest.mark.printables
MM = 72.0 / 25.4
RE_RECT = re.compile(rb"([-\d.]+) ([-\d.]+) ([-\d.]+) ([-\d.]+) re")


def page_rects(page):
    data = page.get_contents().get_data()
    return [tuple(float(v) / MM for v in m.groups()) for m in RE_RECT.finditer(data)]


@pytest.fixture(scope="module")
def pdfs(tmp_path_factory):
    out = tmp_path_factory.mktemp("printables")
    paths = P.write_all(out)
    from pypdf import PdfReader
    return {p.name: PdfReader(str(p)) for p in paths}


def test_a4_pages(pdfs):
    for name, r in pdfs.items():
        for pg in r.pages:
            w, h = float(pg.mediabox.width) / MM, float(pg.mediabox.height) / MM
            assert w == pytest.approx(210.0, abs=0.05) and h == pytest.approx(297.0, abs=0.05), name


def test_marker_sheets_dimensions(pdfs):
    r = pdfs["marker_sheets_ids_0-49.pdf"]
    assert len(r.pages) == 2
    n_cut = 0
    for pg in r.pages:
        rects = page_rects(pg)
        cuts = [q for q in rects if abs(q[2] - 30) < 0.01 and abs(q[3] - 30) < 0.01]
        n_cut += len(cuts)
        # every 30 mm cut square has the 20 mm marker centred with 5 mm white margins: the black
        # border cells span exactly [x+5, x+25]
        cell = 20.0 / 6
        for (x, y, w, h) in cuts:
            inner = [q for q in rects if q[0] >= x - 1e-6 and q[0] + q[2] <= x + 30 + 1e-6 and q[1] >= y - 1e-6
                     and q[1] + q[3] <= y + 30 + 1e-6 and q is not None and not (abs(q[2] - 30) < 0.01)]
            xs = [q[0] for q in inner] + [q[0] + q[2] for q in inner]
            ys = [q[1] for q in inner] + [q[1] + q[3] for q in inner]
            assert min(xs) == pytest.approx(x + 5, abs=0.01) and max(xs) == pytest.approx(x + 25, abs=0.01)
            assert min(ys) == pytest.approx(y + 5, abs=0.01) and max(ys) == pytest.approx(y + 25, abs=0.01)
            for q in inner:
                assert (q[3] / cell) == pytest.approx(round(q[3] / cell), abs=1e-3)  # whole cells (3.33 mm)
        # 100 mm scale bar
        assert any(abs(q[2] - 100) < 0.01 and abs(q[3] - 2) < 0.01 for q in rects)
        # cut squares fully inside a 5 mm printer margin
        for (x, y, w, h) in cuts:
            assert x >= 5 and y + h <= 297 - 5
    assert n_cut == 50


def test_marker_cells_decode():
    for mid in (0, 7, 23, 49):
        rects = P.sticker(mid, 0, 0)
        img = P.rasterize(rects, 30, 30, 10)
        img = cv2.copyMakeBorder(img, 20, 20, 20, 20, cv2.BORDER_CONSTANT, value=255)
        det = cv2.aruco.ArucoDetector(cv2.aruco.getPredefinedDictionary(cv2.aruco.DICT_4X4_50))
        c, ids, _ = det.detectMarkers(img)
        assert ids is not None and list(ids.ravel()) == [mid]
        # upright: the marker's TL corner is the top-left of the drawing
        assert c[0][0][0][0] < 300 / 2 and c[0][0][0][1] < 300 / 2


def test_piece_net_dimensions(pdfs):
    r = pdfs["piece_net_template.pdf"]
    rects = page_rects(r.pages[0])
    panels = [q for q in rects if abs(q[2] - 30) < 0.01 and abs(q[3] - 100) < 0.01]
    assert len(panels) == 4
    xs = sorted(q[0] for q in panels)
    assert np.allclose(np.diff(xs), 30.0, atol=0.01)  # contiguous side panels
    squares = [q for q in rects if abs(q[2] - 30) < 0.01 and abs(q[3] - 30) < 0.01]
    assert len(squares) == 2  # top and bottom faces
    top = min(squares, key=lambda q: q[1])
    assert top[1] + 30 == pytest.approx(min(q[1] for q in panels), abs=0.01)  # attached to the panel row
    assert top[0] == pytest.approx(xs[0], abs=0.01)  # above the front panel
    rn = pdfs["piece_nets_ids_0-49.pdf"]
    assert len(rn.pages) == 50


def test_calibration_target_matches_opencv_board(pdfs):
    rects = P.charuco_rects(0, 0)
    w = calib.A4_SQUARES[0] * calib.A4_SQUARE_MM
    h = calib.A4_SQUARES[1] * calib.A4_SQUARE_MM
    mine = P.rasterize(rects, w, h, 10)
    ref = calib.a4_board_image(10.0)
    assert mine.shape == ref.shape
    assert np.mean(mine != ref) < 0.005  # identical up to rounding of cell edges (sub-pixel)
    rects_pdf = page_rects(pdfs["calibration_target_charuco_a4.pdf"].pages[0])
    sq = [q for q in rects_pdf if abs(q[2] - 27) < 0.01 and abs(q[3] - 27) < 0.01]
    assert len(sq) == 35


RE_IMG = re.compile(rb"q\s+([-\d.]+) 0 0 ([-\d.]+) ([-\d.]+) ([-\d.]+) cm\s+/(\S+) Do\s+Q")
SIDE_RGB = {"front": (220, 30, 30), "left": (30, 200, 30), "back": (30, 30, 220), "right": (200, 200, 30)}


def _fake_bake(d, students):
    import json
    from PIL import Image
    man = {"format": "tensei-piece-art/1", "dpi": 300, "side_px": [354, 1181], "students": []}
    for sid, mid in students:
        art = {}
        for side, rgb in SIDE_RGB.items():
            a = np.zeros((1181, 354, 4), np.uint8)
            a[100:1100, 40:314] = (*rgb, 255)  # opaque figure, transparent margin
            (d / "art" / sid).mkdir(parents=True, exist_ok=True)
            Image.fromarray(a).save(d / "art" / sid / f"{side}.png", dpi=(300, 300))
            art[side] = f"art/{sid}/{side}.png"
        man["students"].append({"id": sid, "display_name": sid.upper(), "marker_id": mid, "art": art})
    (d / "manifest.json").write_text(json.dumps(man))


def test_class_nets_art_placement_and_marker(tmp_path):
    """Personalised nets: each side image lands exactly on its 30 x 100 mm panel, in the order that puts every
    flank on the right side of the folded piece; the top face carries the student's marker id."""
    from pypdf import PdfReader
    bake = tmp_path / "bake"
    _fake_bake(bake, [("bbb", 17), ("aaa", 3)])
    paths = P.class_nets(bake, tmp_path / "out")
    r = PdfReader(str(paths[0]))
    assert len(r.pages) == 2
    lay = P.net_layout()
    for pg, mid in zip(r.pages, (3, 17)):  # sorted by marker id
        data = pg.get_contents().get_data()
        draws = RE_IMG.findall(data)
        assert len(draws) == 4
        by_name = {}
        for im in pg.images:
            by_name[im.name.rsplit(".", 1)[0] if im.name.endswith((".png", ".jpg")) else im.name] = im
        for (w, h, x, y, name), side in zip(draws, P.STRIP_ORDER):
            px, py, pw, ph = lay["panels"][side]
            assert float(w) / MM == pytest.approx(30.0, abs=0.01) and float(h) / MM == pytest.approx(100.0, abs=0.01)
            assert float(x) / MM == pytest.approx(px, abs=0.01)
            assert (297.0 - float(y) / MM - 100.0) == pytest.approx(py, abs=0.01)
            key = name.decode()
            im = next(v for k, v in by_name.items() if key in k or k in key)
            rgb = np.asarray(im.image.convert("RGB"))[590, 177]
            assert np.allclose(rgb, SIDE_RGB[side], atol=3), (side, rgb)
        # the marker on the top face decodes to the student's id
        tx, ty, tw, th = lay["top"]
        rects = [P.Rect(q[0], 297.0 - q[1] - q[3], q[2], q[3]) for q in page_rects(pg)
                 if q[0] >= tx - 1e-6 and q[0] + q[2] <= tx + 30 + 1e-6 and 297.0 - q[1] - q[3] >= ty - 1e-6
                 and 297.0 - q[1] <= ty + 30 + 1e-6 and q[2] < 29]
        img = P.rasterize([P.Rect(q.x - tx, q.y - ty, q.w, q.h) for q in rects], 30, 30, 10)
        img = cv2.copyMakeBorder(img, 20, 20, 20, 20, cv2.BORDER_CONSTANT, value=255)
        det = cv2.aruco.ArucoDetector(cv2.aruco.getPredefinedDictionary(cv2.aruco.DICT_4X4_50))
        c, ids, _ = det.detectMarkers(img)
        assert ids is not None and list(ids.ravel()) == [mid]
        assert c[0][0][0][1] < c[0][0][3][1]  # marker top edge toward the sheet top = the piece back
    assert len(list((tmp_path / "out" / "nets").glob("*.pdf"))) == 2
    assert (tmp_path / "out" / "marker_sheets_ids_0-49.pdf").is_file()
    import json
    res = P.verify_class_nets(paths[0], json.loads((tmp_path / "out" / "nets_index.json").read_text()))
    assert len(res) == 2 and all(r["ok"] for r in res), res


def test_class_nets_rejects_duplicate_marker_ids(tmp_path):
    _fake_bake(tmp_path, [("a", 5), ("b", 5)])
    with pytest.raises(ValueError):
        P.class_nets(tmp_path, tmp_path / "out")
