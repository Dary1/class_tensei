"""Simulation scenarios: hardware variants, disturbances and adversarial cases."""
from __future__ import annotations

import math
from dataclasses import dataclass, field, replace

import numpy as np

from ..geometry import BOARD_PX, FACE_MM, PITCH_MM, Intrinsics, Pose, focal_from_diag_fov
from .render import CameraPipe, Lamp, Lighting, Scene, Screen
from .scene import PieceGT, arm, piece_box, screen_texture

BOARD_MM = BOARD_PX * PITCH_MM
FELT_MM = 1.0


@dataclass
class CameraSpec:
    name: str
    width: int
    height: int
    diag_fov: float
    dist: tuple
    jpeg_quality: int = 92  # UVC 4K cameras stream MJPG
    auto_exposure: bool = False
    rec_height: float = 680.0  # recommended height (full edge coverage incl. parallax)
    spec_height: float = 620.0  # height from spec 5.5

    def intrinsics(self) -> Intrinsics:
        """The lens really covers `diag_fov` across the image diagonal *including* its distortion
        (a datasheet "95 deg" is the true field): f is solved so that the image corner maps to
        a ray at diag_fov/2."""
        k1, k2, p1, p2, k3 = self.dist
        t = math.tan(math.radians(self.diag_fov) / 2)
        r2 = t * t
        rd = t * (1 + k1 * r2 + k2 * r2 * r2 + k3 * r2 ** 3)
        f = math.hypot(self.width, self.height) / 2 / rd
        K = np.array([[f, 0, self.width / 2 - 0.5 + 3.1], [0, f * 1.0003, self.height / 2 - 0.5 - 2.4], [0, 0, 1]])
        return Intrinsics(K, np.array(self.dist, float), self.width, self.height)


CAMERAS = {
    # IMX678-class 4K module, 95 deg diagonal M12 lens with strong barrel distortion
    "cam95": CameraSpec("cam95", 3840, 2160, 95.0, (-0.18, 0.05, 0.0004, -0.0003, -0.004), rec_height=780.0, spec_height=620.0),
    "cam88": CameraSpec("cam88", 3840, 2160, 88.0, (-0.12, 0.03, 0.0003, 0.0002, -0.002), rec_height=840.0, spec_height=700.0),
    # smartphone (prototype, spec 1.7): 1080p stream, already lens-corrected, auto exposure, compressed
    "phone": CameraSpec("phone", 1920, 1080, 78.0, (0.02, -0.03, 0.0, 0.0, 0.0), jpeg_quality=70,
                        auto_exposure=True, rec_height=940.0, spec_height=940.0),
}


@dataclass
class Scenario:
    name: str
    title_ja: str
    camera: str = "cam95"
    height: float | None = None  # None -> recommended
    offset_xy: tuple = (0.0, 0.0)  # mounting offset of the camera (mm)
    tilt: tuple = (0.0, 0.0)  # deg about board x / y
    yaw: float = 0.0  # image orientation (deg); 90 = image long side along board y
    n_pieces: int = 25
    placement: str = "random"  # random | touching | edges | rotations | edge_strip
    edge_margin: float = 2.0
    lux: float = 500.0
    cct: float = 5000.0
    lamps: list = field(default_factory=list)
    sheet_t: float = 3.0  # true cover sheet thickness
    sheet_n: float = 1.5
    sheet_t_cfg: float | None = None  # configured thickness (None -> correct)
    screen_mode: str = "scan"
    peak_nits: float = 350.0
    ev: float = 0.0  # exposure error (stops)
    auto_exposure: bool | None = None
    defocus: float = 0.0
    motion_px: float = 0.0
    vibration_deg: float = 0.02  # per-frame camera rotation jitter (1 sigma)
    vibration_mm: float = 0.05
    hands_frac: float = 0.0  # fraction of frames with arms over the board
    toppled: int = 0
    missing: int = 0
    foreign: int = 0  # extra DICT_4X4_50 ids not in the expected set
    foreign_other_dict: int = 0  # markers from other dictionaries (must be ignored)
    duplicate: int = 0
    moved: bool = False
    frames: int = 8
    expect: str = "ok"  # ok | MISSING_PIECES | UNEXPECTED_PIECES | PIECE_NOT_UPRIGHT | DUPLICATE_ID | BOARD_NOT_FOUND | any_error
    glue_sigma_mm: float = 0.3
    glue_sigma_deg: float = 0.7
    accuracy: bool = True  # include in the accuracy statistics
    ci: bool = True  # part of the default CI subset
    notes: str = ""


def _scenarios() -> list[Scenario]:
    S = Scenario
    big_lamp = [Lamp((308.0, 650.0, -1500.0), (1200.0, 300.0), 6000.0)]
    return [
        S("nominal_95", "標準（95°レンズ・推奨高さ）"),
        S("nominal_88", "標準（88°レンズ・推奨高さ）", camera="cam88"),
        S("nominal_95_yaw90", "カメラを90°回して設置", yaw=90.0, ci=False),
        S("rotations", "駒の向き 0〜359°（全方位）", placement="rotations", n_pieces=24),
        S("touching", "駒どうしが接触（密集）", placement="touching", n_pieces=25),
        S("edges_corners", "盤の端と角に駒（推奨高さ）", placement="edges", n_pieces=24),
        S("spec_height_95_edges", "仕様の高さ 62cm（95°）で端に駒", height=620.0, placement="edges", n_pieces=24,
          expect="any_error", accuracy=False, notes="parallax pushes edge markers out of the frame"),
        S("spec_height_88_edges", "仕様の高さ 70cm（88°）で端に駒", camera="cam88", height=700.0, placement="edges",
          n_pieces=24, expect="any_error", accuracy=False, ci=False),
        S("spec_height_95_buildable", "仕様の高さ 62cm（95°）・外周1マスを除く盤面", height=620.0, placement="edges",
          edge_margin=36.0, n_pieces=24, expect="any", accuracy=False,
          notes="pieces on the boundary of the buildable area (centre 36 mm from the edge)"),
        S("crowded_30", "30個（予備含む）", n_pieces=30, ci=False),
        S("mount_error", "設置誤差（設置確認後の許容内：1cmずれ・0.5°傾き）", offset_xy=(10.0, -8.0), tilt=(0.5, -0.4), yaw=1.5,
          edge_margin=5.0),
        S("mount_error_medium", "設置誤差（1.5cmずれ・1.5°傾き）", offset_xy=(15.0, -12.0), tilt=(1.2, -0.9), yaw=1.5,
          expect="any", ci=False, notes="pieces within ~44 mm of an edge may leave the frame (coverage table, contract §6)"),
        S("mount_error_large", "大きな設置誤差（3cmずれ・3°傾き）", offset_xy=(30.0, -25.0), tilt=(2.5, -1.8), yaw=1.5,
          expect="any", notes="edge pieces on the side the camera leans away from leave the frame; mount check flags it"),
        S("low_light", "暗い教室（150lx・3000K）", lux=150.0, cct=3000.0),
        S("bright_light", "明るい教室（1500lx・6500K）", lux=1500.0, cct=6500.0, ci=False),
        S("glare", "天井照明の映り込み（保護板）", lamps=big_lamp),
        S("exposure_under", "露出 -1.5段", ev=-1.5, ci=False),
        S("exposure_over", "露出 +1段", ev=1.0),
        S("defocus", "ピンぼけ（σ=1.6px）", defocus=1.6),
        S("defocus_strong", "強いピンぼけ（σ=3px）", defocus=3.0, ci=False, expect="any"),
        S("motion_blur", "振動によるブレ（6px）", motion_px=6.0),
        S("vibration", "フレーム間の揺れ（0.3°）", vibration_deg=0.3, vibration_mm=1.0),
        S("hands", "手や腕が駒を隠す（6割のフレーム）", hands_frac=0.6, frames=10),
        S("hands_all_frames", "全フレームで手が残る", hands_frac=1.0, frames=8, expect="any", accuracy=False, ci=False),
        S("toppled", "倒れた駒が1個", toppled=1, expect="PIECE_NOT_UPRIGHT", accuracy=False),
        S("toppled_two", "倒れた駒が2個（88°レンズ）", camera="cam88", toppled=2, expect="PIECE_NOT_UPRIGHT", accuracy=False,
          ci=False),
        S("toppled_hands", "倒れた駒＋手が通る", toppled=1, hands_frac=0.5, frames=10, expect="PIECE_NOT_UPRIGHT",
          accuracy=False, ci=False),
        S("toppled_phone", "倒れた駒（スマホ1080p）", camera="phone", toppled=1, expect="PIECE_NOT_UPRIGHT",
          accuracy=False, ci=False),
        S("missing", "駒が1個足りない", missing=1, expect="MISSING_PIECES", accuracy=False),
        S("foreign", "期待外のIDと別辞書のマーカー", foreign=1, foreign_other_dict=2, expect="UNEXPECTED_PIECES", accuracy=False),
        S("other_dict_only", "別辞書のマーカーだけ混入", foreign_other_dict=3),
        S("duplicate", "同じIDの駒が2個", duplicate=1, expect="DUPLICATE_ID", accuracy=False),
        S("moved_during_scan", "スキャン中に駒を動かす", moved=True, frames=10),
        S("sheet_unmodelled", "保護板5mm（設定は0mm）", sheet_t=5.0, sheet_n=1.49, sheet_t_cfg=0.0, ci=False),
        S("bright_board_locked", "明るいゲーム画面のまま（最大輝度・露出固定）", screen_mode="bright", peak_nits=700.0, expect="any"),
        S("bright_board_auto", "明るいゲーム画面のまま（最大輝度・自動露出）", screen_mode="bright", peak_nits=700.0,
          auto_exposure=True, expect="any"),
        S("bright_board_phone", "明るいゲーム画面のまま（スマホ・自動露出）", camera="phone", screen_mode="bright", peak_nits=700.0,
          expect="any"),
        S("dark_no_fiducials", "基準マーカーなし（Unity未切替）", screen_mode="dark", expect="BOARD_NOT_FOUND", accuracy=False),
        S("phone_1080p", "スマホ1080p（自動露出・圧縮）", camera="phone"),
        S("phone_1080p_low_light", "スマホ1080p・暗い教室", camera="phone", lux=150.0, cct=3000.0, ci=False, expect="any"),
    ] + _height_study()


HEIGHT_STUDY_MM = (620.0, 660.0, 700.0, 800.0)


def _height_study() -> list[Scenario]:
    """Edge visibility per camera height and lens: pieces touching the edge (centre 15 mm from it) and on the
    boundary of the buildable area (centre 36 mm, inside the 1-square keep-out ring)."""
    out = []
    for cam, lens in (("cam95", "95"), ("cam88", "88")):
        for h in HEIGHT_STUDY_MM:
            for kind, margin, label in (("edge", 0.0, "端に接する駒"), ("ring", 36.0, "外周1マスの内側の駒")):
                out.append(Scenario(f"height_{int(h / 10)}_{lens}_{kind}", f"高さ{h / 10:.0f}cm・{lens}°レンズ・{label}",
                                    camera=cam, height=h, placement="edges", edge_margin=margin, n_pieces=24,
                                    expect="any", accuracy=False, ci=False, notes="camera-height study"))
    return out


SCENARIOS = {s.name: s for s in _scenarios()}


# ------------------------------------------------------------------ placement
def _random_placement(rng, n, margin, min_dist=43.0, lo=None, hi=None, existing=()):
    lo = FACE_MM * 0.75 + margin if lo is None else lo
    hi = BOARD_MM - lo if hi is None else hi
    pts = []
    taken = [np.asarray(e, float) for e in existing]
    tries = 0
    while len(pts) < n and tries < 20000:
        tries += 1
        p = rng.uniform(lo, hi, 2)
        if all(np.hypot(*(p - q)) >= min_dist for q in pts + taken):
            pts.append(p)
    return pts


def place(sc: Scenario, rng: np.random.Generator) -> list[tuple[float, float, float]]:
    n = sc.n_pieces + sc.duplicate
    if sc.placement in ("random", "rotations"):
        pts = _random_placement(rng, n, sc.edge_margin)
        hd = rng.uniform(0, 360, len(pts)) if sc.placement == "random" else np.linspace(0, 360, len(pts), endpoint=False) + 7.3
        return [(float(p[0]), float(p[1]), float(h)) for p, h in zip(pts, hd)]
    if sc.placement == "touching":
        out = []
        gap = 0.4
        pitch = FACE_MM + gap
        cols = 5
        ox, oy = rng.uniform(120, 220, 2)
        for k in range(n):
            r, c = divmod(k, cols)
            out.append((ox + c * pitch, oy + r * pitch, float(rng.choice([0.0, 90.0, 180.0, 270.0]) + rng.uniform(-0.5, 0.5))))
        return out
    if sc.placement == "edges":
        e = FACE_MM / 2 + 1.0 if sc.edge_margin <= 2.0 else sc.edge_margin
        b = BOARD_MM
        ring = []
        k_per = max(1, n // 4)
        for i in range(k_per):
            a = e + (b - 2 * e) * (i + 0.5) / k_per
            ring += [(a, e), (b - e, a), (b - a, b - e), (e, b - a)]
        ring = ring[:n]
        out = []
        for x, y in ring:
            out.append((float(x), float(y), float(rng.choice([0.0, 90.0, 180.0, 270.0]))))
        # the 4 corners exactly
        corners = [(e, e), (b - e, e), (b - e, b - e), (e, b - e)]
        for j, (x, y) in enumerate(corners):
            if j < len(out):
                out[j] = (x, y, out[j][2])
        return out
    raise ValueError(sc.placement)


# ------------------------------------------------------------------ build a scan
@dataclass
class ScanSetup:
    scenario: Scenario
    seed: int
    cam: CameraSpec
    intr_true: Intrinsics
    pose0: Pose
    pieces: list  # PieceGT incl. non-present
    expected_ids: list
    base_z: float
    screen: Screen
    lighting: Lighting
    pipe: CameraPipe
    other_dict_markers: list


def build(sc: Scenario, seed: int) -> ScanSetup:
    rng = np.random.default_rng(seed * 1009 + sum(map(ord, sc.name)))
    cam = CAMERAS[sc.camera]
    intr = cam.intrinsics()
    H = sc.height if sc.height is not None else cam.rec_height
    c = BOARD_MM / 2
    jitter = rng.normal(0, 3.0, 2)  # residual installation offset
    pose0 = Pose.looking_down((c + sc.offset_xy[0] + jitter[0], c + sc.offset_xy[1] + jitter[1], -H),
                              yaw_deg=sc.yaw + rng.normal(0, 0.3), tilt_x_deg=sc.tilt[0] + rng.normal(0, 0.3),
                              tilt_y_deg=sc.tilt[1] + rng.normal(0, 0.3))
    places = place(sc, rng)
    ids = [int(i) for i in rng.permutation(50)]
    n = sc.n_pieces
    pieces = []
    for k, (x, y, h) in enumerate(places[:n]):
        pieces.append(PieceGT(ids[k], x, y, h, marker_dx=float(rng.normal(0, sc.glue_sigma_mm)),
                              marker_dy=float(rng.normal(0, sc.glue_sigma_mm)),
                              marker_rot=float(rng.normal(0, sc.glue_sigma_deg))))
    expected = sorted(p.id for p in pieces)
    for k in range(sc.duplicate):
        x, y, h = places[n + k]
        pieces.append(PieceGT(pieces[k].id, x, y, h))
    for k in range(sc.toppled):
        pieces[-1 - k].upright = False
    for k in range(sc.missing):
        pieces[k].present = False  # still expected
    spare = [i for i in ids if i not in expected]
    # extra markers never overlap the real pieces (an overlapping prism would hide a real piece)
    extra_pts = _random_placement(rng, sc.foreign + sc.foreign_other_dict, sc.edge_margin + 20,
                                  existing=[(x, y) for x, y, _ in places])
    other = []
    for k in range(sc.foreign):
        x, y = extra_pts[k]
        pieces.append(PieceGT(spare[k], float(x), float(y), float(rng.uniform(0, 360))))
    import cv2
    for k in range(sc.foreign_other_dict):
        x, y = extra_pts[sc.foreign + k]
        d = [cv2.aruco.DICT_5X5_50, cv2.aruco.DICT_6X6_50, cv2.aruco.DICT_ARUCO_ORIGINAL][k % 3]
        other.append((PieceGT(int(rng.integers(0, 50)), float(x), float(y), float(rng.uniform(0, 360))), d))
    base_z = sc.sheet_t + FELT_MM
    lighting = Lighting(lux=sc.lux, cct=sc.cct, lamps=list(sc.lamps), gradient_dir=float(rng.uniform(0, 360)))
    screen = Screen(screen_texture(sc.screen_mode), peak_nits=sc.peak_nits, sheet_thickness=sc.sheet_t, sheet_index=sc.sheet_n)
    ae = cam.auto_exposure if sc.auto_exposure is None else sc.auto_exposure
    pipe = CameraPipe(exposure=2 ** sc.ev, auto_exposure=ae, defocus_sigma=sc.defocus, motion_px=sc.motion_px,
                      motion_angle=float(rng.uniform(0, 180)), jpeg_quality=cam.jpeg_quality,
                      psf_sigma=0.6 if cam.width > 2000 else 0.5)
    if sc.lux < 300:  # locked exposure set at installation; dim room -> darker image, noisier
        pipe.shot_noise *= 1.5
    return ScanSetup(sc, seed, cam, intr, pose0, pieces, expected, base_z, screen, lighting, pipe, other)


def frame_scene(st: ScanSetup, k: int, rng: np.random.Generator) -> tuple[Scene, Pose, list]:
    """Scene and true camera pose for frame k; returns also the GT list valid for that frame."""
    sc = st.scenario
    boxes = []
    gts = []
    for i, p in enumerate(st.pieces):
        if not p.present:
            continue
        q = p
        if sc.moved and i == 0 and k >= st.scenario.frames // 2:
            q = replace(p, x=p.x + 40.0, y=p.y + 10.0, heading=(p.heading + 30) % 360)
        boxes.append(piece_box(q, st.base_z))
        gts.append(q)
    for p, d in st.other_dict_markers:
        boxes.append(piece_box(p, st.base_z, dict_id=d))
    caps = []
    if sc.hands_frac > 0 and rng.random() < sc.hands_frac:
        for _ in range(int(rng.integers(1, 3))):
            target = st.pieces[int(rng.integers(0, len(st.pieces)))]
            hx, hy = target.x + rng.normal(0, 15), target.y + rng.normal(0, 15)
            side = ["bottom", "top", "left", "right"][int(rng.integers(0, 4))]
            caps += arm((hx, hy), -(st.base_z + 100 + rng.uniform(25, 120)), side, BOARD_MM, rng)
    # camera vibration
    C = st.pose0.centre + rng.normal(0, sc.vibration_mm, 3)
    dR = cv2_rot(rng.normal(0, sc.vibration_deg, 3))
    R = dR @ st.pose0.R
    pose = Pose(R, -R @ C)
    return Scene(st.screen, boxes, caps, st.lighting), pose, gts


def cv2_rot(deg3) -> np.ndarray:
    import cv2
    return cv2.Rodrigues(np.radians(np.asarray(deg3, float)).reshape(3, 1))[0]
