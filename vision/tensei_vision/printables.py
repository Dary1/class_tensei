"""Real-size A4 printables (spec 5.4): marker sheets for ids 0-49, the piece net, the calibration target.

All geometry is vector (exact rectangles in mm). Print at 100 % ("actual size", no fit-to-page);
every page carries a 100 mm scale bar to verify the printer.
"""
from __future__ import annotations

from dataclasses import dataclass
from pathlib import Path

import cv2
import numpy as np

from . import calib
from .geometry import FACE_MM, MARKER_MM, PIECE_HEIGHT_MM

A4_W, A4_H = 210.0, 297.0
MM = 72.0 / 25.4  # points per mm

SHEET_COLS, SHEET_ROWS = 5, 6
SHEET_PITCH_X, SHEET_PITCH_Y = 38.0, 42.0
SHEET_X0 = (A4_W - (SHEET_COLS - 1) * SHEET_PITCH_X - FACE_MM) / 2  # left of the first cut square
SHEET_Y0 = 30.0
GLUE_TAB_MM = 8.0


@dataclass
class Rect:  # top-left origin, mm
    x: float
    y: float
    w: float
    h: float
    fill: float | None = 0.0  # grey 0=black 1=white; None = no fill
    stroke: float | None = None  # line width in mm
    grey: float = 0.0
    dash: bool = False


def marker_cells(dict_id: int, mid: int, x: float, y: float, size: float) -> list[Rect]:
    """Black cells of an ArUco marker (incl. border) as rectangles; cell = size / (bits + 2)."""
    d = cv2.aruco.getPredefinedDictionary(dict_id)
    n = d.markerSize + 2
    bits = cv2.aruco.generateImageMarker(d, mid, n, borderBits=1)
    c = size / n
    out = []
    for i in range(n):
        j = 0
        while j < n:
            if bits[i, j] < 128:  # merge horizontal runs of black cells
                k = j
                while k < n and bits[i, k] < 128:
                    k += 1
                out.append(Rect(x + j * c, y + i * c, (k - j) * c, c))
                j = k
            else:
                j += 1
    return out


def sticker(mid: int, x: float, y: float) -> list[Rect]:
    """30 x 30 mm top-face sticker with cut line at (x, y) top-left: 20 mm marker centred, 5 mm margins."""
    m = (FACE_MM - MARKER_MM) / 2
    return [Rect(x, y, FACE_MM, FACE_MM, fill=None, stroke=0.1, grey=0.55)] + \
        marker_cells(cv2.aruco.DICT_4X4_50, mid, x + m, y + m, MARKER_MM)


def charuco_rects(x0: float, y0: float) -> list[Rect]:
    """A4 ChArUco target (7x10 squares of 27 mm, 20 mm DICT_5X5_1000 markers) as rectangles."""
    b = calib.a4_board()
    sq = calib.A4_SQUARE_MM
    nx, ny = calib.A4_SQUARES
    out = []
    # chessboard: OpenCV puts markers on the white squares; the black ones are where (r + c) is even
    for r in range(ny):
        for c in range(nx):
            if (r + c) % 2 == 0:
                out.append(Rect(x0 + c * sq, y0 + r * sq, sq, sq))
    for mid, pts in zip(b.getIds().ravel(), b.getObjPoints()):
        p = np.asarray(pts).reshape(4, 3)
        out += marker_cells(calib.CALIB_DICT, int(mid), x0 + float(p[0, 0]), y0 + float(p[0, 1]), calib.A4_MARKER_MM)
    return out


def rasterize(rects: list[Rect], w_mm: float, h_mm: float, px_per_mm: float) -> np.ndarray:
    img = np.full((int(round(h_mm * px_per_mm)), int(round(w_mm * px_per_mm))), 255, np.uint8)
    for r in rects:
        if r.fill is None:
            continue
        x0, y0 = int(round(r.x * px_per_mm)), int(round(r.y * px_per_mm))
        x1, y1 = int(round((r.x + r.w) * px_per_mm)), int(round((r.y + r.h) * px_per_mm))
        img[y0:y1, x0:x1] = int(r.fill * 255)
    return img


# ------------------------------------------------------------------ PDF writer
class Pdf:
    def __init__(self, path: Path, title: str):
        from reportlab.lib.pagesizes import A4
        from reportlab.pdfbase import pdfmetrics
        from reportlab.pdfbase.cidfonts import UnicodeCIDFont
        from reportlab.pdfgen import canvas
        pdfmetrics.registerFont(UnicodeCIDFont("HeiseiKakuGo-W5"))
        self.c = canvas.Canvas(str(path), pagesize=A4, pageCompression=0)
        self.c.setTitle(title)
        self.c.setAuthor("class_tensei")
        self.c.setCreator("tensei_vision.printables")

    def rects(self, rects: list[Rect]):
        c = self.c
        for r in rects:
            x, y = r.x * MM, (A4_H - r.y - r.h) * MM
            if r.fill is not None:
                c.setFillGray(r.fill)
                c.rect(x, y, r.w * MM, r.h * MM, stroke=0, fill=1)
            if r.stroke is not None:
                c.setStrokeGray(r.grey)
                c.setLineWidth(r.stroke * MM)
                c.setDash(2 * MM, 1.5 * MM) if r.dash else c.setDash()
                c.rect(x, y, r.w * MM, r.h * MM, stroke=1, fill=0)
        c.setDash()

    def line(self, x0, y0, x1, y1, width=0.15, grey=0.0, dash=False):
        c = self.c
        c.setStrokeGray(grey)
        c.setLineWidth(width * MM)
        c.setDash(2 * MM, 1.5 * MM) if dash else c.setDash()
        c.line(x0 * MM, (A4_H - y0) * MM, x1 * MM, (A4_H - y1) * MM)
        c.setDash()

    def poly(self, pts, width=0.15, grey=0.0, dash=False, close=True):
        for a, b in zip(pts, pts[1:] + ([pts[0]] if close else [])):
            self.line(a[0], a[1], b[0], b[1], width, grey, dash)

    def text(self, x, y, s, size=8.0, grey=0.0, centre=False, angle=0.0):
        c = self.c
        c.setFillGray(grey)
        c.setFont("HeiseiKakuGo-W5", size)
        c.saveState()
        c.translate(x * MM, (A4_H - y) * MM)
        c.rotate(angle)
        (c.drawCentredString if centre else c.drawString)(0, 0, s)
        c.restoreState()

    def scale_bar(self, x=20.0, y=287.0):
        self.rects([Rect(x, y - 2, 100.0, 2.0)])
        for k in range(0, 101, 10):
            self.line(x + k, y - 4, x + k, y, 0.15)
        self.text(x + 102, y - 0.3, "100 mm（印刷倍率100%の確認用 / scale check）", 6.5)

    def image(self, src, x, y, w, h):
        """Places an image (path or RGBA/RGB uint8 array, top row first) at exactly w x h mm."""
        from reportlab.lib.utils import ImageReader
        if isinstance(src, np.ndarray):
            from PIL import Image
            src = Image.fromarray(src)
        self.c.drawImage(ImageReader(src), x * MM, (A4_H - y - h) * MM, w * MM, h * MM, mask="auto")

    def page(self):
        self.c.showPage()

    def save(self):
        self.c.save()


def marker_sheets_pdf(path: Path, ids=range(50)) -> Path:
    pdf = Pdf(path, "class_tensei marker sheets DICT_4X4_50")
    ids = list(ids)
    per = SHEET_COLS * SHEET_ROWS
    pages = [ids[i:i + per] for i in range(0, len(ids), per)]
    for pn, chunk in enumerate(pages):
        pdf.text(SHEET_X0, 14, f"駒の上面マーカー（ArUco DICT_4X4_50）{pn + 1}/{len(pages)}", 11)
        pdf.text(SHEET_X0, 20, "実寸で印刷（倍率100%・つや消し紙）。灰色の線で 3×3 cm に切り、上面に貼る。"
                               "マーカーの上辺（↑側）を駒の背面に向ける。", 7)
        for k, mid in enumerate(chunk):
            r, c = divmod(k, SHEET_COLS)
            x = SHEET_X0 + c * SHEET_PITCH_X
            y = SHEET_Y0 + r * SHEET_PITCH_Y
            pdf.rects(sticker(mid, x, y))
            pdf.text(x + FACE_MM / 2, y + FACE_MM + 4.2, f"ID {mid}  ↑背面", 7, centre=True)
        pdf.scale_bar()
        pdf.page()
    pdf.save()
    return path


# Side panels left to right on the sheet. Folded with mountain folds (printed side out), the panel to the right of
# the front panel becomes the face on the right of a viewer who looks at the front face, i.e. the piece's own LEFT
# side; going right along the strip is counter-clockwise seen from above. (The first template said
# "front, right, back, left", which would put each side's art on the opposite flank -- fixed in REQ-0001.)
STRIP_ORDER = ("front", "left", "back", "right")
SIDE_JA = {"front": "正面（front）", "left": "左（駒の左）", "back": "背面（back）", "right": "右（駒の右）"}


def net_layout() -> dict:
    """Panel geometry of the net in mm (top-left origin), shared by the generator and the tests."""
    F, H, T = FACE_MM, PIECE_HEIGHT_MM, GLUE_TAB_MM
    x0 = (A4_W - (4 * F + T)) / 2
    y_top = 40.0
    y0 = y_top + F
    return {"x0": x0, "y_top": y_top, "y0": y0,
            "panels": {side: (x0 + i * F, y0, F, H) for i, side in enumerate(STRIP_ORDER)},
            "top": (x0, y_top, F, F), "bottom": (x0, y0 + H, F, F)}


def piece_net_pages(pdf: Pdf, mid: int | None, art: dict | None = None, name: str | None = None):
    """3 x 3 x 10 cm prism net: 4 side panels in a row, top and bottom squares, glue tabs.
    art: optional {side: PNG path or RGBA array} (tensei-piece-art/1, 30 x 100 mm per side)."""
    F, H, T = FACE_MM, PIECE_HEIGHT_MM, GLUE_TAB_MM
    lay = net_layout()
    x0, y_top, y0 = lay["x0"], lay["y_top"], lay["y0"]
    # side panels: art (if any) first, then the cut outline on top of it
    for i, side in enumerate(STRIP_ORDER):
        px = x0 + i * F
        if art and art.get(side) is not None:
            pdf.image(art[side], px, y0, F, H)
        else:
            pdf.text(px + F / 2, y0 + H / 2, "立ち絵", 9, grey=0.6, centre=True)
            pdf.text(px + F / 2, y0 + H / 2 + 5, SIDE_JA[side], 6.5, grey=0.6, centre=True)
        pdf.rects([Rect(px, y0, F, H, fill=None, stroke=0.12, grey=0.35, dash=False)])
        if art:  # side name under each panel (below the bottom square for the front panel)
            pdf.text(px + F / 2, y0 + H + (3.5 if i else F + 8.0), SIDE_JA[side].split("（")[0], 6, grey=0.45, centre=True)
    # side glue tab (trapezoid) on the right of the 'left' panel
    xt = x0 + 4 * F
    pdf.poly([(xt, y0), (xt + T, y0 + T * 0.6), (xt + T, y0 + H - T * 0.6), (xt, y0 + H)], 0.15)
    pdf.text(xt + T / 2 + 1.2, y0 + H / 2, "のりしろ", 6, grey=0.5, centre=True, angle=90)
    # top square above the front panel, bottom square below the front panel
    pdf.rects([Rect(x0, y_top, F, F, fill=None, stroke=0.15, grey=0.0)])
    pdf.rects([Rect(x0, y0 + H, F, F, fill=None, stroke=0.15, grey=0.0)])
    if mid is not None:
        m = (F - MARKER_MM) / 2
        pdf.rects(marker_cells(cv2.aruco.DICT_4X4_50, mid, x0 + m, y_top + m, MARKER_MM))
        pdf.text(x0 - 2, y_top + F / 2, f"ID {mid}", 7, centre=False, angle=90)
    else:
        pdf.text(x0 + F / 2, y_top + F / 2, "マーカーを貼る", 6.5, grey=0.5, centre=True)
    pdf.text(x0 + F / 2, y_top - 2, "↑背面側", 6.5, centre=True)
    pdf.text(x0 + F / 2, y0 + H + F / 2, "底（重り・フェルト）", 6, grey=0.5, centre=True)
    # glue tabs on the top/bottom squares (3 free sides each)
    def tabs(ys, outward):
        sgn = -1 if outward == "up" else 1
        yb = ys if outward == "up" else ys + F
        pdf.poly([(x0, yb), (x0 + 3, yb + sgn * T * 0.8), (x0 + F - 3, yb + sgn * T * 0.8), (x0 + F, yb)], 0.15, close=False)
        for side in (0, 1):
            xs = x0 if side == 0 else x0 + F
            d = -1 if side == 0 else 1
            pdf.poly([(xs, ys), (xs + d * T * 0.8, ys + 3), (xs + d * T * 0.8, ys + F - 3), (xs, ys + F)], 0.15, close=False)
    tabs(y_top, "up")
    tabs(y0 + H, "down")
    # fold lines (dashed): between panels, panel/tab, panel/top, panel/bottom
    for i in range(1, 5):
        pdf.line(x0 + i * F, y0, x0 + i * F, y0 + H, 0.15, 0.3, dash=True)
    pdf.line(x0, y0, x0 + F, y0, 0.15, 0.3, dash=True)
    pdf.line(x0, y0 + H, x0 + F, y0 + H, 0.15, 0.3, dash=True)
    title = "駒の展開図（3×3×10 cm 角柱）" + (f" ID {mid}" if mid is not None else "（テンプレート）")
    if name:
        title += f"  {name}"
    pdf.text(15, 14, title, 11)
    pdf.text(15, 20, "実寸で印刷（倍率100%）。厚紙・つや消し。実線で切り、破線で山折り。底に重りとフェルトを付ける。", 7)
    pdf.text(15, 25, "上面のマーカーの上辺は背面側（展開図では上）を向く。", 7)
    pdf.scale_bar()
    pdf.page()


def piece_net_pdf(path: Path, with_markers: bool = False) -> Path:
    pdf = Pdf(path, "class_tensei piece net 30x30x100 mm")
    for mid in (range(50) if with_markers else [None]):
        piece_net_pages(pdf, mid)
    pdf.save()
    return path


def load_piece_art(art_dir: Path, student_art_root: Path | None = None) -> list[dict]:
    """Reads a `tensei-piece-art/1` bake (manifest.json + art/<id>/<side>.png). A student's own drawings in
    `<student_art_root>/<id>/art/<side>.png` (30-content-format §2) take precedence per side."""
    import json
    man = json.loads((art_dir / "manifest.json").read_text())
    if man.get("format") != "tensei-piece-art/1":
        raise ValueError(f"unsupported piece-art format {man.get('format')!r}")
    out = []
    for s in man["students"]:
        art = {}
        for side in STRIP_ORDER:
            p = None
            if student_art_root is not None:
                own = student_art_root / s["id"] / "art" / f"{side}.png"
                p = own if own.is_file() else None
            if p is None and s.get("art", {}).get(side):
                p = art_dir / s["art"][side]
            if p is not None and not p.is_file():
                raise FileNotFoundError(p)
            art[side] = p
        out.append({"id": s["id"], "name": s.get("display_name", s["id"]), "marker_id": int(s["marker_id"]), "art": art})
    ids = [s["marker_id"] for s in out]
    if len(set(ids)) != len(ids) or not all(0 <= i < 50 for i in ids):
        raise ValueError(f"marker ids must be unique and in 0-49: {ids}")
    return out


def class_nets(art_dir: Path, out_dir: Path, student_art_root: Path | None = None) -> list[Path]:
    """Personalised real-size nets (one A4 page per student: their four side images and their marker id on the
    top face) as one class PDF and one PDF per student, plus the marker sheets for ids 0-49."""
    students = sorted(load_piece_art(art_dir, student_art_root), key=lambda s: s["marker_id"])
    out_dir.mkdir(parents=True, exist_ok=True)
    (out_dir / "nets").mkdir(exist_ok=True)
    paths = []
    pdf = Pdf(out_dir / "piece_nets_class.pdf", "class_tensei personalised piece nets")
    for s in students:
        piece_net_pages(pdf, s["marker_id"], s["art"], s["name"])
    pdf.save()
    paths.append(out_dir / "piece_nets_class.pdf")
    for s in students:
        p = out_dir / "nets" / f"net_id{s['marker_id']:02d}_{s['id']}.pdf"
        one = Pdf(p, f"class_tensei piece net {s['id']}")
        piece_net_pages(one, s["marker_id"], s["art"], s["name"])
        one.save()
        paths.append(p)
    paths.append(marker_sheets_pdf(out_dir / "marker_sheets_ids_0-49.pdf"))
    import json
    (out_dir / "nets_index.json").write_text(json.dumps(
        [{"id": s["id"], "name": s["name"], "marker_id": s["marker_id"],
          "art": {k: str(v) if v else None for k, v in s["art"].items()}} for s in students], ensure_ascii=False, indent=1))
    return paths


def verify_class_nets(pdf_path: Path, index: list[dict]) -> list[dict]:
    """Checks a personalised nets PDF page by page: A4, four side images of exactly 30 x 100 mm on the panels in
    strip order, and the top-face marker decoding to the student's id (upright = toward the sheet top)."""
    import re
    from pypdf import PdfReader
    re_img = re.compile(rb"q\s+([-\d.]+) 0 0 ([-\d.]+) ([-\d.]+) ([-\d.]+) cm\s+/(\S+) Do\s+Q")
    re_rect = re.compile(rb"([-\d.]+) ([-\d.]+) ([-\d.]+) ([-\d.]+) re")
    lay = net_layout()
    det = cv2.aruco.ArucoDetector(cv2.aruco.getPredefinedDictionary(cv2.aruco.DICT_4X4_50))
    out = []
    pages = PdfReader(str(pdf_path)).pages
    for pg, st in zip(pages, sorted(index, key=lambda x: x["marker_id"])):
        errs = []
        w, h = float(pg.mediabox.width) / MM, float(pg.mediabox.height) / MM
        if abs(w - A4_W) > 0.05 or abs(h - A4_H) > 0.05:
            errs.append(f"page {w:.1f}x{h:.1f} mm")
        data = pg.get_contents().get_data()
        draws = re_img.findall(data)
        if len(draws) != 4:
            errs.append(f"{len(draws)} images")
        for (dw, dh, dx, dy, _), side in zip(draws, STRIP_ORDER):
            px, py, pw, ph = lay["panels"][side]
            got = (float(dx) / MM, A4_H - float(dy) / MM - float(dh) / MM, float(dw) / MM, float(dh) / MM)
            if max(abs(a - b) for a, b in zip(got, (px, py, pw, ph))) > 0.01:
                errs.append(f"{side} panel at {[round(v, 2) for v in got]}")
        tx, ty, _, _ = lay["top"]
        rects = []
        for m in re_rect.finditer(data):
            x, y, rw, rh = (float(v) / MM for v in m.groups())
            top = A4_H - y - rh
            if x >= tx - 1e-6 and x + rw <= tx + 30 + 1e-6 and top >= ty - 1e-6 and top + rh <= ty + 30 + 1e-6 and rw < 29:
                rects.append(Rect(x - tx, top - ty, rw, rh))
        img = cv2.copyMakeBorder(rasterize(rects, 30, 30, 10), 20, 20, 20, 20, cv2.BORDER_CONSTANT, value=255)
        c, ids, _ = det.detectMarkers(img)
        mid = int(ids.ravel()[0]) if ids is not None and len(ids) == 1 else None
        if mid != st["marker_id"]:
            errs.append(f"marker decodes to {mid}, expected {st['marker_id']}")
        elif not c[0][0][0][1] < c[0][0][3][1]:
            errs.append("marker not upright")
        out.append({"id": st["id"], "marker_id": st["marker_id"], "ok": not errs, "errors": errs})
    if len(pages) != len(index):
        out.append({"id": "-", "marker_id": -1, "ok": False, "errors": [f"{len(pages)} pages for {len(index)} students"]})
    return out


def calib_target_pdf(path: Path) -> Path:
    pdf = Pdf(path, "class_tensei calibration target ChArUco A4")
    w = calib.A4_SQUARES[0] * calib.A4_SQUARE_MM
    h = calib.A4_SQUARES[1] * calib.A4_SQUARE_MM
    x0, y0 = (A4_W - w) / 2, 8.0
    pdf.rects(charuco_rects(x0, y0))
    pdf.text(x0, y0 + h + 5, f"レンズ校正用 ChArUco {calib.A4_SQUARES[0]}×{calib.A4_SQUARES[1]}・マス {calib.A4_SQUARE_MM:g} mm・"
                             f"マーカー {calib.A4_MARKER_MM:g} mm（DICT_5X5_1000）。実寸で印刷し、平らな板に貼る。", 6.5)
    pdf.scale_bar(20.0, 292.0)
    pdf.page()
    pdf.save()
    return path


def write_all(out_dir: Path) -> list[Path]:
    out_dir.mkdir(parents=True, exist_ok=True)
    return [marker_sheets_pdf(out_dir / "marker_sheets_ids_0-49.pdf"),
            piece_net_pdf(out_dir / "piece_net_template.pdf"),
            piece_net_pdf(out_dir / "piece_nets_ids_0-49.pdf", with_markers=True),
            calib_target_pdf(out_dir / "calibration_target_charuco_a4.pdf")]
