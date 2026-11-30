"""The four orthographic views of a unit's avatar and the art that goes on the prism walls.

View frames: the Unity bake (`unity/Assets/Tensei/Cinematics/AvatarBake.cs`, Sides = front 0, right 90, back 180,
left 270 degrees of yaw; camera right = yaw-rotated `Vector3.left`; avatar facing +Z with its right hand at +X) puts,
for each view, the camera's right / up / toward-camera axes at the directions below. They are written in the folded
frame of `net.py` (LEFT, UP, FRONT of the piece; the avatar stands in the prism facing the piece's front). The Unity
test `AvatarBakeTests.Bake_ViewsMatchThePrismFrames` renders a figure with coloured markers and checks the same
frames on the real bake output, and `net.check_fold(views=VIEWS)` proves that every panel then shows exactly the view
seen from outside that flank.
"""
from __future__ import annotations

from pathlib import Path

import cv2
import numpy as np

from ..geometry import FACE_MM, PIECE_HEIGHT_MM
from .net import FRONT, LEFT, UP

RIGHT = -LEFT
# side -> (camera right, camera up, from the avatar toward the camera)
VIEWS = {
    "front": (LEFT, UP, FRONT),
    "right": (FRONT, UP, RIGHT),
    "back": (RIGHT, UP, -FRONT),
    "left": (-FRONT, UP, LEFT),
}


def art_px(dpi: int) -> tuple[int, int]:
    """(width, height) in pixels of one 30 x 100 mm wall at `dpi`."""
    return int(round(FACE_MM / 25.4 * dpi)), int(round(PIECE_HEIGHT_MM / 25.4 * dpi))


def flatten(rgba: np.ndarray, bg=(255, 255, 255)) -> np.ndarray:
    """RGBA uint8 (RGB order) -> RGB uint8 on a solid background (no transparency reaches the PDF)."""
    if rgba.shape[2] == 3:
        return rgba.copy()
    a = rgba[..., 3:4].astype(np.float32) / 255.0
    c = rgba[..., :3].astype(np.float32)
    out = c * a + np.asarray(bg, np.float32)[None, None] * (1 - a)
    return np.clip(out + 0.5, 0, 255).astype(np.uint8)


def prepare_art(src, dpi: int = 300, bg=(255, 255, 255)) -> np.ndarray:
    """A rendered wall (path or RGBA/RGB array, any multiple of the target size, e.g. 2x supersampled) -> RGB uint8 of
    exactly 30 x 100 mm at `dpi`, flattened on `bg`, downscaled with an area filter (anti-aliased edges)."""
    if isinstance(src, (str, Path)):
        im = cv2.imread(str(src), cv2.IMREAD_UNCHANGED)
        if im is None:
            raise FileNotFoundError(src)
        im = cv2.cvtColor(im, cv2.COLOR_BGRA2RGBA if im.shape[2] == 4 else cv2.COLOR_BGR2RGB)
    else:
        im = np.asarray(src)
    rgb = flatten(im, bg)
    w, h = art_px(dpi)
    if rgb.shape[1] != w or rgb.shape[0] != h:
        if abs(rgb.shape[1] / rgb.shape[0] - w / h) > 0.01:
            raise ValueError(f"wall art aspect {rgb.shape[1]}x{rgb.shape[0]} is not 30:100")
        rgb = cv2.resize(rgb, (w, h), interpolation=cv2.INTER_AREA if rgb.shape[1] > w else cv2.INTER_CUBIC)
    return rgb


# ------------------------------------------------------------------ placeholder renderer (tests / no GPU)
def _figure(seed: int):
    """A tiny figure of spheres in the piece frame (metres; components along LEFT, UP, FRONT): red nose at the front,
    blue backpack at the back, green hand on its LEFT, yellow hand on its RIGHT — so the flanks are unambiguous."""
    rng = np.random.default_rng(seed)
    skin = tuple(int(v) for v in rng.integers(170, 235, 3))
    cloth = tuple(int(v) for v in rng.integers(40, 200, 3))
    hair = tuple(int(v) for v in rng.integers(20, 120, 3))
    s = []

    def add(l, u, f, r, col):
        s.append((np.array([l, u, f], float), r, col))

    for k in range(6):  # legs
        add(0.07, 0.08 + k * 0.13, 0, 0.065, (60, 60, 70))
        add(-0.07, 0.08 + k * 0.13, 0, 0.065, (60, 60, 70))
    for k in range(5):  # torso
        add(0, 0.85 + k * 0.1, 0, 0.17, cloth)
    add(0.22, 1.1, 0, 0.06, cloth); add(-0.22, 1.1, 0, 0.06, cloth)
    add(0.24, 0.92, 0, 0.055, cloth); add(-0.24, 0.92, 0, 0.055, cloth)
    add(0.25, 0.78, 0.02, 0.06, (40, 170, 60))     # LEFT hand: green
    add(-0.25, 0.78, 0.02, 0.06, (230, 200, 30))   # RIGHT hand: yellow
    add(0, 1.42, 0, 0.17, skin)                    # head
    add(0, 1.50, -0.03, 0.17, hair)                # hair (towards the back)
    add(0, 1.42, 0.17, 0.035, (220, 40, 40))       # nose: red, FRONT
    add(0.06, 1.46, 0.145, 0.02, (20, 20, 20)); add(-0.06, 1.46, 0.145, 0.02, (20, 20, 20))  # eyes
    add(0, 1.05, -0.2, 0.12, (40, 70, 200))        # backpack: blue, BACK
    add(0.07, 0.03, 0.06, 0.06, (30, 30, 30)); add(-0.07, 0.03, 0.06, 0.06, (30, 30, 30))  # shoes (toes forward)
    return s


def _basis(v: np.ndarray) -> np.ndarray:
    """Components of a folded-frame direction along the figure's (LEFT, UP, FRONT) axes."""
    return np.array([v @ LEFT, v @ UP, v @ FRONT])


def placeholder_views(seed: int, dpi: int = 300, ss: int = 2, label: str = "") -> dict[str, np.ndarray]:
    """Orthographic RGBA renders of the sphere figure for the four VIEWS, framed like the Unity bake (one scale for
    all four, feet on a 3 % baseline, 3 % top margin)."""
    fig = _figure(seed)
    W, Hh = (v * ss for v in art_px(dpi))
    margin = 0.03
    top = max(c[1] + r for c, r, _ in fig)
    bottom = min(c[1] - r for c, r, _ in fig)
    width = 0.0
    for cr, _, _ in VIEWS.values():
        xs = [c @ _basis(cr) for c, r, _ in fig]
        width = max(width, max(abs(x) + r for x, (_, r, _) in zip(xs, fig)) * 2)
    scale = min(Hh * (1 - 2 * margin) / (top - bottom), W * (1 - 2 * margin) / width)
    out = {}
    for side, (cr, cu, tc) in VIEWS.items():
        img = np.zeros((Hh, W, 4), np.uint8)
        bcr, bcu, btc = _basis(cr), _basis(cu), _basis(tc)
        items = sorted(fig, key=lambda it: it[0] @ btc)  # far first
        for c, r, col in items:
            x = W / 2 + (c @ bcr) * scale
            y = Hh - margin * Hh - (c @ bcu - bottom) * scale
            # simple shading: lighter toward the camera-left-top
            cv2.circle(img, (int(round(x * 4)), int(round(y * 4))), int(round(r * scale * 4)), (*col, 255), -1,
                       lineType=cv2.LINE_AA, shift=2)
        if label:
            cv2.putText(img, label, (int(W * 0.06), int(Hh * 0.06)), cv2.FONT_HERSHEY_SIMPLEX, W / 260, (90, 90, 90, 255),
                        max(1, ss), cv2.LINE_AA)
        out[side] = img
    return out


def placeholder_face(seed: int, size: int = 256) -> np.ndarray:
    v = placeholder_views(seed, dpi=150, ss=1)["front"]
    h = v.shape[0]
    crop = v[int(h * 0.02):int(h * 0.02) + v.shape[1], :]
    return cv2.resize(flatten(crop, (238, 236, 230)), (size, size), interpolation=cv2.INTER_AREA)


def view_frames_ok() -> bool:
    """The four frames are right-handed (right x up = toward camera) and distinct."""
    return all(np.allclose(np.cross(cr, cu), tc) for cr, cu, tc in VIEWS.values()) and \
        len({tuple(np.round(tc, 6)) for _, _, tc in VIEWS.values()}) == 4


__all__ = ["VIEWS", "art_px", "flatten", "prepare_art", "placeholder_views", "placeholder_face", "view_frames_ok"]
