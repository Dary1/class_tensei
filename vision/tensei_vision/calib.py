"""Lens calibration (ChArUco: printed A4 target + full-screen target) and the mounting check."""
from __future__ import annotations

import json
import math
from dataclasses import dataclass
from pathlib import Path

import cv2
import numpy as np

from . import fiducials as F
from .geometry import (BOARD_PX, FACE_MM, Geometry, Intrinsics, Pose, apparent_points, project,
                       SCREEN_H_PX, SCREEN_W_PX)

CALIB_DICT = cv2.aruco.DICT_5X5_1000

# printed A4 target: 7 x 10 squares of 27 mm, markers 20 mm (fits 210 x 297 with 10 mm margins)
A4_SQUARES = (7, 10)
A4_SQUARE_MM = 27.0
A4_MARKER_MM = 20.0
# full-screen target shown on the cabinet display: 40 x 22 squares of 96 px, markers 72 px
SCREEN_SQUARES = (40, 22)
SCREEN_SQUARE_PX = 96
SCREEN_MARKER_PX = 72
SCREEN_OFFSET_PX = (0, (SCREEN_H_PX - SCREEN_SQUARES[1] * SCREEN_SQUARE_PX) // 2)


def a4_board() -> cv2.aruco.CharucoBoard:
    return cv2.aruco.CharucoBoard(A4_SQUARES, A4_SQUARE_MM, A4_MARKER_MM, cv2.aruco.getPredefinedDictionary(CALIB_DICT))


def screen_board(pitch_mm: float) -> cv2.aruco.CharucoBoard:
    return cv2.aruco.CharucoBoard(SCREEN_SQUARES, SCREEN_SQUARE_PX * pitch_mm, SCREEN_MARKER_PX * pitch_mm,
                                  cv2.aruco.getPredefinedDictionary(CALIB_DICT))


def a4_board_image(px_per_mm: float = 12.0) -> np.ndarray:
    b = a4_board()
    w = int(round(A4_SQUARES[0] * A4_SQUARE_MM * px_per_mm))
    h = int(round(A4_SQUARES[1] * A4_SQUARE_MM * px_per_mm))
    return b.generateImage((w, h), marginSize=0, borderBits=1)


def screen_target_image() -> np.ndarray:
    """3840x2160 grey image to show full-screen during calibration (pixel exact)."""
    b = screen_board(1.0)
    w, h = SCREEN_SQUARES[0] * SCREEN_SQUARE_PX, SCREEN_SQUARES[1] * SCREEN_SQUARE_PX
    img = b.generateImage((w, h), marginSize=0, borderBits=1)
    out = np.full((SCREEN_H_PX, SCREEN_W_PX), 255, np.uint8)
    ox, oy = SCREEN_OFFSET_PX
    out[oy:oy + h, ox:ox + w] = img
    return out


@dataclass
class View:
    kind: str  # "a4" | "screen"
    obj: np.ndarray  # (N,3) mm; screen views: board frame (z=0) incl. offset
    img: np.ndarray  # (N,2)


def detect_view(gray: np.ndarray, kind: str, pitch_mm: float, min_corners: int = 12) -> View | None:
    board = a4_board() if kind == "a4" else screen_board(pitch_mm)
    det = cv2.aruco.CharucoDetector(board)
    if gray.ndim == 3:
        gray = cv2.cvtColor(gray, cv2.COLOR_BGR2GRAY)
    cc, ci, _, _ = det.detectBoard(gray)
    if ci is None or len(ci) < min_corners:
        return None
    obj = board.getChessboardCorners()[ci.ravel()].astype(np.float64)
    if kind == "screen":
        obj[:, 0] += SCREEN_OFFSET_PX[0] * pitch_mm
        obj[:, 1] += SCREEN_OFFSET_PX[1] * pitch_mm
    return View(kind, obj, cc.reshape(-1, 2).astype(np.float64))


def calibrate(views: list[View], size: tuple[int, int], geo: Geometry) -> tuple[Intrinsics, dict]:
    """Zhang calibration over all views (5-parameter OpenCV model). Screen views are refined
    in a second pass with the cover-sheet refraction applied to their object points."""
    if len(views) < 3:
        raise ValueError("need at least 3 views")
    w, h = size
    f0 = 0.5 * math.hypot(w, h) / math.tan(math.radians(45))
    K0 = np.array([[f0, 0, w / 2], [0, f0, h / 2], [0, 0, 1]], np.float64)
    objs = [v.obj.astype(np.float32) for v in views]
    imgs = [v.img.astype(np.float32).reshape(-1, 1, 2) for v in views]
    # Non-planar object points are not allowed without an intrinsic guess; all views are planar here.
    masks = [np.ones(len(v.obj), bool) for v in views]

    def run(extra_flags, ncoef):
        flags = cv2.CALIB_USE_INTRINSIC_GUESS | extra_flags
        o1 = [o[m] for o, m in zip(objs, masks)]
        i1 = [im[m] for im, m in zip(imgs, masks)]
        rms, K, dist, rvecs, tvecs = cv2.calibrateCamera(o1, i1, (w, h), K0.copy(), np.zeros(ncoef), flags=flags)
        final_objs = o1
        if geo.sheet_thickness_mm > 0 and any(v.kind == "screen" for v in views):
            for _ in range(2):
                objs2 = []
                for v, o, m, rv, tv in zip(views, o1, masks, rvecs, tvecs):
                    if v.kind != "screen":
                        objs2.append(o)
                        continue
                    C = Pose.from_rt(rv, tv).centre
                    objs2.append(apparent_points(v.obj[m], C, geo.sheet_thickness_mm, geo.sheet_index).astype(np.float32))
                rms, K, dist, rvecs, tvecs = cv2.calibrateCamera(objs2, i1, (w, h), K, dist, flags=flags)
                final_objs = objs2
        per_view, resid = [], []
        for o, im, rv, tv in zip(final_objs, i1, rvecs, tvecs):
            p, _ = cv2.projectPoints(o, rv, tv, K, dist)
            e = np.linalg.norm(p.reshape(-1, 2) - im.reshape(-1, 2), axis=1)
            resid.append(e)
            per_view.append(float(np.sqrt(np.mean(e ** 2))))
        return float(rms), K, dist.ravel()[:ncoef].astype(np.float64), per_view, resid

    rms, K, dist, per_view, resid = run(0, 5)
    # robust pass: drop corners that disagree with the fit (glare bands across the target, partly hidden
    # squares) and fit again; found with the Blender validation renders
    dropped = 0
    for k, e in enumerate(resid):
        idx = np.nonzero(masks[k])[0]
        bad = e > max(0.75, 4 * float(np.median(e)))
        if bad.any() and (~bad).sum() >= 8:
            masks[k][idx[bad]] = False
            dropped += int(bad.sum())
    if dropped:
        rms, K, dist, per_view, resid = run(0, 5)
    model = "opencv5"
    tried = {"opencv5": round(rms, 4)}
    # wide lenses that the 5-parameter model cannot follow (seen with the Blender fisheye-polynomial lens):
    # try the rational model and keep it only when it is clearly better and there are enough views
    if rms > 0.35 and len(views) >= 10:
        r8, K8, d8, pv8, _ = run(cv2.CALIB_RATIONAL_MODEL, 8)
        tried["rational8"] = round(r8, 4)
        if r8 < 0.7 * rms:
            rms, K, dist, per_view, model = r8, K8, d8, pv8, "rational8"
    info = {"rms_px": float(rms), "views": len(views), "per_view_rms_px": per_view, "model": model,
            "outlier_corners_dropped": dropped,
            "models_tried": tried, "kinds": [v.kind for v in views], "points": int(sum(len(v.obj) for v in views))}
    return Intrinsics(K, dist, w, h), info


def save_intrinsics(path: Path, intr: Intrinsics, info: dict) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    d = intr.to_json() | {"info": info}
    tmp = path.with_suffix(".tmp")
    tmp.write_text(json.dumps(d, indent=1))
    tmp.replace(path)


def load_intrinsics(path: Path) -> Intrinsics | None:
    if not Path(path).exists():
        return None
    return Intrinsics.from_json(json.loads(Path(path).read_text()))


# ------------------------------------------------------------------ mounting check / coverage
# a marker is readable when the 20 mm marker plus ~2 mm of its white margin is inside the image,
# for ANY heading: a circle of radius 10*sqrt(2) + 2 = 16.2 mm around the piece centre
READ_RADIUS_MM = 16.2


def edge_insets(pose: Pose, intr: Intrinsics, geo: Geometry, margin_px: float = 4.0,
                radius_mm: float = READ_RADIUS_MM, max_inset: float = 200.0, step: float = 0.5) -> dict:
    """Per board edge: the smallest d (mm) such that every piece whose CENTRE is >= d from all board edges
    on that side of the board (side of the square [d, B-d]^2) is fully in the image, for any heading.
    d = 15 means a piece touching the board edge is still read. The overall limit is the max over edges."""
    bm = BOARD_PX * geo.pitch_mm
    zt = -geo.piece_top_mm
    hf = FACE_MM / 2
    ang = np.linspace(0, 2 * np.pi, 16, endpoint=False)
    circ = np.stack([np.cos(ang), np.sin(ang)], 1) * radius_mm
    ds = np.arange(hf, max_inset + step / 2, step)
    t = np.linspace(0, 1, 41)
    out = {}
    for edge in ("top", "bottom", "left", "right"):
        D, T = np.meshgrid(ds, t, indexing="ij")  # (nd, nt)
        A = D + T * (bm - 2 * D)
        if edge == "top":
            X, Y = A, D
        elif edge == "bottom":
            X, Y = A, bm - D
        elif edge == "left":
            X, Y = D, A
        else:
            X, Y = bm - D, A
        P = np.stack([X[..., None] + circ[:, 0], Y[..., None] + circ[:, 1], np.full(X.shape + (len(ang),), zt)], -1)
        flat = P.reshape(-1, 3)
        img = project(flat, pose, intr).reshape(P.shape[:-1] + (2,))
        front = ((pose.R @ flat.T).T[:, 2] + pose.t[2] > 1).reshape(P.shape[:-1])
        ok = ((img[..., 0] >= margin_px) & (img[..., 1] >= margin_px) & (img[..., 0] <= intr.width - 1 - margin_px)
              & (img[..., 1] <= intr.height - 1 - margin_px) & front).all(axis=(-1, -2))  # (nd,)
        bad = np.nonzero(~ok)[0]
        if not len(bad):
            v = float(ds[0])
        elif bad[-1] + 1 >= len(ds):
            v = float("inf")
        else:
            v = float(ds[bad[-1] + 1])
        out[edge] = round(v, 1)
    return out


def _perimeter_visible(pose: Pose, intr: Intrinsics, geo: Geometry, margin_px: float) -> bool:
    return max(edge_insets(pose, intr, geo, margin_px, max_inset=40.0).values()) <= FACE_MM / 2 + 0.5


def coverage_table(lenses: dict, heights, geo: Geometry, tolerance=(15.0, 1.5), yaws=(0.0, 90.0)) -> list[dict]:
    """Minimum piece-centre distance from the board edge that is still read, per lens and camera height,
    for an ideal mount and for the worst mount within +-tolerance (offset mm, tilt deg)."""
    bm = BOARD_PX * geo.pitch_mm
    rows = []
    for name, intr in lenses.items():
        for H in heights:
            for yaw in yaws:
                ideal = edge_insets(Pose.looking_down((bm / 2, bm / 2, -H), yaw_deg=yaw), intr, geo)
                worst = dict(ideal)
                o, tl = tolerance
                for dx, dy, tx, ty in ((o, 0, 0, tl), (-o, 0, 0, -tl), (0, o, -tl, 0), (0, -o, tl, 0)):
                    e = edge_insets(Pose.looking_down((bm / 2 + dx, bm / 2 + dy, -H), yaw_deg=yaw, tilt_x_deg=tx,
                                                      tilt_y_deg=ty), intr, geo)
                    worst = {k: max(worst[k], e[k]) for k in worst}
                c = np.array([[bm / 2 - 10, bm / 2 - 10, -geo.piece_top_mm], [bm / 2 + 10, bm / 2 - 10, -geo.piece_top_mm]])
                pose = Pose.looking_down((bm / 2, bm / 2, -H), yaw_deg=yaw)
                px_c = float(np.linalg.norm(np.diff(project(c, pose, intr), axis=0)))
                cc = np.array([[15, 15, -geo.piece_top_mm], [35, 15, -geo.piece_top_mm]])
                px_corner = float(np.linalg.norm(np.diff(project(cc, pose, intr), axis=0)))
                rows.append({"lens": name, "height_mm": H, "yaw_deg": yaw, "ideal_min_inset_mm": max(ideal.values()),
                             "ideal_by_edge": ideal, "tolerant_min_inset_mm": max(worst.values()),
                             "marker_px_centre": round(px_c, 1), "marker_px_corner": round(px_corner, 1)})
    return rows


def mount_check(pose: Pose, intr: Intrinsics, geo: Geometry, reproj_px: float, fid_ids: list[int],
                paper_dn: float | None = None, fid_white_dn: float | None = None) -> dict:
    """Checks the installation against spec 5.5 and returns Japanese advice for the installer."""
    bm = BOARD_PX * geo.pitch_mm
    desc = pose.describe()
    H = desc["height_mm"]
    C = pose.centre
    advice = []
    ok = True
    # where may a piece stand so that its whole marker is in the image?  sample piece centres
    zt = -geo.piece_top_mm
    half_face = FACE_MM / 2
    margin_px = 4.0
    grid = np.linspace(half_face, bm - half_face, 61)
    worst_inside = {"top": 0.0, "bottom": 0.0, "left": 0.0, "right": 0.0}
    cut_positions = 0
    sizes = []
    for x in grid:
        for y in grid:
            if not (x in (grid[0], grid[-1]) or y in (grid[0], grid[-1]) or (abs(x - bm / 2) < 6 and abs(y - bm / 2) < 6)):
                continue  # only the perimeter (worst case) and the centre
            s = geo.marker_mm / 2
            sq = np.array([[x - s, y - s, zt], [x + s, y - s, zt], [x + s, y + s, zt], [x - s, y + s, zt]])
            img = project(sq, pose, intr)
            side = float(np.mean(np.linalg.norm(np.roll(img, -1, 0) - img, axis=1)))
            sizes.append(side)
            inside = (img[:, 0].min() >= margin_px and img[:, 1].min() >= margin_px and
                      img[:, 0].max() <= intr.width - 1 - margin_px and img[:, 1].max() <= intr.height - 1 - margin_px)
            if not inside:
                cut_positions += 1
    # largest strip along each board edge where pieces are cut off (in mm, piece-centre distance)
    strips = edge_insets(pose, intr, geo, margin_px=margin_px)
    # camera raise needed so that every edge piece is visible (same tilt/offset, moved up along -z)
    raise_mm = None
    if max(strips.values()) > half_face + 0.5:
        for dz in np.arange(5.0, 305.0, 5.0):
            p2 = Pose(pose.R, pose.t - pose.R @ np.array([0, 0, -dz]))
            if _perimeter_visible(p2, intr, geo, margin_px):
                raise_mm = float(dz)
                break
    min_px = float(min(sizes)) if sizes else 0.0
    max_strip = max(strips.values())
    nadir_off = (float(C[0] - bm / 2), float(C[1] - bm / 2))
    if max_strip > half_face + 0.5:
        ok = False
        # height needed (approx.): scale with the worst required inset
        names = {"top": "上辺", "bottom": "下辺", "left": "左辺", "right": "右辺"}
        edges = "・".join(names[k] for k, v in strips.items() if v > half_face + 0.5)
        if raise_mm is not None:
            advice.append(f"盤の{edges}の端に置いた駒のマーカーが映像からはみ出します（端から {max_strip:.0f} mm 以内）。"
                          f"カメラを約 {raise_mm / 10:.1f} cm 上げてください（マーカーの写りは約 {min_px * H / (H + raise_mm):.0f} px になります）。")
        else:
            advice.append(f"盤の{edges}の端に置いた駒のマーカーが映像からはみ出します。画角の広いレンズが必要です。")
    if min_px < 50:
        ok = False
        advice.append(f"マーカーの写りが最小 {min_px:.0f} px です（目安 50 px 以上）。カメラを下げるか、画角の狭いレンズにしてください。")
    tilt = desc["tilt_deg"]
    if tilt > 3.0:
        ok = False
        advice.append(f"カメラが {tilt:.1f}° 傾いています。真下を向くように架台を調整してください（3° 以内）。")
    if math.hypot(*nadir_off) > 30:
        ok = False
        dx, dy = nadir_off
        dirs = []
        if abs(dx) > 15:
            dirs.append(f"{'左' if dx > 0 else '右'}へ {abs(dx) / 10:.1f} cm")
        if abs(dy) > 15:
            dirs.append(f"{'上（盤の上辺側）' if dy > 0 else '下（盤の下辺側）'}へ {abs(dy) / 10:.1f} cm")
        advice.append("カメラが盤の中心の真上からずれています。" + "、".join(dirs) + " 動かしてください。")
    if len(fid_ids) < 8:
        advice.append(f"基準マーカーが {len(fid_ids)}/8 個しか見えていません。盤の上の物をどけて再確認してください。")
        ok = False
    if reproj_px > 1.0:
        ok = False
        advice.append(f"基準マーカーの再投影誤差が {reproj_px:.2f} px と大きいです。レンズのキャリブレーションをやり直してください。")
    if paper_dn is not None and fid_white_dn is not None:
        if fid_white_dn > 250:
            advice.append("画面の基準マーカーの白が飽和しています。FID_WHITE を下げてください。")
        if paper_dn < 120:
            advice.append(f"駒の白い余白が暗く写っています（{paper_dn:.0f}/255）。照明を明るくするか露出を上げてください。")
        if paper_dn > 245:
            advice.append("駒の白い余白が飽和しています。露出を下げてください。")
    if not advice:
        advice.append("設置は仕様の範囲内です。")
    return {"ok": ok, "camera": desc, "nadir_offset_mm": [round(v, 1) for v in nadir_off],
            "edge_min_piece_inset_mm": strips, "cut_perimeter_samples": cut_positions,
            "camera_raise_needed_mm": raise_mm,
            "marker_px_min": round(min_px, 1), "marker_px_max": round(float(max(sizes)) if sizes else 0, 1),
            "fiducials_seen": fid_ids, "reprojection_px": round(reproj_px, 3), "advice": advice}
