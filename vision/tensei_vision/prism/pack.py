"""Packing prism nets on A4 (REQ-0018 D5).

Sheet coordinates: mm, origin top-left of the paper, y down. A net may be turned by 0/90/180/270 degrees but never
mirrored (the art must stay on the printed side). The usable area is the paper minus the printer margin (default
5 mm). Nets keep at least `gap` mm (default 3) between their parts, except that two strips of walls may share a straight
cut line (`share_cuts`, default on): the strip's long edges are plain cut lines or hinges whose attached parts (top
face, flaps, tab) still keep the full gap, so one cut separates both nets there and nothing comes near a marker.

Method: every net is a set of rigid axis-aligned rectangles (walls strip, top face, side tab, three flaps; for
packing each part's bounding box, i.e. conservative). For a choice of rotations, deciding for every pair of
rectangles of different nets on which side they are separated (left/right/above/below) gives difference constraints
x_j - x_i >= d; they are feasible iff longest paths stay within the sheet. A depth-first search over these choices
(pruned after every choice) finds placements; the most compact solutions are kept and the one leaving the largest
free block for the legend/rulers wins. Results are re-checked with exact polygons (`check_layout`).

Optimality: `proves_no_fit(k, ...)` runs the same search with rectangles lying *inside* the real parts (walls strip,
top face, the tab between its 45° ends) and zero gap — a relaxation, so "infeasible" there proves that k nets can
never fit. For A4 with 5 mm margins it proves 4 impossible (portrait and landscape), and the packer places 3:
**3 nets per sheet is optimal.**
"""
from __future__ import annotations

import itertools
import time
from dataclasses import dataclass, field

import cv2
import numpy as np

from .net import NET, Net, apply, placement_matrix

RES = 0.5  # mm per grid cell of the free-space raster
A4 = (210.0, 297.0)
INFO_MIN = (54.0, 40.0)          # page title, line legend, 50 mm scale bar
GUIDE_MIN = (190.0, 120.0)       # guide block on a partly filled sheet
PARTS = ("strip", "top", "tab", "flap_left", "flap_right", "flap_back")


@dataclass
class Slot:
    rot: int
    x: float
    y: float

    def matrix(self, net: Net = NET) -> np.ndarray:
        return placement_matrix(self.rot, self.x, self.y, net)

    def polygon(self, net: Net = NET) -> np.ndarray:
        return apply(self.matrix(net), net.outline)


@dataclass
class SheetPlan:
    paper: tuple            # (w, h) mm
    orientation: str        # portrait | landscape
    margin: float
    gap: float
    share_cuts: bool = True
    slots: list = field(default_factory=list)   # capacity order (reading order)
    info: tuple | None = None                   # (x, y, w, h) block for the title / legend / 50 mm bar

    @property
    def capacity(self) -> int:
        return len(self.slots)


# ------------------------------------------------------------------ net parts as rectangles
def _part_rects_net(net: Net, inner: bool) -> dict:
    xs, ys, ws, hs = net.slots["left"]
    out = {"strip": (0.0, ys, 4 * ws, hs), "top": net.top}
    for name in ("tab", "flap_left", "flap_right", "flap_back"):
        p = np.asarray(net.faces[name].poly, float)
        x0, y0 = p.min(axis=0)
        x1, y1 = p.max(axis=0)
        if inner:  # the rectangle between the 45° ends
            if name == "tab":
                y0, y1 = y0 + (x1 - x0), y1 - (x1 - x0)
            elif name == "flap_back":
                x0, x1 = x0 + (y1 - y0), x1 - (y1 - y0)
            else:
                y0, y1 = y0 + (x1 - x0), y1 - (x1 - x0)
        out[name] = (x0, y0, x1 - x0, y1 - y0)
    return out


def part_rects(rot: int, inner: bool = False, net: Net = NET) -> dict:
    """Part rectangles relative to the rotated net's bounding-box origin."""
    M = placement_matrix(rot, 0, 0, net)
    res = {}
    for k, (x, y, w, h) in _part_rects_net(net, inner).items():
        p = apply(M, [(x, y), (x + w, y + h)])
        res[k] = (float(p[:, 0].min()), float(p[:, 1].min()), float(abs(p[1, 0] - p[0, 0])), float(abs(p[1, 1] - p[0, 1])))
    return res


def _longest(n, cons, bounds):
    v = [b[0] for b in bounds]
    for _ in range(n + 2):
        changed = False
        for i, j, d in cons:
            if v[j] < v[i] + d - 1e-9:
                v[j] = v[i] + d
                changed = True
        if not changed:
            return v
    return None


def _feasible(n, cx, cy, bx, by):
    vx = _longest(n, cx, bx)
    if vx is None or any(vx[i] > bx[i][1] + 1e-9 for i in range(n)):
        return None
    vy = _longest(n, cy, by)
    if vy is None or any(vy[i] > by[i][1] + 1e-9 for i in range(n)):
        return None
    return vx, vy


def _search(k, W, H, margin, gap, share_cuts, inner, max_solutions=1, time_limit=20.0, rects=None):
    """Placements of k nets (list of (rots, xs, ys)), at most `max_solutions`, or [] when none exists.
    rects: {rot: {part: (x, y, w, h)}} to evaluate other net shapes (default: this net)."""
    rects = rects or {r: part_rects(r, inner) for r in range(4)}
    names = list(rects[0])
    sols = []
    t0 = time.time()
    for rots in itertools.combinations_with_replacement(range(4), k):  # identical nets: order does not matter
        bx = [(margin - min(q[0] for q in rects[r].values()), W - margin - max(q[0] + q[2] for q in rects[r].values()))
              for r in rots]
        by = [(margin - min(q[1] for q in rects[r].values()), H - margin - max(q[1] + q[3] for q in rects[r].values()))
              for r in rots]
        if any(lo > hi + 1e-9 for lo, hi in bx + by):
            continue
        pairs = []
        for pa in names:          # strips first, then the parts that stick out: strongest pruning first
            for pb in names:
                for i in range(k):
                    for j in range(i + 1, k):
                        g = 0.0 if (share_cuts and pa == "strip" and pb == "strip") else gap
                        pairs.append((i, j, rects[rots[i]][pa], rects[rots[j]][pb], g))

        def rec(idx, cx, cy):
            if time.time() - t0 > time_limit or len(sols) >= max_solutions:
                return
            sol = _feasible(k, cx, cy, bx, by)
            if sol is None:
                return
            if idx == len(pairs):
                sols.append((rots, sol[0], sol[1]))
                return
            i, j, a, b, g = pairs[idx]
            vx, vy = sol
            # already separated by the current minimal solution? then that side first
            opts = [("x", i, j, a[0] + a[2] + g - b[0]), ("x", j, i, b[0] + b[2] + g - a[0]),
                    ("y", i, j, a[1] + a[3] + g - b[1]), ("y", j, i, b[1] + b[3] + g - a[1])]
            def slack(o):
                ax, p, q, d = o
                v = vx if ax == "x" else vy
                return v[q] - v[p] - d
            opts.sort(key=lambda o: -slack(o))
            for ax, p, q, d in opts:
                if ax == "x":
                    rec(idx + 1, cx + [(p, q, d)], cy)
                else:
                    rec(idx + 1, cx, cy + [(p, q, d)])
                if len(sols) >= max_solutions:
                    return

        rec(0, [], [])
        if len(sols) >= max_solutions or time.time() - t0 > time_limit:
            break
    return sols


def proves_no_fit(k: int, usable_w: float, usable_h: float, gap: float = 0.0, rects=None) -> bool:
    """True when k nets provably cannot be placed in usable_w x usable_h (inner-rectangle relaxation, see module doc)."""
    return not _search(k, usable_w, usable_h, 0.0, gap, True, inner=True, max_solutions=1, time_limit=1e9, rects=rects)


def rotate_rects(rects: dict, bbox: tuple) -> dict:
    """{part: rect} given in an unrotated frame with bounding box (w, h) -> {rot: {part: rect}} (rotated bboxes at 0)."""
    w, h = bbox
    out = {}
    for rot in range(4):
        c, s = [(1, 0), (0, 1), (-1, 0), (0, -1)][rot]
        R = np.array([[c, -s], [s, c]], float)
        corners = np.array([[0, 0], [w, 0], [w, h], [0, h]], float) @ R.T
        off = -corners.min(axis=0)
        d = {}
        for k, (x, y, rw, rh) in rects.items():
            p = np.array([[x, y], [x + rw, y + rh]], float) @ R.T + off
            d[k] = (float(p[:, 0].min()), float(p[:, 1].min()), float(abs(p[1, 0] - p[0, 0])), float(abs(p[1, 1] - p[0, 1])))
        out[rot] = d
    return out


def variant_rects(top_panel: int = 3, flaps_on_walls: bool = False, tab: float = 8.0, flap: float = 8.0,
                  separate_top: bool = False, inner: bool = False) -> tuple[dict, tuple]:
    """Part rectangles of design variants (for the comparison recorded in REQ-0018): the top face above panel
    `top_panel` (0..3 along the strip), glue flaps on the top square (default) or on the upper edges of the three
    other walls, side tab width, and optionally a separate top square (not attached). Returns ({part: rect}, bbox)."""
    F, Hh = 30.0, 100.0
    top_h = 0.0 if separate_top else (F if flaps_on_walls else F + flap)
    wall_flap = flap if flaps_on_walls else 0.0
    y0 = max(top_h, wall_flap)
    r = {"strip": (0.0, y0, 4 * F, Hh)}
    e = tab if inner else 0.0
    r["tab"] = (4 * F, y0 + e, tab, Hh - 2 * e)
    xt = top_panel * F
    if not separate_top:
        r["top"] = (xt, y0 - F, F, F)
        if not flaps_on_walls:
            ein = flap if inner else 0.0
            r["flap_back"] = (xt + ein, y0 - F - flap, F - 2 * ein, flap)
            if top_panel > 0 or True:
                r["flap_l"] = (xt - flap, y0 - F + ein, flap, F - 2 * ein)
                r["flap_r"] = (xt + F, y0 - F + ein, flap, F - 2 * ein)
    if flaps_on_walls:
        for i in range(4):
            if i != top_panel or separate_top:
                ein = flap if inner else 0.0
                r[f"wflap{i}"] = (i * F + ein, y0 - flap, F - 2 * ein, flap)
    xs = [q[0] for q in r.values()] + [q[0] + q[2] for q in r.values()]
    ys = [q[1] for q in r.values()] + [q[1] + q[3] for q in r.values()]
    dx, dy = -min(xs), -min(ys)
    r = {k: (q[0] + dx, q[1] + dy, q[2], q[3]) for k, q in r.items()}
    return r, (max(xs) - min(xs), max(ys) - min(ys))


def capacity(rects_rot: dict, W: float, H: float, margin: float, gap: float, share_cuts: bool = True, kmax: int = 4,
             time_limit: float = 60.0) -> int:
    for k in range(kmax, 0, -1):
        if _search(k, W, H, margin, gap, share_cuts, inner=False, max_solutions=1, time_limit=time_limit, rects=rects_rot):
            return k
    return 0


def plan_sheet(margin: float = 5.0, gap: float = 3.0, orientation: str = "portrait", share_cuts: bool = True,
               max_nets: int = 4) -> SheetPlan:
    pw, ph = A4 if orientation == "portrait" else (A4[1], A4[0])
    for k in range(max_nets, 0, -1):
        sols = _search(k, pw, ph, margin, gap, share_cuts, inner=False, max_solutions=40, time_limit=20.0)
        best = None
        for rots, xs, ys in sols:
            slots = sorted((Slot(r, round(x, 3), round(y, 3)) for r, x, y in zip(rots, xs, ys)),
                           key=lambda s: (s.y, s.x))
            plan = SheetPlan((pw, ph), orientation, margin, gap, share_cuts, slots)
            if check_layout(plan):
                continue
            info = largest_free_rect(free_grid(plan))
            if info is None or info[2] < INFO_MIN[0] or info[3] < INFO_MIN[1]:
                info = _fit_rect(free_grid(plan), INFO_MIN)
            if info is None:
                continue
            score = info[2] * info[3]
            if best is None or score > best[0]:
                plan.info = info
                best = (score, plan)
        if best is not None:
            return best[1]
    raise ValueError("no net fits on the sheet with these margins")


def _fit_rect(occ: np.ndarray, size: tuple):
    """Top-left-most free position for a w x h block (mm) or None."""
    w, h = (int(np.ceil(v / RES)) for v in size)
    res = cv2.matchTemplate(occ.astype(np.float32), np.ones((h, w), np.float32), cv2.TM_CCORR)
    ys, xs = np.nonzero(res < 0.5)
    if len(ys) == 0:
        return None
    k = np.lexsort((xs, ys))[0]
    return (xs[k] * RES, ys[k] * RES, size[0], size[1])


def _net_mask(slot: Slot, shape) -> np.ndarray:
    m = np.zeros(shape, np.uint8)
    poly = slot.polygon() / RES
    cv2.fillPoly(m, [np.round(poly * 16).astype(np.int32)], 1, lineType=cv2.LINE_8, shift=4)
    return cv2.dilate(m, np.ones((3, 3), np.uint8))


def free_grid(plan: SheetPlan, n: int | None = None) -> np.ndarray:
    """Occupancy raster (1 = used) of a sheet with its first `n` slots dilated by the gap, plus the margin."""
    pw, ph = plan.paper
    W, H = int(round(pw / RES)), int(round(ph / RES))
    mc = int(np.ceil(plan.margin / RES))
    occ = np.ones((H, W), np.uint8)
    occ[mc:H - mc, mc:W - mc] = 0
    r = int(np.ceil(plan.gap / RES))
    disk = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (2 * r + 1, 2 * r + 1))
    for s in plan.slots[: (len(plan.slots) if n is None else n)]:
        occ |= cv2.dilate(_net_mask(s, occ.shape), disk)
    return occ


def largest_free_rect(occ: np.ndarray, prefer_wide: bool = False, exclude: tuple | None = None):
    """Largest axis-aligned free rectangle (x, y, w, h) in mm (maximal rectangle by histograms)."""
    o = occ.copy()
    if exclude is not None:
        for r in ([exclude] if isinstance(exclude[0], (int, float, np.floating)) else exclude):
            x, y, w, h = (int(round(v / RES)) for v in r)
            o[max(0, y - 4):y + h + 4, max(0, x - 4):x + w + 4] = 1
    H, W = o.shape
    heights = np.zeros(W, np.int32)
    best, best_score = None, -1.0
    for r in range(H):
        heights = np.where(o[r] == 0, heights + 1, 0)
        stack = []
        for c in range(W + 1):
            h = int(heights[c]) if c < W else 0
            start = c
            while stack and stack[-1][1] >= h:
                s, sh = stack.pop()
                w = c - s
                score = sh * w * (2.0 if (prefer_wide and w > sh) else 1.0)
                if score > best_score:
                    best_score, best = score, (s, r - sh + 1, w, sh)
                start = s
            stack.append((start, h))
    if best is None:
        return None
    x, y, w, h = best
    return (x * RES, y * RES, w * RES, h * RES)


def sheet_blocks(plan: SheetPlan, n: int, want_guide: bool) -> tuple:
    """(info_rect, guide_rect|None) for a sheet holding the first `n` slots. A partly filled sheet first reserves the
    guide block (if wanted and it fits) and then puts the title/legend/scale bar into the best remaining place."""
    occ = free_grid(plan, n)
    if n < plan.capacity and want_guide:
        g = largest_free_rect(occ, prefer_wide=True)
        if g is not None and g[2] >= GUIDE_MIN[0] and g[3] >= GUIDE_MIN[1]:
            g = (g[0], g[1], g[2], min(g[3], 175.0))
            info = largest_free_rect(occ, exclude=g)
            if info is not None and info[2] >= INFO_MIN[0] and info[3] >= INFO_MIN[1]:
                return info, g
            gx = (g[0], g[1], g[2], g[3] - INFO_MIN[1] - 4)   # take the info block from the guide area
            if gx[3] >= GUIDE_MIN[1]:
                return (g[0], g[1] + gx[3] + 4, INFO_MIN[0] * 2, INFO_MIN[1]), gx
    if n == plan.capacity:
        return plan.info, None
    info = largest_free_rect(occ)
    return (info if info and info[2] >= INFO_MIN[0] and info[3] >= INFO_MIN[1] else plan.info), None


def guide_rect(plan: SheetPlan, n: int):
    return sheet_blocks(plan, n, True)[1]


def check_layout(plan: SheetPlan, net: Net = NET) -> list[str]:
    """Exact geometry: every cut outline inside the usable area; parts of different nets at least `gap` apart, except
    strip-to-strip contacts when cut lines may be shared (then they may touch but never overlap)."""
    errs = []
    pw, ph = plan.paper
    m = plan.margin
    polys = [s.polygon(net) for s in plan.slots]
    for i, p in enumerate(polys):
        if p[:, 0].min() < m - 1e-6 or p[:, 1].min() < m - 1e-6 or p[:, 0].max() > pw - m + 1e-6 or p[:, 1].max() > ph - m + 1e-6:
            errs.append(f"net {i} outside the printable area")
    parts = [part_polygons(s, net) for s in plan.slots]
    for i in range(len(parts)):
        for j in range(i + 1, len(parts)):
            for a, pa in parts[i].items():
                for b, pb in parts[j].items():
                    if a == "strip" and b == "strip" and plan.share_cuts:
                        if _rect_overlap(pa, pb) > 1e-6:
                            errs.append(f"nets {i}/{j}: strips overlap")
                        continue
                    d = polygon_distance(pa, pb)
                    if d < plan.gap - 1e-6:
                        errs.append(f"nets {i}/{j}: {a}-{b} only {d:.2f} mm apart (gap {plan.gap})")
    return errs


def part_polygons(slot: Slot, net: Net = NET) -> dict:
    M = slot.matrix(net)
    xs, ys, ws, hs = net.slots["left"]
    out = {"strip": apply(M, [(0, ys), (4 * ws, ys), (4 * ws, ys + hs), (0, ys + hs)]),
           "top": apply(M, net.faces["top"].poly)}
    for k in ("tab", "flap_left", "flap_right", "flap_back"):
        out[k] = apply(M, net.faces[k].poly)
    return out


def shared_cut_segments(plan: SheetPlan, net: Net = NET) -> list:
    """Segments where two nets' strips share a cut line (drawn once, cut once)."""
    segs = []
    strips = [part_polygons(s, net)["strip"] for s in plan.slots]
    for i in range(len(strips)):
        for j in range(i + 1, len(strips)):
            a, b = strips[i], strips[j]
            ax0, ay0 = a.min(axis=0); ax1, ay1 = a.max(axis=0)
            bx0, by0 = b.min(axis=0); bx1, by1 = b.max(axis=0)
            for xa in (ax0, ax1):
                for xb in (bx0, bx1):
                    if abs(xa - xb) < 1e-6 and min(ay1, by1) - max(ay0, by0) > 1e-6:
                        segs.append(((xa, max(ay0, by0)), (xa, min(ay1, by1))))
            for ya in (ay0, ay1):
                for yb in (by0, by1):
                    if abs(ya - yb) < 1e-6 and min(ax1, bx1) - max(ax0, bx0) > 1e-6:
                        segs.append(((max(ax0, bx0), ya), (min(ax1, bx1), ya)))
    return segs


def _rect_overlap(a: np.ndarray, b: np.ndarray) -> float:
    ax0, ay0 = a.min(axis=0); ax1, ay1 = a.max(axis=0)
    bx0, by0 = b.min(axis=0); bx1, by1 = b.max(axis=0)
    return max(0.0, min(ax1, bx1) - max(ax0, bx0)) * max(0.0, min(ay1, by1) - max(ay0, by0))


def _seg_dist(p, q, a, b) -> float:
    def pt_seg(x, s0, s1):
        d = s1 - s0
        t = np.clip(np.dot(x - s0, d) / max(np.dot(d, d), 1e-12), 0, 1)
        return float(np.linalg.norm(x - (s0 + t * d)))

    def cross(o, u, v):
        return (u[0] - o[0]) * (v[1] - o[1]) - (u[1] - o[1]) * (v[0] - o[0])

    d1, d2, d3, d4 = cross(a, b, p), cross(a, b, q), cross(p, q, a), cross(p, q, b)
    if d1 * d2 < 0 and d3 * d4 < 0:
        return 0.0
    return min(pt_seg(p, a, b), pt_seg(q, a, b), pt_seg(a, p, q), pt_seg(b, p, q))


def point_in_polygon(pt, poly) -> bool:
    x, y = pt
    inside = False
    n = len(poly)
    for i in range(n):
        x1, y1 = poly[i]
        x2, y2 = poly[(i + 1) % n]
        if (y1 > y) != (y2 > y) and x < (x2 - x1) * (y - y1) / (y2 - y1) + x1:
            inside = not inside
    return inside


def polygon_distance(a: np.ndarray, b: np.ndarray) -> float:
    if point_in_polygon(np.mean(a, axis=0), b) or point_in_polygon(np.mean(b, axis=0), a):
        return 0.0
    best = float("inf")
    for i in range(len(a)):
        p, q = a[i], a[(i + 1) % len(a)]
        for j in range(len(b)):
            best = min(best, _seg_dist(p, q, b[j], b[(j + 1) % len(b)]))
    return best


_PLANS: dict = {}


def get_plan(margin: float, gap: float, orientation: str, share_cuts: bool = True) -> SheetPlan:
    key = (round(margin, 2), round(gap, 2), orientation, share_cuts)
    if key not in _PLANS:
        _PLANS[key] = plan_sheet(margin, gap, orientation, share_cuts)
    return _PLANS[key]


def plan_job(n_pieces: int, margin: float = 5.0, gap: float = 3.0, paper: str = "auto", guide: bool = True,
             share_cuts: bool = True) -> dict:
    """Sheets/pages for a job: orientation (auto = fewer pages, tie -> portrait), nets per sheet, and where the guide
    goes (the free part of the last sheet when it fits, otherwise one extra page)."""
    options = ["portrait", "landscape"] if paper == "auto" else [paper]
    best = None
    for o in options:
        p = get_plan(margin, gap, o, share_cuts)
        sheets = -(-n_pieces // p.capacity) if n_pieces else 0
        last = n_pieces - (sheets - 1) * p.capacity if sheets else 0
        guide_on_last = bool(guide and sheets and guide_rect(p, last) is not None)
        pages = sheets + (1 if guide and not guide_on_last else 0)
        cand = {"orientation": o, "per_sheet": p.capacity, "sheets": sheets, "pages": pages,
                "guide": "none" if not guide else ("last_sheet" if guide_on_last else "own_page"),
                "margin": margin, "gap": gap, "share_cuts": share_cuts, "pieces": n_pieces}
        if best is None or (cand["pages"], cand["sheets"]) < (best["pages"], best["sheets"]):
            best = cand
    return best
