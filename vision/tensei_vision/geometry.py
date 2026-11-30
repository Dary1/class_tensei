"""Board frame, piece geometry, heading convention and camera math.

Conventions (frozen, docs/design/vision-interface.md section 1):
- Board frame: x right, y down (as the players see the screen), z into the screen.
  Display pixel plane is z = 0, the camera sits at negative z.
- Board pixel (u, v) continuous; x_mm = u * pitch_mm.
- heading_deg: direction the piece FRONT faces, clockwise from -y (top of the board), [0, 360).
  The marker top edge points to the piece BACK.
"""
from __future__ import annotations

import math
from dataclasses import dataclass, field

import cv2
import numpy as np

PITCH_MM = 0.2854  # Sharp PN-HS501
BOARD_PX = 2160
SCREEN_W_PX = 3840
SCREEN_H_PX = 2160
MARKER_MM = 20.0  # black border included (spec 5.4)
FACE_MM = 30.0  # top face of the prism
PIECE_HEIGHT_MM = 100.0
DEFAULT_PIECE_TOP_MM = 104.0  # 100 mm prism + 3 mm cover sheet + 1 mm felt
PIECE_IDS = range(50)


def board_mm(pitch_mm: float = PITCH_MM) -> float:
    return BOARD_PX * pitch_mm


# ---------------------------------------------------------------- heading
def heading_from_front(fx: float, fy: float) -> float:
    """Front unit vector in board coords (y down) -> heading_deg, clockwise from -y."""
    return math.degrees(math.atan2(fx, -fy)) % 360.0


def front_from_heading(heading_deg: float) -> tuple[float, float]:
    h = math.radians(heading_deg)
    return math.sin(h), -math.cos(h)


def heading_from_corners(corners_xy: np.ndarray) -> float:
    """corners in ArUco order (TL, TR, BR, BL of the marker image) in board xy -> heading."""
    c = np.asarray(corners_xy, dtype=np.float64).reshape(4, 2)
    up = (c[0] + c[1]) / 2 - (c[3] + c[2]) / 2  # bottom edge -> top edge = toward the piece BACK
    return heading_from_front(-up[0], -up[1])


def heading_diff(a: float, b: float) -> float:
    return (a - b + 180.0) % 360.0 - 180.0


def marker_corners_board(cx: float, cy: float, heading_deg: float, size_mm: float = MARKER_MM) -> np.ndarray:
    """Board-xy corners (TL, TR, BR, BL in marker image order) of a marker centred at (cx, cy)
    on a piece whose front faces heading_deg."""
    fx, fy = front_from_heading(heading_deg)
    ux, uy = -fx, -fy  # marker up = piece back
    rx, ry = -uy, ux  # marker image right: rotate up by +90 deg clockwise (y down)
    s = size_mm / 2
    c = np.array([cx, cy])
    u = np.array([ux, uy])
    r = np.array([rx, ry])
    return np.array([c - s * r + s * u, c + s * r + s * u, c + s * r - s * u, c - s * r - s * u])


# ---------------------------------------------------------------- camera
@dataclass
class Intrinsics:
    K: np.ndarray
    dist: np.ndarray
    width: int
    height: int

    def to_json(self) -> dict:
        return {"camera_matrix": self.K.tolist(), "dist_coeffs": self.dist.ravel().tolist(),
                "image_size": [self.width, self.height]}

    @staticmethod
    def from_json(d: dict) -> "Intrinsics":
        return Intrinsics(np.array(d["camera_matrix"], dtype=np.float64),
                          np.array(d["dist_coeffs"], dtype=np.float64).ravel(),
                          int(d["image_size"][0]), int(d["image_size"][1]))

    def scaled(self, width: int, height: int) -> "Intrinsics":
        sx, sy = width / self.width, height / self.height
        K = self.K.copy()
        K[0, :] *= sx
        K[1, :] *= sy
        return Intrinsics(K, self.dist.copy(), width, height)


def focal_from_diag_fov(width: int, height: int, diag_fov_deg: float) -> float:
    return math.hypot(width, height) / 2 / math.tan(math.radians(diag_fov_deg) / 2)


def vfov_from_diag(diag_fov_deg: float, aspect=(16, 9)) -> float:
    t = math.tan(math.radians(diag_fov_deg) / 2)
    return 2 * math.degrees(math.atan(t * aspect[1] / math.hypot(*aspect)))


@dataclass
class Pose:
    """Board -> camera: X_cam = R @ X_board + t."""
    R: np.ndarray
    t: np.ndarray

    @property
    def rvec(self) -> np.ndarray:
        return cv2.Rodrigues(self.R)[0].ravel()

    @property
    def centre(self) -> np.ndarray:
        return (-self.R.T @ self.t.reshape(3)).ravel()

    @staticmethod
    def from_rt(rvec, tvec) -> "Pose":
        return Pose(cv2.Rodrigues(np.asarray(rvec, dtype=np.float64).reshape(3, 1))[0],
                    np.asarray(tvec, dtype=np.float64).reshape(3))

    @staticmethod
    def looking_down(centre_xyz, yaw_deg=0.0, tilt_x_deg=0.0, tilt_y_deg=0.0, roll_deg=0.0) -> "Pose":
        """Camera at centre_xyz (board frame, z<0) looking along +z (into the screen).
        yaw: rotation of the image about the optical axis (0 = image x along board x).
        tilt_x/tilt_y: small rotations about the board x / y axes; roll is an extra rotation
        about the optical axis applied after the tilt (for mounting error)."""
        def rz(a):
            a = math.radians(a)
            return np.array([[math.cos(a), -math.sin(a), 0], [math.sin(a), math.cos(a), 0], [0, 0, 1]])

        def rx(a):
            a = math.radians(a)
            return np.array([[1, 0, 0], [0, math.cos(a), -math.sin(a)], [0, math.sin(a), math.cos(a)]])

        def ry(a):
            a = math.radians(a)
            return np.array([[math.cos(a), 0, math.sin(a)], [0, 1, 0], [-math.sin(a), 0, math.cos(a)]])

        # camera axes expressed in the board frame (columns): start aligned with the board.
        Rcb = ry(tilt_y_deg) @ rx(tilt_x_deg) @ rz(yaw_deg) @ rz(roll_deg)
        R = Rcb.T
        C = np.asarray(centre_xyz, dtype=np.float64)
        return Pose(R, -R @ C)

    def describe(self) -> dict:
        """height, tilt (angle between optical axis and board normal), roll/yaw (degrees)."""
        C = self.centre
        z_axis_board = self.R.T @ np.array([0, 0, 1.0])  # optical axis in board frame
        tilt = math.degrees(math.acos(max(-1, min(1, z_axis_board[2]))))
        x_axis_board = self.R.T @ np.array([1.0, 0, 0])
        yaw = math.degrees(math.atan2(x_axis_board[1], x_axis_board[0]))
        # roll: rotation about the optical axis relative to the nearest multiple of 90 deg
        roll = (yaw + 45) % 90 - 45
        return {"position_mm": [round(float(v), 2) for v in C], "height_mm": round(float(-C[2]), 2),
                "tilt_deg": round(tilt, 3), "roll_deg": round(roll, 3), "yaw_deg": round(yaw % 360, 3)}


def project(points_board: np.ndarray, pose: Pose, intr: Intrinsics) -> np.ndarray:
    pts = np.asarray(points_board, dtype=np.float64).reshape(-1, 1, 3)
    img, _ = cv2.projectPoints(pts, pose.rvec, pose.t, intr.K, intr.dist)
    return img.reshape(-1, 2)


def undistort_normalized(points_img: np.ndarray, intr: Intrinsics) -> np.ndarray:
    return undistort_px(points_img, intr.K, intr.dist)


UNDISTORT_CRIT = (cv2.TERM_CRITERIA_COUNT | cv2.TERM_CRITERIA_EPS, 100, 1e-12)


def undistort_px(points_img, K, dist) -> np.ndarray:
    """Pixel -> normalized undistorted coords, iterated to convergence (OpenCV's default of 5
    fixed iterations leaves visible errors in the corners of wide-angle lenses)."""
    pts = np.asarray(points_img, dtype=np.float64).reshape(-1, 1, 2)
    if hasattr(cv2, "undistortPointsIter"):
        und = cv2.undistortPointsIter(pts, K, dist, None, None, UNDISTORT_CRIT)
    else:
        und = cv2.undistortPoints(pts, K, dist, criteria=UNDISTORT_CRIT)
    return und.reshape(-1, 2)


def rays_board(points_img: np.ndarray, pose: Pose, intr: Intrinsics) -> tuple[np.ndarray, np.ndarray]:
    """Image points -> (camera centre in board frame, unit ray directions in board frame)."""
    n = undistort_normalized(points_img, intr)
    d_cam = np.column_stack([n, np.ones(len(n))])
    d = (pose.R.T @ d_cam.T).T
    d /= np.linalg.norm(d, axis=1, keepdims=True)
    return pose.centre, d


def intersect_z(points_img: np.ndarray, pose: Pose, intr: Intrinsics, z: float) -> np.ndarray:
    C, d = rays_board(points_img, pose, intr)
    s = (z - C[2]) / d[:, 2]
    return C[None, :2] + s[:, None] * d[:, :2]


# ---------------------------------------------------------------- cover sheet refraction
def apparent_points(Q: np.ndarray, C: np.ndarray, thickness_mm: float, n: float) -> np.ndarray:
    """Points Q on the display plane (z=0) seen through a flat sheet of given thickness on top
    (occupying -t <= z <= 0) from camera centre C: returns the exit points on z=-t, i.e. where an
    unrefracted pinhole model must place them. Exact Snell solution (bisection)."""
    Q = np.asarray(Q, dtype=np.float64).reshape(-1, 3)
    if thickness_mm <= 0:
        return Q.copy()
    t = thickness_mm
    Hc = -C[2]
    v = C[None, :2] - Q[:, :2]
    D = np.linalg.norm(v, axis=1)
    lo = np.zeros_like(D)
    hi = np.full_like(D, math.pi / 2 - 1e-9)
    for _ in range(60):
        th = (lo + hi) / 2  # incidence angle in air
        sr = np.sin(th) / n
        tr = sr / np.sqrt(1 - sr * sr)
        f = t * tr + (Hc - t) * np.tan(th) - D
        hi = np.where(f > 0, th, hi)
        lo = np.where(f > 0, lo, th)
    th = (lo + hi) / 2
    sr = np.sin(th) / n
    tr = sr / np.sqrt(1 - sr * sr)
    step = t * tr
    with np.errstate(invalid="ignore", divide="ignore"):
        u = np.where(D[:, None] > 1e-9, v / np.maximum(D[:, None], 1e-12), 0.0)
    P = np.column_stack([Q[:, :2] + u * step[:, None], np.full(len(Q), -t)])
    return P


def refract_ray_to_plane(C: np.ndarray, d: np.ndarray, thickness_mm: float, n: float) -> np.ndarray:
    """Rays from C with unit directions d (N,3) through the sheet: returns hit xy on z=0."""
    d = np.asarray(d, dtype=np.float64).reshape(-1, 3)
    if thickness_mm <= 0:
        s = (0 - C[2]) / d[:, 2]
        return C[None, :2] + s[:, None] * d[:, :2]
    t = thickness_mm
    s = (-t - C[2]) / d[:, 2]
    P = C[None, :2] + s[:, None] * d[:, :2]
    sin_i = np.sqrt(np.clip(d[:, 0] ** 2 + d[:, 1] ** 2, 0, 1))
    sin_r = sin_i / n
    tan_r = sin_r / np.sqrt(1 - sin_r ** 2)
    with np.errstate(invalid="ignore", divide="ignore"):
        hdir = np.where(sin_i[:, None] > 1e-12, d[:, :2] / np.maximum(sin_i[:, None], 1e-12), 0.0)
    return P + hdir * (t * tan_r)[:, None]


@dataclass
class Geometry:
    pitch_mm: float = PITCH_MM
    piece_top_mm: float = DEFAULT_PIECE_TOP_MM
    sheet_thickness_mm: float = 0.0
    sheet_index: float = 1.5
    camera_height_mm: float = 650.0  # nominal, used only by the scale_centre approximation
    marker_mm: float = MARKER_MM

    def to_json(self) -> dict:
        return {"pitch_mm": self.pitch_mm, "piece_top_mm": self.piece_top_mm,
                "cover_sheet": {"thickness_mm": self.sheet_thickness_mm, "refractive_index": self.sheet_index},
                "camera_height_mm": self.camera_height_mm, "marker_mm": self.marker_mm}

    @staticmethod
    def from_json(d: dict) -> "Geometry":
        g = Geometry()
        g.pitch_mm = float(d.get("pitch_mm", g.pitch_mm))
        g.piece_top_mm = float(d.get("piece_top_mm", g.piece_top_mm))
        cs = d.get("cover_sheet", {}) or {}
        g.sheet_thickness_mm = float(cs.get("thickness_mm", g.sheet_thickness_mm))
        g.sheet_index = float(cs.get("refractive_index", g.sheet_index))
        g.camera_height_mm = float(d.get("camera_height_mm", g.camera_height_mm))
        g.marker_mm = float(d.get("marker_mm", g.marker_mm))
        return g
