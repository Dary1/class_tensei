"""Open-bottom square-prism net (REQ-0018 D1) and its fold simulation.

Net coordinates: millimetres, x to the right, y DOWN (the way the sheet is read), origin at the top-left of the net's
bounding box. The printed side is the side you look at. Layout (not to scale):

            +--------+                       <- back flap (glue)
       left |  top   | right                 <- top face (marker) with left/right flaps (glue)
       flap |  face  | flap
   +--------+--------+--------+--------+
   |  left  |  back  | right  | front  |\\     <- four 30 x 100 mm side panels (art) + side glue tab
   |        |        |        |        | |
   +--------+--------+--------+--------+/

Every fold is a mountain fold (the printed side stays outside). The strip runs left | back | right | front: the same
cyclic order as REQ-0001's front, left, back, right (going right along the sheet = counter-clockwise seen from above).
The side tab on the front panel's right edge is glued inside the left panel's free edge; the top face is hinged on the
front panel, so the far edge of the top face is the piece's BACK and the marker is drawn upright relative to the front
panel: its top edge (ArUco row 0) points to the back (vision-interface §1.2, spec 5.4). No bottom face (user request).

`fold()` folds the net in 3-D by rotating every face about its hinge (a tree rooted at the front panel) and
`check_fold()` proves the physical properties the user relies on (closed square tube, every image upright and not
mirrored and on the right flank, marker up = back, glue parts inside and not colliding).
"""
from __future__ import annotations

import math
from dataclasses import dataclass, field

import numpy as np

from ..geometry import FACE_MM, MARKER_MM, PIECE_HEIGHT_MM

F = FACE_MM            # 30 mm side of the square
H = PIECE_HEIGHT_MM    # 100 mm wall height
TAB_MM = 8.0           # side glue tab width
FLAP_MM = 8.0          # top-face glue flap depth
STRIP = ("left", "back", "right", "front")     # side panels left to right on the sheet
AROUND = ("front", "left", "back", "right")    # walking around the finished piece (front -> its left -> back -> right)
SIDE_JA = {"front": "正面", "left": "左", "back": "背面", "right": "右"}
Y0 = FLAP_MM + F       # y of the panels' top edge (38 mm)
X_FRONT = 3 * F        # x of the front panel's left edge (90 mm)
NET_W = 4 * F + TAB_MM  # 128 mm
NET_H = Y0 + H          # 138 mm


@dataclass(frozen=True)
class NetFace:
    name: str
    kind: str               # panel | top | tab | flap
    poly: tuple             # ((x, y), ...) clockwise on the sheet
    parent: str | None      # face it hangs on (fold tree)
    hinge: tuple | None     # ((x0, y0), (x1, y1)) shared edge with the parent
    glue: bool = False      # printed side gets glue


@dataclass
class Net:
    faces: dict = field(default_factory=dict)   # name -> NetFace
    outline: list = field(default_factory=list)  # cut polygon (x, y)
    folds: list = field(default_factory=list)    # [((x0, y0), (x1, y1), "mountain")]
    slots: dict = field(default_factory=dict)    # panel name -> (x, y, w, h), image placed upright (top edge at y)
    top: tuple = (0.0, 0.0, 0.0, 0.0)            # top face square (x, y, w, h)
    marker: tuple = (0.0, 0.0, 0.0, 0.0)         # marker square incl. black border (x, y, w, h), upright
    label_tab: tuple = (0.0, 0.0, 0.0)           # (cx, cy, angle_deg) of the side-tab label (reads along the tab)
    label_flap: tuple = (0.0, 0.0)               # centre of the back-flap label
    width: float = NET_W
    height: float = NET_H


def _rect(x, y, w, h):
    return ((x, y), (x + w, y), (x + w, y + h), (x, y + h))


def build_net() -> Net:
    n = Net()
    for i, side in enumerate(STRIP):
        x = i * F
        n.slots[side] = (x, Y0, F, H)
    parents = {"front": (None, None), "right": ("front", ((X_FRONT, Y0), (X_FRONT, Y0 + H))),
               "back": ("right", ((2 * F, Y0), (2 * F, Y0 + H))), "left": ("back", ((F, Y0), (F, Y0 + H)))}
    for side, (par, hinge) in parents.items():
        n.faces[side] = NetFace(side, "panel", _rect(*n.slots[side]), par, hinge)
    xr = 4 * F
    t = TAB_MM
    n.faces["tab"] = NetFace("tab", "tab", ((xr, Y0), (xr + t, Y0 + t), (xr + t, Y0 + H - t), (xr, Y0 + H)),
                             "front", ((xr, Y0), (xr, Y0 + H)), glue=True)
    n.top = (X_FRONT, FLAP_MM, F, F)
    n.faces["top"] = NetFace("top", "top", _rect(*n.top), "front", ((X_FRONT, Y0), (X_FRONT + F, Y0)))
    x0, x1, yt, yb = X_FRONT, X_FRONT + F, FLAP_MM, Y0
    d = FLAP_MM
    n.faces["flap_left"] = NetFace("flap_left", "flap", ((x0, yb), (x0 - d, yb - d), (x0 - d, yt + d), (x0, yt)),
                                   "top", ((x0, yt), (x0, yb)), glue=True)
    n.faces["flap_right"] = NetFace("flap_right", "flap", ((x1, yt), (x1 + d, yt + d), (x1 + d, yb - d), (x1, yb)),
                                    "top", ((x1, yt), (x1, yb)), glue=True)
    n.faces["flap_back"] = NetFace("flap_back", "flap", ((x0, yt), (x0 + d, yt - d), (x1 - d, yt - d), (x1, yt)),
                                   "top", ((x0, yt), (x1, yt)), glue=True)
    # cut outline, clockwise from the strip's top-left corner
    n.outline = [(0.0, Y0), (x0, Y0), (x0 - d, yb - d), (x0 - d, yt + d), (x0, yt), (x0 + d, yt - d), (x1 - d, yt - d),
                 (x1, yt), (x1 + d, yt + d), (x1 + d, yb - d), (x1, Y0), (xr + t, Y0 + t), (xr + t, Y0 + H - t),
                 (xr, Y0 + H), (0.0, Y0 + H)]
    for f in n.faces.values():
        if f.hinge is not None:
            n.folds.append((f.hinge[0], f.hinge[1], "mountain"))
    m = (F - MARKER_MM) / 2
    n.marker = (X_FRONT + m, FLAP_MM + m, MARKER_MM, MARKER_MM)
    n.label_tab = (xr + t / 2, Y0 + H / 2, -90.0)
    n.label_flap = (X_FRONT + F / 2, FLAP_MM / 2)
    return n


NET = build_net()


# ------------------------------------------------------------------ placement on the sheet (rotations only)
def placement_matrix(rot: int, x: float, y: float, net: Net = NET) -> np.ndarray:
    """3x3 affine net -> sheet (mm, y down) for a net rotated by rot*90 degrees (clockwise on the sheet, y down) whose
    rotated bounding box has its top-left corner at (x, y). Never mirrored (det = +1)."""
    rot %= 4
    c, s = [(1, 0), (0, 1), (-1, 0), (0, -1)][rot]
    R = np.array([[c, -s], [s, c]], float)  # y-down screen: positive angle turns clockwise
    corners = np.array([[0, 0], [net.width, 0], [net.width, net.height], [0, net.height]], float) @ R.T
    off = np.array([x, y]) - corners.min(axis=0)
    M = np.eye(3)
    M[:2, :2] = R
    M[:2, 2] = off
    return M


def apply(M: np.ndarray, pts) -> np.ndarray:
    p = np.asarray(pts, float).reshape(-1, 2)
    return p @ M[:2, :2].T + M[:2, 2]


def rotated_size(rot: int, net: Net = NET) -> tuple[float, float]:
    return (net.width, net.height) if rot % 2 == 0 else (net.height, net.width)


# ------------------------------------------------------------------ fold simulation
def _embed(p) -> np.ndarray:
    """Flat net (x, y down) -> 3-D (x, -y, 0): x right, Y up, Z toward the viewer = the printed side's normal."""
    return np.array([p[0], -p[1], 0.0])


def _rot_about(p0: np.ndarray, p1: np.ndarray, ang: float) -> np.ndarray:
    u = (p1 - p0) / np.linalg.norm(p1 - p0)
    K = np.array([[0, -u[2], u[1]], [u[2], 0, -u[0]], [-u[1], u[0], 0]])
    R = np.eye(3) + math.sin(ang) * K + (1 - math.cos(ang)) * K @ K
    T = np.eye(4)
    T[:3, :3] = R
    T[:3, 3] = p0 - R @ p0
    return T


def fold(net: Net = NET, angle_deg: float = 90.0) -> dict[str, np.ndarray]:
    """4x4 transform per face: embedded flat net point -> folded 3-D point. The front panel stays in place (printed
    side toward +Z). Each child turns about its hinge by `angle_deg` in the mountain sense (away from the printed side,
    i.e. its centroid goes to Z < 0 in its parent's flat frame)."""
    T = {}
    order = ["front"]
    while order:
        name = order.pop(0)
        f = net.faces[name]
        if f.parent is None:
            T[name] = np.eye(4)
        else:
            a, b = _embed(f.hinge[0]), _embed(f.hinge[1])
            cen = np.append(_embed(np.mean(f.poly, axis=0)), 1.0)
            best = None
            for sgn in (1, -1):
                R = _rot_about(a, b, sgn * math.radians(angle_deg))
                if (R @ cen)[2] < 0:
                    best = R
            T[name] = T[f.parent] @ best
        order += [c.name for c in net.faces.values() if c.parent == name]
    return T


def to3d(T: np.ndarray, pts) -> np.ndarray:
    P = np.array([np.append(_embed(p), 1.0) for p in np.asarray(pts, float).reshape(-1, 2)])
    return (P @ T.T)[:, :3]


def dir3d(T: np.ndarray, d) -> np.ndarray:
    """A direction given in net coordinates (x, y down) after folding."""
    v = _embed(d)
    return T[:3, :3] @ v


# Folded frame (front panel unmoved): the piece occupies x in [90, 120], Y in [-138, -38], Z in [-30, 0].
UP = np.array([0.0, 1.0, 0.0])
FRONT = np.array([0.0, 0.0, 1.0])
LEFT = np.cross(UP, FRONT)        # +X: the piece's own left (right-handed: right = front x up)
RIGHT = -LEFT
OUTWARD = {"front": FRONT, "left": LEFT, "back": -FRONT, "right": RIGHT}
BOX_MIN = np.array([X_FRONT, -(Y0 + H), -F])
BOX_MAX = np.array([X_FRONT + F, -Y0, 0.0])


def piece_frame_to_board(cx: float, cy: float, heading_deg: float, base_z: float) -> tuple[np.ndarray, np.ndarray]:
    """(A, t): folded-frame point p -> board point A @ p + t for a piece whose footprint centre is at board (cx, cy)
    (mm), whose front faces `heading_deg` (vision-interface §1.2) and whose bottom is `base_z` mm above the display
    plane (z into the screen, so the bottom is at z = -base_z)."""
    from ..geometry import front_from_heading
    fx, fy = front_from_heading(heading_deg)
    front_b = np.array([fx, fy, 0.0])
    up_b = np.array([0.0, 0.0, -1.0])
    left_b = np.cross(up_b, front_b)
    A = np.column_stack([left_b, up_b, front_b])  # images of LEFT(+X), UP(+Y), FRONT(+Z)
    c_f = np.array([X_FRONT + F / 2, -(Y0 + H), -F / 2])  # footprint centre in the folded frame
    t = np.array([cx, cy, -base_z]) - A @ c_f
    return A, t


def check_fold(net: Net = NET, views: dict | None = None) -> list[str]:
    """Physical properties of the folded net; returns a list of violations (empty = correct).
    views: {side: (camera_right, camera_up, toward_camera)} in the folded frame (from `views.view_frames`); when given,
    every panel's image must be exactly the orthographic view taken from outside that flank."""
    T = fold(net)
    errs = []
    tol = 1e-6

    def inside_box(P):
        return np.all(P >= BOX_MIN - 1e-6) and np.all(P <= BOX_MAX + 1e-6)

    # 1) side panels form the closed square tube, printed side outward, images upright and not mirrored
    for side in STRIP:
        f = net.faces[side]
        P = to3d(T[side], f.poly)
        if not inside_box(P):
            errs.append(f"{side}: panel outside the prism box")
        n = np.cross(dir3d(T[side], (1, 0)), dir3d(T[side], (0, -1)))  # right x up of the printed image
        if np.linalg.norm(n - OUTWARD[side]) > tol:
            errs.append(f"{side}: printed side faces {np.round(n, 3)}, expected outward {OUTWARD[side]}")
        # all four corners on the expected wall plane
        k = int(np.argmax(np.abs(OUTWARD[side])))
        plane = BOX_MAX[k] if OUTWARD[side][k] > 0 else BOX_MIN[k]
        if np.max(np.abs(P[:, k] - plane)) > tol:
            errs.append(f"{side}: not on its wall plane")
        if np.linalg.norm(dir3d(T[side], (0, -1)) - UP) > tol:
            errs.append(f"{side}: image not upright")
        if views:
            cr, cu, tc = views[side]
            if np.linalg.norm(dir3d(T[side], (1, 0)) - cr) > tol or np.linalg.norm(dir3d(T[side], (0, -1)) - cu) > tol \
                    or np.linalg.norm(OUTWARD[side] - tc) > tol:
                errs.append(f"{side}: printed image is not the view from outside this flank")
    # walls cover all four sides exactly once
    seen = sorted(tuple(np.round(OUTWARD[s], 6)) for s in STRIP)
    if len(set(seen)) != 4:
        errs.append("walls do not cover four distinct sides")
    # walking around: front -> left -> back -> right turns the same way each step (counter-clockwise from above)
    for a, b in zip(AROUND, AROUND[1:] + AROUND[:1]):
        turn = np.cross(OUTWARD[a], OUTWARD[b])
        if np.linalg.norm(turn - UP) > tol:
            errs.append(f"walk {a}->{b} is not one quarter turn counter-clockwise seen from above")
    # 2) top face: covers the top, printed side up, marker top edge (net -y) toward the back, not mirrored
    P = to3d(T["top"], net.faces["top"].poly)
    if np.max(np.abs(P[:, 1] - BOX_MAX[1])) > tol or not inside_box(P):
        errs.append("top face not on the top")
    mu, mr = dir3d(T["top"], (0, -1)), dir3d(T["top"], (1, 0))
    if np.linalg.norm(mu - (-FRONT)) > tol:
        errs.append(f"marker top edge points to {np.round(mu, 3)}, expected the piece back")
    if np.linalg.norm(np.cross(mr, mu) - UP) > tol:
        errs.append("marker mirrored or not facing up")
    # 3) glue parts: inside the walls, printed (glue) side against the wall's inner surface
    targets = {"tab": "left", "flap_left": "right", "flap_right": "left", "flap_back": "back"}
    for g, wall in targets.items():
        f = net.faces[g]
        Pg = to3d(T[g], f.poly)
        k = int(np.argmax(np.abs(OUTWARD[wall])))
        plane = BOX_MAX[k] if OUTWARD[wall][k] > 0 else BOX_MIN[k]
        if np.max(np.abs(Pg[:, k] - plane)) > tol or not inside_box(Pg):
            errs.append(f"{g}: not lying on the inside of the {wall} wall")
        n = np.cross(dir3d(T[g], (1, 0)), dir3d(T[g], (0, -1)))
        if np.linalg.norm(n - OUTWARD[wall]) > tol:
            errs.append(f"{g}: glue side does not face the {wall} wall")
    # 4) the side tab and the right flap share the inside of the left wall: their areas must not overlap
    a = _wall_poly(to3d(T["tab"], net.faces["tab"].poly), "left")
    b = _wall_poly(to3d(T["flap_right"], net.faces["flap_right"].poly), "left")
    ov = _overlap_area(a, b)
    if ov > 1e-6:
        errs.append(f"side tab and top flap overlap inside the left wall ({ov:.3f} mm2)")
    return errs


def _wall_poly(P3: np.ndarray, wall: str) -> np.ndarray:
    k = int(np.argmax(np.abs(OUTWARD[wall])))
    keep = [i for i in range(3) if i != k]
    return P3[:, keep]


def _overlap_area(a: np.ndarray, b: np.ndarray) -> float:
    """Area of the intersection of two convex polygons (Sutherland-Hodgman)."""
    def clip(subject, clipper):
        out = list(subject)
        cl = list(clipper)
        # orientation of the clipper
        area = sum(cl[i][0] * cl[(i + 1) % len(cl)][1] - cl[(i + 1) % len(cl)][0] * cl[i][1] for i in range(len(cl)))
        sgn = 1 if area > 0 else -1
        for i in range(len(cl)):
            p, q = np.asarray(cl[i]), np.asarray(cl[(i + 1) % len(cl)])
            inp, out = out, []
            if not inp:
                break

            def inside(r):
                return sgn * ((q[0] - p[0]) * (r[1] - p[1]) - (q[1] - p[1]) * (r[0] - p[0])) >= -1e-12

            for j in range(len(inp)):
                cur, prv = np.asarray(inp[j]), np.asarray(inp[j - 1])
                if inside(cur):
                    if not inside(prv):
                        out.append(_isect(prv, cur, p, q))
                    out.append(cur)
                elif inside(prv):
                    out.append(_isect(prv, cur, p, q))
        return out

    poly = clip(a, b)
    if len(poly) < 3:
        return 0.0
    return abs(sum(poly[i][0] * poly[(i + 1) % len(poly)][1] - poly[(i + 1) % len(poly)][0] * poly[i][1]
                   for i in range(len(poly)))) / 2


def _isect(a, b, p, q):
    d1, d2 = b - a, q - p
    den = d1[0] * d2[1] - d1[1] * d2[0]
    if abs(den) < 1e-15:
        return b
    t = ((p[0] - a[0]) * d2[1] - (p[1] - a[1]) * d2[0]) / den
    return a + t * d1


def polygon_area(pts) -> float:
    p = np.asarray(pts, float)
    return abs(float(np.sum(p[:, 0] * np.roll(p[:, 1], -1) - np.roll(p[:, 0], -1) * p[:, 1]))) / 2
