"""Minimal PDF content-stream interpreter for the print checks (REQ-0018): what is painted where, in page mm.

Tracks the graphics state (q/Q/cm, line width, dash, grey/RGB colour) and records filled paths, stroked segments,
image placements (the image's unit square mapped to the page) and text show operations. Coordinates are returned in
millimetres from the top-left corner of the page, y down — the same frame as the layout sidecar.
"""
from __future__ import annotations

import re
from dataclasses import dataclass, field

import numpy as np

MM = 72.0 / 25.4
_TOKEN = re.compile(rb"\s*(?:(%[^\r\n]*)|(\[|\]|<<|>>|\{|\})|(/[^\s/\[\]<>(){}%]*)|(\()|(<[0-9A-Fa-f\s]*>)|"
                    rb"([+-]?(?:\d+\.?\d*|\.\d+))|([A-Za-z'\"*]+))")


@dataclass
class Painted:
    fills: list = field(default_factory=list)    # {"poly": Nx2 mm, "grey": float|None, "rgb": tuple|None}
    strokes: list = field(default_factory=list)  # {"a": (x,y), "b": (x,y), "width": mm, "dash": list, "grey": float}
    images: list = field(default_factory=list)   # {"name": str, "corners": 4x2 mm for unit-square (0,0),(1,0),(1,1),(0,1)}
    texts: list = field(default_factory=list)    # {"origin": (x,y) mm, "size": mm}


def _read_string(data: bytes, i: int) -> int:
    depth = 1
    while depth and i < len(data):
        ch = data[i:i + 1]
        if ch == b"\\":
            i += 2
            continue
        if ch == b"(":
            depth += 1
        elif ch == b")":
            depth -= 1
        i += 1
    return i


def tokens(data: bytes):
    i = 0
    n = len(data)
    while i < n:
        m = _TOKEN.match(data, i)
        if not m or m.end() == i:
            i += 1
            continue
        if m.group(1):
            i = m.end()
            continue
        if m.group(4):
            j = _read_string(data, m.end())
            yield ("str", data[m.end():j - 1])
            i = j
            continue
        i = m.end()
        if m.group(2):
            yield ("delim", m.group(2))
        elif m.group(3):
            yield ("name", m.group(3))
        elif m.group(5):
            yield ("hex", m.group(5))
        elif m.group(6):
            yield ("num", float(m.group(6)))
        else:
            yield ("op", m.group(7).decode())


def interpret(content: bytes, page_h_pt: float) -> Painted:
    out = Painted()
    ctm = np.eye(3)
    stack = []
    st = {"w": 1.0, "dash": [], "grey": 0.0, "rgb": None, "sgrey": 0.0}
    path, sub, cur = [], [], None
    operands = []
    text_m = np.eye(3)
    font_size = 1.0
    in_array = 0

    def to_mm(pt):
        x, y = (ctm @ np.array([pt[0], pt[1], 1.0]))[:2]
        return (x / MM, (page_h_pt - y) / MM)

    def scale():
        return float(np.sqrt(abs(np.linalg.det(ctm[:2, :2]))))

    for kind, val in tokens(content):
        if kind == "delim":
            if val == b"[":
                in_array += 1
                operands.append("[")
            elif val == b"]":
                in_array -= 1
                arr = []
                while operands and operands[-1] != "[":
                    arr.insert(0, operands.pop())
                if operands:
                    operands.pop()
                operands.append(arr)
            continue
        if kind != "op":
            operands.append(val)
            continue
        op = val
        a = operands
        operands = []
        if op == "q":
            stack.append((ctm.copy(), dict(st)))
        elif op == "Q":
            if stack:
                ctm, st = stack.pop()
        elif op == "cm" and len(a) >= 6:
            m = np.array([[a[0], a[2], a[4]], [a[1], a[3], a[5]], [0, 0, 1.0]])
            ctm = ctm @ m
        elif op == "w" and a:
            st["w"] = a[0]
        elif op == "d" and a:
            st["dash"] = list(a[0]) if isinstance(a[0], list) else []
        elif op == "g" and a:
            st["grey"], st["rgb"] = a[0], None
        elif op == "G" and a:
            st["sgrey"] = a[0]
        elif op == "rg" and len(a) >= 3:
            st["rgb"], st["grey"] = tuple(a[:3]), None
        elif op == "m" and len(a) >= 2:
            if len(sub) > 1:
                path.append(sub)
            sub = [to_mm(a[:2])]
            cur = a[:2]
        elif op == "l" and len(a) >= 2:
            sub.append(to_mm(a[:2]))
            cur = a[:2]
        elif op in ("c", "v", "y") and len(a) >= 4:
            sub.append(to_mm(a[-2:]))
            cur = a[-2:]
        elif op == "h":
            if sub:
                sub.append(sub[0])
        elif op == "re" and len(a) >= 4:
            if len(sub) > 1:
                path.append(sub)
            x, y, w, h = a[:4]
            sub = [to_mm((x, y)), to_mm((x + w, y)), to_mm((x + w, y + h)), to_mm((x, y + h)), to_mm((x, y))]
            path.append(sub)
            sub = []
        elif op in ("f", "F", "f*", "B", "B*", "b", "b*", "S", "s", "n"):
            if len(sub) > 1:
                path.append(sub)
            if op in ("f", "F", "f*", "B", "B*", "b", "b*"):
                for p in path:
                    out.fills.append({"poly": np.asarray(p), "grey": st["grey"], "rgb": st["rgb"]})
            if op in ("S", "s", "B", "B*", "b", "b*"):
                wmm = st["w"] * scale() / MM
                dash = [d * scale() / MM for d in st["dash"]]
                for p in path:
                    pts = list(p) + ([p[0]] if op in ("s", "b", "b*") else [])
                    for u, v in zip(pts, pts[1:]):
                        out.strokes.append({"a": u, "b": v, "width": wmm, "dash": dash, "grey": st["sgrey"]})
            path, sub = [], []
        elif op == "Do" and a:
            corners = [to_mm(p) for p in ((0, 0), (1, 0), (1, 1), (0, 1))]
            out.images.append({"name": a[0].decode(errors="replace"), "corners": np.asarray(corners)})
        elif op == "BT":
            text_m = np.eye(3)
        elif op == "Tf" and len(a) >= 2:
            font_size = a[1]
        elif op == "Tm" and len(a) >= 6:
            text_m = np.array([[a[0], a[2], a[4]], [a[1], a[3], a[5]], [0, 0, 1.0]])
        elif op in ("Td", "TD") and len(a) >= 2:
            text_m = text_m @ np.array([[1, 0, a[0]], [0, 1, a[1]], [0, 0, 1.0]])
        elif op in ("Tj", "TJ", "'", '"'):
            o = ctm @ text_m @ np.array([0, 0, 1.0])
            sz = font_size * float(np.sqrt(abs(np.linalg.det((ctm @ text_m)[:2, :2])))) / MM
            out.texts.append({"origin": (o[0] / MM, (page_h_pt - o[1]) / MM), "size": sz})
    return out


def scan_pdf(path) -> list[tuple[Painted, tuple]]:
    """[(painted, (page_w_mm, page_h_mm))] for every page."""
    from pypdf import PdfReader
    res = []
    for pg in PdfReader(str(path)).pages:
        w, h = float(pg.mediabox.width), float(pg.mediabox.height)
        res.append((interpret(pg.get_contents().get_data(), h), (w / MM, h / MM)))
    return res
