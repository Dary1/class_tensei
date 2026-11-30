"""Japanese assembly guide for the prism nets (REQ-0018 D6): vector diagrams + numbered steps.

Drawn into a block (x, y, w, h) in mm (y down): `compact=True` for the free part of a partly filled sheet
(>= 190 x 120 mm), `compact=False` for a page of its own.
"""
from __future__ import annotations

import numpy as np

from .net import NET, SIDE_JA, STRIP

STEPS = [
    ("印刷", "A4・「拡大縮小なし（100%）」で印刷する（「用紙に合わせる」は切る）。黒い目盛りが 50 mm、壁の縦が 100 mm・幅が 30 mm になっているか定規で確かめる。"),
    ("折り目", "切る前に、破線に定規を当て、インクの出ないボールペンで強めになぞる（厚紙でもまっすぐ折れる）。"),
    ("切る", "実線にそって切る。2つの展開図が1本の線を分け合っているところは、1回切れば両方が切れる。V字の切れ込みは角まで切る。"),
    ("折る", "破線はすべて山折り（印刷面が外側）。壁の境目・のりしろ・上面・3つの耳を、それぞれ直角に折っておく。"),
    ("筒にする", "細長いのりしろ（名前の書いてある耳）にのりを付け、反対の端の壁（左）の内側に、端をそろえて貼る。角が直角になるよう内側から押さえる。"),
    ("ふたをする", "上面を背面側へ倒し、3つの耳にのりを付けて壁の内側へ差し込む。底は開いているので、下から指を入れて耳を壁に押しつける。"),
    ("確かめる", "上面が平らで、マーカーに折れ・汚れ・のりのはみ出しがないこと。マーカーの上側（「のり M番号」の耳の側）が駒の背面、上面がつながっていた壁（キャラの正面）が駒の正面。"),
    ("置く", "底は何も貼らずにそのまま置く。倒れやすいときは、内側の下の角に重り（硬貨など）を両面テープで貼ってもよい。"),
]
MATERIALS = ("用紙：A4 のつや消し（マット）紙 180〜220 g/m²（プリンタで給紙できる厚さ）。道具：はさみかカッターと定規、"
             "スティックのりか 5 mm 幅の両面テープ、インクの出ないボールペン（折り目つけ）。")


def _circled(n: int) -> str:
    return chr(0x2460 + n - 1)


def draw_mini_net(cv, x, y, s):
    """The net at scale s with labels (steps 4-6)."""
    M = np.array([[s, 0, x], [0, s, y], [0, 0, 1.0]])
    cv.push(M)
    for f in NET.faces.values():
        if f.glue:
            cv.fill(list(f.poly), 0.84)
    for side in STRIP:
        px, py, pw, ph = NET.slots[side]
        cv.text(px + pw / 2, py + ph / 2, SIDE_JA[side], 7.0 / s, 0.3, "centre")
    mx, my, ms, _ = NET.marker
    cv.rect_fill(mx, my, ms, ms, 0.0)
    cv.rect_fill(mx + ms / 6, my + ms / 6, ms * 2 / 6, ms / 6, 1.0)
    cv.rect_fill(mx + ms * 3 / 6, my + ms * 3 / 6, ms / 6, ms * 2 / 6, 1.0)
    tx0, ty0, tw0, _ = NET.top
    cv.text(tx0 + tw0 / 2, -1.5, "↑マーカーの上＝背面側", 5.5 / s, 0.0, "centre")
    for a, b, _ in NET.folds:
        cv.stroke([a, b], 0.22 / s, 0.35, [2.4 / s, 1.2 / s])
    cv.stroke(list(NET.outline), 0.25 / s, 0.0, close=True)
    cx, cy, _ = NET.label_tab
    cv.text(cx - 2, NET.height + 5.5 / s, _circled(5) + " のりしろ→左の壁の内側", 5.8 / s, 0.0, "right")
    tx, ty, tw, th = NET.top
    cv.text(tx - 12, ty + 4, _circled(6) + " 耳→壁の内側", 5.8 / s, 0.0, "right")
    cv.pop()


def draw_prism(cv, x, y, s=1.0):
    """Oblique sketch of the finished piece: front face, its left side, the top with the marker, open bottom."""
    w, h = 20 * s, 52 * s
    d = np.array([10 * s, -7 * s])
    A = np.array([x, y + 9 * s])                 # top-left of the front face
    fr = [A, A + [w, 0], A + [w, h], A + [0, h]]
    side = [A + [w, 0], A + [w, 0] + d, A + [w, h] + d, A + [w, h]]
    top = [A, A + d, A + [w, 0] + d, A + [w, 0]]
    cv.fill([tuple(p) for p in side], 0.90)
    cv.fill([tuple(p) for p in fr], 0.97)
    cv.fill([tuple(p) for p in top], 1.0)
    for poly in (fr, side, top):
        cv.stroke([tuple(p) for p in poly], 0.25, 0.0, close=True)
    # marker on the top (parallelogram inset)
    q = [A + d * 0.2 + [w * 0.2, 0], A + d * 0.8 + [w * 0.2, 0], A + d * 0.8 + [w * 0.8, 0], A + d * 0.2 + [w * 0.8, 0]]
    cv.fill([tuple(p) for p in q], 0.0)
    # bottom edge dashed (open)
    cv.stroke([tuple(A + [0, h] + d), tuple(A + [0, h] + d * 0.0 + d)], 0.2, 0.5, [1, 1])
    cv.stroke([tuple(A + [0, h]), tuple(A + [0, h] + d)], 0.2, 0.5, [1, 1])
    cv.stroke([tuple(A + [0, h] + d), tuple(A + [w, h] + d)], 0.2, 0.5, [1, 1])
    cv.text(*(A + [w / 2, h / 2]), "正面", 7.0, 0.1, "centre")
    cv.text(*(A + [w, h / 2] + d / 2 + [0.5, 0]), "左", 6.5, 0.1, "centre")
    tip = A + d + [w / 2, 0]
    cv.text(*(tip + [0, -1.5]), "背面（マーカーの上側）", 5.8, 0.0, "centre")
    cv.text(*(A + [w / 2, h + 5.5 * s]), "底は開けたまま", 5.8, 0.25, "centre")


def draw_guide(cv, rect, compact: bool = True):
    x, y, w, h = rect
    pt = 6.6 if compact else 8.6
    cv.stroke([(x, y), (x + w, y), (x + w, y + h), (x, y + h)], 0.2, 0.6, close=True)
    x += 3
    w -= 6
    yy = y + 6.0
    cv.text(x, yy, "キャラ角柱の作り方", 10.5 if compact else 15.0, 0.0, bold=True)
    yy += 2.5
    left_w = 78.0 if compact else 100.0
    s = (0.5 if h >= 150 else 0.42) if compact else 0.72
    draw_mini_net(cv, x + 4, yy + 4, s)
    ny = yy + 4 + 138 * s + 9
    if compact and ny + 62 > y + h:
        draw_prism(cv, x + 128 * s + 10, yy + 40, 0.6)
    else:
        draw_prism(cv, x + 22, ny + 6, 0.8 if compact else 1.4)
    tx = x + left_w + 4
    tw = w - left_w - 4
    ty = yy
    ty = cv.paragraph(tx, ty, MATERIALS, pt - 0.6, tw, grey=0.2)
    for i, (head, body) in enumerate(STEPS, 1):
        ty = cv.paragraph(tx, ty + 1.2, f"{_circled(i)} {head}：{body}", pt, tw)
    if not compact:
        notes = ("・駒の正面（キャラの顔が見える壁）は、マーカーの下側の向きです。カメラはマーカーで駒の向きを読みます。\n"
                 "・上面がふくらんだり、マーカーの白い縁（5 mm）が汚れたりすると読み取りにくくなります。\n"
                 "・フェルトや重りを付けない紙の駒は、上面の高さが「100 mm＋画面の保護材の厚さ」です"
                 "（ビジョンの設定 piece_top_mm。先生用ガイド参照）。")
        cv.paragraph(tx, ty + 3, notes, pt - 0.8, tw, grey=0.25)
