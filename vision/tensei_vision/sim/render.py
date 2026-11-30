"""Synthetic camera renderer (numpy/OpenCV ray casting).

Scene (board frame, mm, z into the screen, camera at negative z):
- emissive screen plane z=0 (3840x2160 texture at the pixel pitch) under a flat cover sheet
  (thickness t, index n; refraction is exact, reflections of ceiling lamps with Fresnel and an
  anti-glare blur), surrounded by a matte cabinet top;
- boxes (pieces 30x30x100 mm with printed textures on each face, calibration targets);
- capsules (arms/hands) that occlude and cast soft vertical shadows on paper surfaces.
Camera: pinhole + OpenCV radial/tangential distortion (ground-truth lens), vignetting, optical PSF,
defocus/motion blur, exposure (locked or auto), shot/read noise, white-balance error, sRGB gamma,
8-bit quantisation, optional JPEG/MJPG compression.

Every pixel's ray is computed through the true lens model; per-object regions are super-sampled
(ss x ss) and area-averaged, so edges are anti-aliased. Rendering is independent of the detector:
the vision pipeline only ever sees the 8-bit image and its own calibration.
"""
from __future__ import annotations

import math
from dataclasses import dataclass, field

import cv2
import numpy as np

from ..geometry import PITCH_MM, SCREEN_H_PX, SCREEN_W_PX, Intrinsics, Pose, undistort_px


def srgb_to_linear(x: np.ndarray) -> np.ndarray:
    x = x.astype(np.float32) / 255.0
    return np.where(x <= 0.04045, x / 12.92, ((x + 0.055) / 1.055) ** 2.4).astype(np.float32)


_L2S_N = 16384
_l = np.linspace(0, 1, _L2S_N)
_L2S_LUT = np.clip(np.where(_l <= 0.0031308, 12.92 * _l, 1.055 * np.power(_l, 1 / 2.4) - 0.055) * 255 + 0.5,
                   0, 255).astype(np.uint8)


def linear_to_srgb8(x: np.ndarray) -> np.ndarray:
    """sRGB encode + 8-bit quantisation through a 14-bit LUT (fast for 4K frames)."""
    idx = np.clip(x * (_L2S_N - 1) + 0.5, 0, _L2S_N - 1).astype(np.uint16)
    return _L2S_LUT[idx]


# ------------------------------------------------------------------ ray grid (cached per lens)
class RayGrid:
    """Normalized undistorted coordinates (x/z, y/z) for every image pixel, stored on a coarse grid
    (the mapping is smooth) and sampled bilinearly."""

    def __init__(self, intr: Intrinsics, step: int = 4):
        self.intr, self.step = intr, step
        gx = np.arange(0, intr.width + step, step, dtype=np.float64)
        gy = np.arange(0, intr.height + step, step, dtype=np.float64)
        X, Y = np.meshgrid(gx, gy)
        pts = np.stack([X.ravel(), Y.ravel()], axis=1).reshape(-1, 1, 2)
        und = undistort_px(pts, intr.K, intr.dist).reshape(len(gy), len(gx), 2).astype(np.float32)
        self.gx = np.ascontiguousarray(und[..., 0])
        self.gy = np.ascontiguousarray(und[..., 1])

    def sample(self, xs: np.ndarray, ys: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
        mx = (xs / self.step).astype(np.float32)
        my = (ys / self.step).astype(np.float32)
        a = cv2.remap(self.gx, mx, my, cv2.INTER_LINEAR, borderMode=cv2.BORDER_REPLICATE)
        b = cv2.remap(self.gy, mx, my, cv2.INTER_LINEAR, borderMode=cv2.BORDER_REPLICATE)
        return a, b

    def full(self) -> tuple[np.ndarray, np.ndarray]:
        W, H = self.intr.width, self.intr.height
        xs, ys = np.meshgrid(np.arange(W, dtype=np.float32), np.arange(H, dtype=np.float32))
        return self.sample(xs, ys)


def rays_from_norm(xn, yn, pose: Pose):
    """normalized coords -> board-frame unit directions (..., 3) float32."""
    Rt = pose.R.T.astype(np.float32)
    d = np.stack([xn, yn, np.ones_like(xn)], axis=-1) @ Rt.T
    d /= np.linalg.norm(d, axis=-1, keepdims=True)
    return d


# ------------------------------------------------------------------ scene objects
@dataclass
class Face:
    tex: np.ndarray  # HxWx3 float32 linear albedo (or emission)
    u_axis: int
    u_sign: float
    v_axis: int
    v_sign: float


@dataclass
class Box:
    centre: np.ndarray  # (3,)
    axes: np.ndarray  # (3,3) rows: unit axes in board frame
    half: np.ndarray  # (3,)
    faces: dict  # (axis, sign) -> Face ; missing faces are drawn with `default_albedo`
    default_albedo: tuple = (0.5, 0.5, 0.5)
    tag: str = ""

    def corners(self) -> np.ndarray:
        s = np.array([[i, j, k] for i in (-1, 1) for j in (-1, 1) for k in (-1, 1)], dtype=np.float64)
        return self.centre[None] + (s * self.half[None]) @ self.axes


@dataclass
class Capsule:
    p0: np.ndarray
    p1: np.ndarray
    radius: float
    albedo: tuple = (0.33, 0.42, 0.62)  # linear BGR (skin-ish)


@dataclass
class Lamp:
    """Ceiling lamp seen in the cover-sheet reflection. Centre in board frame (z negative, above)."""
    centre: tuple
    size: tuple  # (w, h) mm
    luminance: float  # cd/m2


@dataclass
class Lighting:
    lux: float = 500.0  # illuminance on the piece tops
    cct: float = 5000.0  # lamp colour temperature; the camera white balance is fixed at 5000 K
    side_factor: float = 0.45
    gradient: float = 0.15  # +-15 % illuminance variation across the board
    gradient_dir: float = 30.0
    room_luminance: float = 60.0  # diffuse reflection veil source (ceiling/walls)
    lamps: list = field(default_factory=list)
    sheet_reflectance: float = 0.045  # Fresnel at normal incidence (glass/acrylic)
    antiglare_blur_mm: float = 6.0


def cct_tint(cct: float) -> np.ndarray:
    """Approximate BGR multipliers for a lamp of the given CCT under a 5000 K white balance."""
    table = {2700: (0.55, 0.96, 1.38), 3000: (0.62, 0.97, 1.30), 4000: (0.82, 0.99, 1.12),
             5000: (1.0, 1.0, 1.0), 6500: (1.16, 1.0, 0.90)}
    ks = sorted(table)
    c = min(max(cct, ks[0]), ks[-1])
    for a, b in zip(ks, ks[1:]):
        if a <= c <= b:
            w = (c - a) / (b - a)
            return np.array([(1 - w) * table[a][i] + w * table[b][i] for i in range(3)], np.float32)
    return np.ones(3, np.float32)


@dataclass
class Screen:
    texture_srgb: np.ndarray  # SCREEN_H x SCREEN_W x 3 uint8 (BGR)
    peak_nits: float = 350.0  # luminance of sRGB 255 at the brightness used
    pitch_mm: float = PITCH_MM
    black_nits: float = 0.4  # LCD black level
    sheet_thickness: float = 3.0
    sheet_index: float = 1.5
    cabinet_albedo: float = 0.08
    margin_mm: float = 25.0  # bezel/cabinet rim around the active area


@dataclass
class CameraPipe:
    exposure: float = 1.0  # multiplier: linear signal = radiance * exposure * base_gain
    base_nits: float = 190.0  # radiance mapped to linear 1.0 at exposure 1 (paper white ~0.7)
    auto_exposure: bool = False
    ae_target: float = 0.18
    psf_sigma: float = 0.6
    defocus_sigma: float = 0.0
    motion_px: float = 0.0
    motion_angle: float = 0.0
    vignetting: float = 1.0  # strength of cos^3 falloff (0..1)
    shot_noise: float = 0.0012
    read_noise: float = 0.0025
    wb_error: tuple = (1.0, 1.0, 1.0)
    jpeg_quality: int = 0  # 0 = raw


@dataclass
class Scene:
    screen: Screen
    boxes: list = field(default_factory=list)
    capsules: list = field(default_factory=list)
    lighting: Lighting = field(default_factory=Lighting)


# ------------------------------------------------------------------ helpers
def _illum(xy: np.ndarray, L: Lighting) -> np.ndarray:
    """Illuminance (lux) at board positions xy (...,2)."""
    a = math.radians(L.gradient_dir)
    c = np.array([308.0, 308.0], np.float32)
    s = ((xy[..., 0] - c[0]) * math.cos(a) + (xy[..., 1] - c[1]) * math.sin(a)) / 308.0
    return (L.lux * (1 + L.gradient * np.clip(s, -1.5, 1.5))).astype(np.float32)


def _shadow(P: np.ndarray, caps: list) -> np.ndarray:
    """Soft vertical shadow factor (1 = lit) at 3D points P (...,3) from capsules above them."""
    f = np.ones(P.shape[:-1], np.float32)
    for c in caps:
        a, b = c.p0[:2].astype(np.float32), c.p1[:2].astype(np.float32)
        ab = b - a
        tt = np.clip(((P[..., :2] - a) @ ab) / max(float(ab @ ab), 1e-6), 0, 1)
        q = a + tt[..., None] * ab
        dist = np.linalg.norm(P[..., :2] - q, axis=-1)
        zc = c.p0[2] + tt * (c.p1[2] - c.p0[2])
        above = zc < P[..., 2] - 5
        soft = np.clip((dist - c.radius * 0.6) / (c.radius * 0.9), 0, 1)
        f *= np.where(above, 0.45 + 0.55 * soft, 1.0).astype(np.float32)
    return f


def _sample_tex(tex: np.ndarray, u: np.ndarray, v: np.ndarray) -> np.ndarray:
    """u, v in [0,1] -> bilinear texel (pixel-centre convention)."""
    h, w = tex.shape[:2]
    mx = (u.ravel() * w - 0.5).astype(np.float32)
    my = (v.ravel() * h - 0.5).astype(np.float32)
    n = len(mx)
    cols = 2048
    rows = (n + cols - 1) // cols
    pad = rows * cols - n
    mx = np.pad(mx, (0, pad)).reshape(rows, cols)
    my = np.pad(my, (0, pad)).reshape(rows, cols)
    out = cv2.remap(tex, mx, my, cv2.INTER_LINEAR, borderMode=cv2.BORDER_REPLICATE)
    return out.reshape(rows * cols, -1)[:n]


# ------------------------------------------------------------------ renderer
class Renderer:
    def __init__(self, intr: Intrinsics, ss: int = 2, grid_step: int = 4):
        self.intr = intr
        self.ss = ss
        self.grid = RayGrid(intr, grid_step)
        self._maps = None
        self._tex_key = None
        self._tex_src = None
        self._tex = None

    def _full_maps(self):
        if self._maps is None:
            W, H, g = self.intr.width, self.intr.height, self.grid
            self._maps = np.meshgrid(np.arange(W, dtype=np.float32) / g.step, np.arange(H, dtype=np.float32) / g.step)
        return self._maps

    # -- screen layer (full frame)
    def _screen_layer(self, scene: Scene, pose: Pose) -> np.ndarray:
        sc, L = scene.screen, scene.lighting
        g = self.grid
        d = rays_from_norm(g.gx, g.gy, pose)  # coarse grid rays
        C = pose.centre.astype(np.float32)
        t = sc.sheet_thickness
        dz = np.maximum(d[..., 2], 1e-6)
        s_top = (-t - C[2]) / dz
        P = C[None, None, :2] + s_top[..., None] * d[..., :2]  # hit on the sheet top
        if t > 0:
            sin_i = np.sqrt(np.clip(d[..., 0] ** 2 + d[..., 1] ** 2, 0, 1))
            sin_r = sin_i / sc.sheet_index
            tan_r = sin_r / np.sqrt(1 - sin_r ** 2)
            hdir = d[..., :2] / np.maximum(sin_i[..., None], 1e-9)
            Q = P + hdir * (t * tan_r)[..., None]
        else:
            Q = P
        # reflections (glare): reflected ray from P toward the ceiling lamps
        refl = np.full(d.shape[:2], L.sheet_reflectance * L.room_luminance, np.float32)
        for lamp in L.lamps:
            lz = lamp.centre[2]
            s2 = (lz - (-t)) / np.minimum(-d[..., 2], -1e-6)  # reflected ray has dz' = -dz
            Rxy = P + s2[..., None] * d[..., :2]
            ex = np.abs(Rxy[..., 0] - lamp.centre[0]) - lamp.size[0] / 2
            ey = np.abs(Rxy[..., 1] - lamp.centre[1]) - lamp.size[1] / 2
            inside = np.clip(0.5 - np.maximum(ex, ey) / 40.0, 0, 1)
            cos_i = d[..., 2]
            fres = L.sheet_reflectance + (1 - L.sheet_reflectance) * (1 - cos_i) ** 5
            refl += (inside * fres * lamp.luminance).astype(np.float32)
        if L.antiglare_blur_mm > 0:
            px_mm = abs(float(C[2])) / self.intr.K[0, 0]
            sig = L.antiglare_blur_mm / px_mm / g.step
            refl = cv2.GaussianBlur(refl, (0, 0), max(sig, 0.5))
        # upsample to full resolution
        mx, my = self._full_maps()
        Qx = cv2.remap(Q[..., 0].astype(np.float32), mx, my, cv2.INTER_LINEAR)
        Qy = cv2.remap(Q[..., 1].astype(np.float32), mx, my, cv2.INTER_LINEAR)
        refl_f = cv2.remap(refl, mx, my, cv2.INTER_LINEAR)
        key = (sc.peak_nits, sc.black_nits)
        if self._tex_src is not sc.texture_srgb or self._tex_key != key:
            self._tex = srgb_to_linear(sc.texture_srgb) * sc.peak_nits + sc.black_nits
            self._tex_key = key
            self._tex_src = sc.texture_srgb  # keeps the source alive: identity check is safe
        tex = self._tex
        u = Qx / sc.pitch_mm - 0.5
        v = Qy / sc.pitch_mm - 0.5
        img = cv2.remap(tex, u, v, cv2.INTER_LINEAR, borderMode=cv2.BORDER_CONSTANT, borderValue=(-1, -1, -1))
        outside = img[..., 0] < 0
        if outside.any():
            lux = _illum(np.stack([Qx, Qy], -1)[outside], L)
            img[outside] = (sc.cabinet_albedo * lux / math.pi)[:, None] * cct_tint(L.cct)[None]
        img += refl_f[..., None]
        return img

    # -- object layer in a ROI
    def _roi_rays(self, x0, y0, x1, y1, pose):
        ss = self.ss
        xs = x0 - 0.5 + (np.arange((x1 - x0) * ss, dtype=np.float32) + 0.5) / ss
        ys = y0 - 0.5 + (np.arange((y1 - y0) * ss, dtype=np.float32) + 0.5) / ss
        X, Y = np.meshgrid(xs, ys)
        xn, yn = self.grid.sample(X, Y)
        return rays_from_norm(xn, yn, pose)

    def _bbox(self, pts3: np.ndarray, pose: Pose, pad=3):
        Pc = (pose.R @ pts3.T).T + pose.t[None]
        if np.any(Pc[:, 2] <= 1):
            return None
        img, _ = cv2.projectPoints(pts3.astype(np.float64), pose.rvec, pose.t, self.intr.K, self.intr.dist)
        img = img.reshape(-1, 2)
        x0 = max(0, int(math.floor(img[:, 0].min())) - pad)
        y0 = max(0, int(math.floor(img[:, 1].min())) - pad)
        x1 = min(self.intr.width, int(math.ceil(img[:, 0].max())) + pad)
        y1 = min(self.intr.height, int(math.ceil(img[:, 1].max())) + pad)
        if x1 <= x0 or y1 <= y0:
            return None
        return x0, y0, x1, y1

    def _hull_points(self, box: Box) -> np.ndarray:
        """Corners plus edge points (distortion bends edges) for the bounding box."""
        c = box.corners()
        pts = [c]
        for i in range(8):
            for j in range(i + 1, 8):
                if bin(i ^ j).count("1") == 1:
                    for w in (0.25, 0.5, 0.75):
                        pts.append(((1 - w) * c[i] + w * c[j])[None])
        return np.concatenate(pts)

    def _composite(self, img, roi, col_ss, alpha_ss):
        x0, y0, x1, y1 = roi
        w, h = x1 - x0, y1 - y0
        col = cv2.resize(col_ss, (w, h), interpolation=cv2.INTER_AREA)
        a = cv2.resize(alpha_ss, (w, h), interpolation=cv2.INTER_AREA)[..., None]
        img[y0:y1, x0:x1] = img[y0:y1, x0:x1] * (1 - a) + col

    def _draw_box(self, img, box: Box, scene: Scene, pose: Pose):
        roi = self._bbox(self._hull_points(box), pose)
        if roi is None:
            return
        D = self._roi_rays(*roi, pose)
        C = pose.centre.astype(np.float32)
        A = box.axes.astype(np.float32)
        o = A @ (C - box.centre.astype(np.float32))
        d = D @ A.T
        with np.errstate(divide="ignore", invalid="ignore"):
            inv = 1.0 / np.where(np.abs(d) < 1e-9, 1e-9, d)
            t1 = (-box.half[None, None].astype(np.float32) - o[None, None]) * inv
            t2 = (box.half[None, None].astype(np.float32) - o[None, None]) * inv
        tmin = np.minimum(t1, t2)
        tmax = np.maximum(t1, t2)
        tn = tmin.max(axis=-1)
        tf = tmax.min(axis=-1)
        hit = (tf >= tn) & (tn > 0)
        if not hit.any():
            return
        axis = tmin.argmax(axis=-1)
        p_loc = o[None, None] + tn[..., None] * d
        P = C[None, None] + tn[..., None] * D
        col = np.zeros(D.shape[:2] + (3,), np.float32)
        normals_z = np.zeros(D.shape[:2], np.float32)
        tint = cct_tint(scene.lighting.cct)
        for ax in range(3):
            for sg in (-1, 1):
                sel = hit & (axis == ax) & (np.sign(-d[..., ax]) == sg)
                if not sel.any():
                    continue
                face = box.faces.get((ax, sg))
                if face is None:
                    alb = np.broadcast_to(np.array(box.default_albedo, np.float32), (int(sel.sum()), 3))
                else:
                    pu = p_loc[..., face.u_axis][sel]
                    pv = p_loc[..., face.v_axis][sel]
                    u = (face.u_sign * pu / box.half[face.u_axis] + 1) / 2
                    v = (face.v_sign * pv / box.half[face.v_axis] + 1) / 2
                    alb = _sample_tex(face.tex, u.reshape(1, -1), v.reshape(1, -1)).reshape(-1, 3)
                nz = -sg * box.axes[ax][2]  # upward component of the outward normal (z negative = up)
                normals_z[sel] = nz
                col[sel] = alb
        up = np.clip(normals_z, 0, 1)
        L = scene.lighting
        E = _illum(P[..., :2], L) * (up + L.side_factor * (1 - up))
        if scene.capsules:
            E *= _shadow(P, scene.capsules)
        col *= (E / math.pi)[..., None] * tint[None, None]
        col *= hit[..., None]
        self._composite(img, roi, col, hit.astype(np.float32))

    def _draw_capsule(self, img, cap: Capsule, scene: Scene, pose: Pose):
        r = cap.radius
        pts = []
        for w in np.linspace(0, 1, 9):
            p = (1 - w) * cap.p0 + w * cap.p1
            for dx in (-r, r):
                for dy in (-r, r):
                    for dz in (-r, r):
                        pts.append(p + np.array([dx, dy, dz]))
        roi = self._bbox(np.array(pts), pose)
        if roi is None:
            return
        D = self._roi_rays(*roi, pose)
        C = pose.centre.astype(np.float32)
        a = cap.p0.astype(np.float32)
        b = cap.p1.astype(np.float32)
        ab = b - a
        ab_n = ab / np.linalg.norm(ab)
        # ray-segment closest approach
        w0 = C - a
        bb = D @ ab_n
        dd = D @ w0
        ee = float(w0 @ ab_n)
        den = 1 - bb ** 2
        sc = np.where(den > 1e-6, (bb * ee - dd) / np.maximum(den, 1e-6), 0)
        tc = np.clip(np.where(den > 1e-6, (ee - bb * dd) / np.maximum(den, 1e-6), ee), 0, np.linalg.norm(ab))
        sc = ((a[None, None] + tc[..., None] * ab_n) - C) * D
        sc = sc.sum(-1)
        Pr = C + sc[..., None] * D
        Ps = a + tc[..., None] * ab_n
        dist = np.linalg.norm(Pr - Ps, axis=-1)
        hit = (dist < r) & (sc > 0)
        if not hit.any():
            return
        n = Pr - Ps
        n /= np.maximum(np.linalg.norm(n, axis=-1, keepdims=True), 1e-6)
        shade = 0.35 + 0.65 * np.clip(-n[..., 2], 0, 1)
        E = _illum(Pr[..., :2], scene.lighting) * shade
        col = np.array(cap.albedo, np.float32)[None, None] * (E / math.pi)[..., None] * cct_tint(scene.lighting.cct)
        col *= hit[..., None]
        self._composite(img, roi, col, hit.astype(np.float32))

    def radiance(self, scene: Scene, pose: Pose) -> np.ndarray:
        img = self._screen_layer(scene, pose)
        C = pose.centre
        # painter's order: farthest from the nadir first (valid for objects below the camera)
        boxes = sorted(scene.boxes, key=lambda b: -float(np.hypot(b.centre[0] - C[0], b.centre[1] - C[1])
                                                         + 0.01 * b.centre[2]))
        for b in boxes:
            self._draw_box(img, b, scene, pose)
        for c in scene.capsules:
            self._draw_capsule(img, c, scene, pose)
        return img

    def camera(self, rad: np.ndarray, cam: CameraPipe, rng: np.random.Generator) -> np.ndarray:
        img = rad / cam.base_nits
        if cam.vignetting > 0:
            g = self.grid
            r2 = g.gx ** 2 + g.gy ** 2
            vig = (1 / np.sqrt(1 + r2)) ** 3
            vig = 1 - cam.vignetting * (1 - vig)
            vig = cv2.resize(vig.astype(np.float32), (self.intr.width, self.intr.height), interpolation=cv2.INTER_LINEAR)
            img *= vig[..., None]
        sig = math.hypot(cam.psf_sigma, cam.defocus_sigma)
        if sig > 0.05:
            img = cv2.GaussianBlur(img, (0, 0), sig)
        if cam.motion_px > 0.5:
            n = int(math.ceil(cam.motion_px)) | 1
            k = np.zeros((n, n), np.float32)
            c = n // 2
            a = math.radians(cam.motion_angle)
            for s in np.linspace(-cam.motion_px / 2, cam.motion_px / 2, 4 * n):
                x, y = c + s * math.cos(a), c + s * math.sin(a)
                xi, yi = int(round(x)), int(round(y))
                if 0 <= xi < n and 0 <= yi < n:
                    k[yi, xi] += 1
            img = cv2.filter2D(img, -1, k / k.sum())
        expo = cam.exposure
        if cam.auto_exposure:
            small = cv2.resize(img, (192, 108), interpolation=cv2.INTER_AREA)
            mean = float(np.mean(small @ np.array([0.114, 0.587, 0.299], np.float32)))
            expo = cam.ae_target / max(mean, 1e-6)
        img = img * expo
        img *= np.array(cam.wb_error, np.float32)[None, None]
        noise_sd = np.sqrt(np.maximum(img, 0) * cam.shot_noise + cam.read_noise ** 2)
        img = img + rng.standard_normal(img.shape, dtype=np.float32) * noise_sd
        out = linear_to_srgb8(img)
        if cam.jpeg_quality > 0:
            ok, buf = cv2.imencode(".jpg", out, [cv2.IMWRITE_JPEG_QUALITY, int(cam.jpeg_quality)])
            out = cv2.imdecode(buf, cv2.IMREAD_COLOR)
        return out

    def render(self, scene: Scene, pose: Pose, cam: CameraPipe, rng: np.random.Generator) -> np.ndarray:
        return self.camera(self.radiance(scene, pose), cam, rng)
