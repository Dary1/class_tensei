"""PDF writer for packed prism nets (REQ-0018).

All drawing happens in millimetres with y down (the sheet as it is read): the page transform maps mm to PDF points,
every net gets its placement transform (rotation 0/90/180/270 + translation, never mirrored), so the same drawing code
serves every placement. Vector: cut lines, folds, glue areas, marker cells, rulers, guide diagrams. Raster: the four
wall images (JPEG, flattened on the background colour; no transparency). Fonts: IPA Gothic (TrueType, embedded as a
subset) when installed, otherwise the non-embedded HeiseiKakuGo-W5 CID font.

Every PDF gets a sidecar `<name>.layout.json` with the exact placement of every piece (used by the checks).
"""
from __future__ import annotations

import json
import tempfile
from dataclasses import dataclass
from pathlib import Path

import cv2
import numpy as np

from ..printables import marker_cells
from . import guide as G
from .net import NET, Net, SIDE_JA, STRIP, apply
from .pack import (INFO_MIN, SheetPlan, free_grid, get_plan, largest_free_rect, plan_job, shared_cut_segments,
                   sheet_blocks)

MM = 72.0 / 25.4
PT = 1 / MM  # 1 pt in mm
FONT_CANDIDATES = ["/usr/share/fonts/opentype/ipafont-gothic/ipag.ttf", "/usr/share/fonts/truetype/fonts-japanese-gothic.ttf",
                   "C:/Windows/Fonts/ipag.ttf"]
CUT_W, FOLD_W = 0.25, 0.22
CUT_GREY, FOLD_GREY = 0.0, 0.35
MOUNTAIN_DASH = [2.4, 1.2]
VALLEY_DASH = [2.4, 0.8, 0.5, 0.8]
GLUE_GREY = 0.84
RENDER_NOTE = "拡大縮小なし（100%）で印刷"


@dataclass
class Piece:
    id: str
    display_name: str
    marker_id: int
    art: dict           # side -> RGB uint8 array (30 x 100 mm at the job dpi)
    private: bool = False  # art made from a VRM avatar (REQ-0019): the PDF gets the provenance tag


def register_font() -> str:
    from reportlab.pdfbase import pdfmetrics
    from reportlab.pdfbase.cidfonts import UnicodeCIDFont
    from reportlab.pdfbase.ttfonts import TTFont
    for p in FONT_CANDIDATES:
        if Path(p).is_file():
            try:
                pdfmetrics.registerFont(TTFont("TenseiGothic", p))
                return "TenseiGothic"
            except Exception:  # noqa: BLE001 - try the next candidate
                continue
    pdfmetrics.registerFont(UnicodeCIDFont("HeiseiKakuGo-W5"))
    return "HeiseiKakuGo-W5"


class Canvas:
    """reportlab canvas with a mm / y-down user space and small helpers."""

    def __init__(self, path: Path, paper: tuple, title: str):
        from reportlab.pdfgen import canvas
        self.font = register_font()
        self.paper = paper
        self.c = canvas.Canvas(str(path), pagesize=(paper[0] * MM, paper[1] * MM), pageCompression=0)
        self.c.setTitle(title)
        self.c.setAuthor("class_tensei")
        self.c.setCreator("tensei_vision.prism (REQ-0018)")
        self._begin()

    def _begin(self):
        self.c.saveState()
        self.c.transform(MM, 0, 0, -MM, 0, self.paper[1] * MM)

    def new_page(self, paper: tuple | None = None):
        self.c.restoreState()
        self.c.showPage()
        if paper is not None and paper != self.paper:
            self.paper = paper
            self.c.setPageSize((paper[0] * MM, paper[1] * MM))
        self._begin()

    def save(self):
        self.c.restoreState()
        self.c.save()

    # -- drawing primitives (current user space)
    def stroke(self, pts, width=0.2, grey=0.0, dash=None, close=False, rgb=None):
        c = self.c
        p = c.beginPath()
        p.moveTo(*pts[0])
        for q in pts[1:]:
            p.lineTo(*q)
        if close:
            p.close()
        c.setLineWidth(width)
        c.setLineJoin(1)
        c.setLineCap(0)
        if rgb:
            c.setStrokeColorRGB(*rgb)
        else:
            c.setStrokeGray(grey)
        c.setDash(dash or [])
        c.drawPath(p, stroke=1, fill=0)
        c.setDash([])

    def fill(self, pts, grey=0.0, rgb=None):
        c = self.c
        p = c.beginPath()
        p.moveTo(*pts[0])
        for q in pts[1:]:
            p.lineTo(*q)
        p.close()
        if rgb:
            c.setFillColorRGB(*rgb)
        else:
            c.setFillGray(grey)
        c.drawPath(p, stroke=0, fill=1)

    def rect_fill(self, x, y, w, h, grey=0.0):
        self.c.setFillGray(grey)
        self.c.rect(x, y, w, h, stroke=0, fill=1)

    def text(self, x, y, s, pt=7.0, grey=0.0, anchor="left", angle=0.0, bold=False):
        """Text with its baseline at (x, y); angle = clockwise degrees on the sheet."""
        c = self.c
        c.saveState()
        c.translate(x, y)
        if angle:
            c.rotate(angle)
        c.scale(1, -1)
        c.setFillGray(grey)
        size = pt * PT
        c.setFont(self.font, size)
        w = c.stringWidth(s, self.font, size)
        dx = {"left": 0, "centre": -w / 2, "right": -w}[anchor]
        c.drawString(dx, 0, s)
        if bold:
            c.drawString(dx + 0.06, 0, s)
        c.restoreState()

    def width(self, s, pt):
        return self.c.stringWidth(s, self.font, pt * PT)

    def wrap(self, s: str, pt: float, width: float) -> list[str]:
        lines, cur = [], ""
        for ch in s:
            if ch == "\n":
                lines.append(cur)
                cur = ""
                continue
            if self.width(cur + ch, pt) > width and cur and ch not in "、。，．）」』】・ー":  # no punctuation at a line start
                lines.append(cur)
                cur = ch.lstrip()
            else:
                cur += ch
        if cur:
            lines.append(cur)
        return lines

    def paragraph(self, x, y, s, pt, width, lead=1.35, grey=0.0) -> float:
        """Wrapped text starting with its first baseline at y + pt; returns the y below the paragraph."""
        for line in self.wrap(s, pt, width):
            y += pt * PT * lead
            self.text(x, y, line, pt, grey)
        return y + pt * PT * 0.3

    def image(self, path: str, x, y, w, h):
        c = self.c
        c.saveState()
        c.translate(x, y + h)
        c.scale(1, -1)
        c.drawImage(path, 0, 0, w, h)
        c.restoreState()

    def push(self, M: np.ndarray):
        self.c.saveState()
        self.c.transform(M[0, 0], M[1, 0], M[0, 1], M[1, 1], M[0, 2], M[1, 2])

    def pop(self):
        self.c.restoreState()


# ------------------------------------------------------------------ one net
def label_for(p: Piece) -> str:
    return f"{p.display_name}（{p.id}）マーカー{p.marker_id}"


def draw_net(cv: Canvas, p: Piece, M: np.ndarray, art_files: dict, net: Net = NET):
    cv.push(M)
    # glue areas (printed side gets the glue)
    for f in net.faces.values():
        if f.glue:
            cv.fill(list(f.poly), GLUE_GREY)
    # wall art
    for side in STRIP:
        x, y, w, h = net.slots[side]
        cv.image(art_files[side], x, y, w, h)
    # top face: paper white + vector marker (row 0 toward the far edge = the piece back)
    mx, my, ms, _ = net.marker
    for r in marker_cells(cv2.aruco.DICT_4X4_50, p.marker_id, mx, my, ms):
        cv.rect_fill(r.x, r.y, r.w, r.h, 0.0)
    # fold lines (all mountain)
    for a, b, kind in net.folds:
        cv.stroke([a, b], FOLD_W, FOLD_GREY, MOUNTAIN_DASH if kind == "mountain" else VALLEY_DASH)
    # cut line
    cv.stroke(list(net.outline), CUT_W, CUT_GREY, close=True)
    # labels on the glue parts (outside the marker and its quiet zone)
    cx, cy, ang = net.label_tab
    cv.text(cx + 0.9, cy, "のり  " + label_for(p), 6.0, 0.15, "centre", ang)
    fx, fy = net.label_flap
    cv.text(fx, fy + 1.1, f"のり  M{p.marker_id}", 5.5, 0.15, "centre")
    for name in ("flap_left", "flap_right"):
        q = np.asarray(net.faces[name].poly)
        x0 = (q[:, 0].min() + q[:, 0].max()) / 2
        y0 = (q[:, 1].min() + q[:, 1].max()) / 2
        # baseline offset so the rotated text is centred across the 8 mm flap
        cv.text(x0 + (0.9 if name == "flap_right" else -0.9), y0, "のり", 5.5, 0.15, "centre",
                -90 if name == "flap_right" else 90)
    cv.pop()


# ------------------------------------------------------------------ info block, rulers
def draw_info(cv: Canvas, rect: tuple, page: int, pages: int, pieces: list[Piece], subtitle: str):
    x, y, w, h = rect
    yy = y + 3.0
    cv.text(x, yy, f"キャラ角柱 展開図  {page}/{pages}", 8.5, 0.0, bold=True)
    yy += 4.0
    cv.text(x, yy, RENDER_NOTE + "・A4", 7.0, 0.0, bold=True)
    yy += 3.6
    ids = "、".join(f"M{p.marker_id} {p.display_name}" for p in pieces) if pieces else subtitle
    for line in cv.wrap("この紙：" + ids, 6.0, w):
        cv.text(x, yy, line, 6.0, 0.25)
        yy += 2.8
    yy += 0.8
    # legend
    L = 11.0
    cv.stroke([(x, yy - 1), (x + L, yy - 1)], CUT_W, CUT_GREY)
    cv.text(x + L + 2, yy, "切る（実線）", 6.0)
    yy += 3.6
    cv.stroke([(x, yy - 1), (x + L, yy - 1)], FOLD_W, FOLD_GREY, MOUNTAIN_DASH)
    cv.text(x + L + 2, yy, "山折り（印刷面が外側）", 6.0)
    yy += 3.6
    cv.fill([(x, yy - 2.6), (x + L, yy - 2.6), (x + L, yy + 0.2), (x, yy + 0.2)], GLUE_GREY)
    cv.text(x + L + 2, yy, "のりしろ（のりを付ける）", 6.0)
    yy += 4.2
    # 50 mm scale bar
    draw_hbar(cv, x, yy, 50.0)


def draw_hbar(cv: Canvas, x, y, length):
    cv.rect_fill(x, y, length, 1.2, 0.0)
    for k in range(0, int(length) + 1, 10):
        cv.stroke([(x + k, y + 1.2), (x + k, y + 2.6)], 0.15)
    cv.text(x, y + 5.0, f"{length:g} mm（定規で確認）", 5.5, 0.2)


def draw_vbar(cv: Canvas, x, y, length=100.0):
    cv.rect_fill(x, y, 1.2, length, 0.0)
    for k in range(0, int(length) + 1, 10):
        cv.stroke([(x + 1.2, y + k), (x + 2.6, y + k)], 0.15)
    cv.text(x + 5.2, y + length / 2, f"{length:g} mm（縦の確認）", 5.5, 0.2, "centre", 90)


# ------------------------------------------------------------------ the job
def compose(pieces: list[Piece], out: Path, margin: float = 5.0, gap: float = 3.0, paper: str = "auto",
            guide: bool = True, share_cuts: bool = True, title: str = "class_tensei キャラ角柱", jpeg_quality: int = 92,
            progress=None) -> dict:
    """Writes the PDF and `<out>.layout.json`; returns the layout dict."""
    out = Path(out)
    out.parent.mkdir(parents=True, exist_ok=True)
    pieces = sorted(pieces, key=lambda p: (p.marker_id, p.id))
    job = plan_job(len(pieces), margin, gap, paper, guide, share_cuts)
    plan: SheetPlan = get_plan(margin, gap, job["orientation"], share_cuts)
    cap = plan.capacity
    pages = job["pages"]
    layout = {"format": "tensei-prism-layout/1", "paper": list(plan.paper), "orientation": plan.orientation,
              "margin": margin, "gap": gap, "share_cuts": share_cuts, "per_sheet": cap, "sheets": job["sheets"],
              "pages": [], "net": {"width": NET.width, "height": NET.height}}
    tmp = Path(tempfile.mkdtemp(prefix="prism-art-"))
    cv = Canvas(out, plan.paper, title)
    if any(p.private for p in pieces):
        from .provenance import PDF_KEYWORD
        cv.c.setKeywords(PDF_KEYWORD)
    try:
        chunks = [pieces[i:i + cap] for i in range(0, len(pieces), cap)] or [[]]
        for pn, chunk in enumerate(chunks):
            if pn:
                cv.new_page(plan.paper)
            last = pn == len(chunks) - 1
            info, grect = sheet_blocks(plan, len(chunk), want_guide=guide and last)
            page = {"index": pn, "kind": "sheet", "paper": list(plan.paper), "pieces": [], "info": list(info),
                    "guide": list(grect) if grect else None, "shared_cuts": []}
            for k, p in enumerate(chunk):
                slot = plan.slots[k]
                M = slot.matrix()
                files = {}
                for side in STRIP:
                    f = tmp / f"{p.id}_{side}.jpg"
                    cv2.imwrite(str(f), cv2.cvtColor(p.art[side], cv2.COLOR_RGB2BGR),
                                [cv2.IMWRITE_JPEG_QUALITY, jpeg_quality, cv2.IMWRITE_JPEG_SAMPLING_FACTOR,
                                 cv2.IMWRITE_JPEG_SAMPLING_FACTOR_444])
                    files[side] = str(f)
                draw_net(cv, p, M, files)
                page["pieces"].append({
                    "id": p.id, "display_name": p.display_name, "marker_id": p.marker_id, "label": label_for(p),
                    "slot": {"rot": slot.rot, "x": slot.x, "y": slot.y}, "matrix": M.tolist(),
                    "outline": apply(M, NET.outline).tolist(), "top": apply(M, _rect_pts(NET.top)).tolist(),
                    "marker": apply(M, _rect_pts(NET.marker)).tolist(),
                    "panels": {s: apply(M, _rect_pts(NET.slots[s])).tolist() for s in STRIP},
                    "art_px": [int(p.art["front"].shape[1]), int(p.art["front"].shape[0])]})
                if progress:
                    progress(f"page {pn + 1}: {p.id}")
            n = len(chunk)
            sub = SheetPlan(plan.paper, plan.orientation, margin, gap, share_cuts, plan.slots[:n])
            page["shared_cuts"] = [[list(map(float, a)), list(map(float, b))] for a, b in shared_cut_segments(sub)]
            draw_info(cv, info, pn + 1, pages, chunk, "")
            occ = free_grid(plan, n)
            vb = largest_free_rect(occ, exclude=[info] if grect is None else [info, grect])
            if vb is not None and vb[2] >= 12.0 and vb[3] >= 110.0:
                draw_vbar(cv, vb[0] + 2.0, vb[1] + 4.0, 100.0)
                page["vbar"] = [vb[0] + 2.0, vb[1] + 4.0, 1.2, 100.0]
            if grect is not None:
                G.draw_guide(cv, grect, compact=True)
            layout["pages"].append(page)
        if guide and job["guide"] == "own_page":
            cv.new_page((210.0, 297.0))
            G.draw_guide(cv, (10.0, 10.0, 190.0, 277.0), compact=False)
            draw_hbar(cv, 140.0, 280.0, 50.0)
            layout["pages"].append({"index": len(layout["pages"]), "kind": "guide", "paper": [210.0, 297.0],
                                    "pieces": []})
        cv.save()
    finally:
        for f in tmp.glob("*"):
            f.unlink()
        tmp.rmdir()
    layout["page_count"] = len(layout["pages"])
    layout["plan"] = job
    Path(str(out) + ".layout.json").write_text(json.dumps(layout, ensure_ascii=False, indent=1), encoding="utf-8")
    return layout


def _rect_pts(r):
    x, y, w, h = r
    return [(x, y), (x + w, y), (x + w, y + h), (x, y + h)]


__all__ = ["Piece", "compose", "Canvas", "draw_net", "INFO_MIN", "SIDE_JA"]
