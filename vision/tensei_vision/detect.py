"""Per-frame marker detection (pieces: DICT_4X4_50, fiducials: AprilTag 36h11)."""
from __future__ import annotations

import time
from dataclasses import dataclass, field

import cv2
import numpy as np

from .fiducials import FID_IDS, fid_dictionary, piece_dictionary
from .topple import make_thumb


@dataclass
class MarkerObs:
    id: int
    corners: np.ndarray  # (4, 2) image px, ArUco order TL, TR, BR, BL of the marker image


@dataclass
class FrameDetections:
    pieces: list[MarkerObs] = field(default_factory=list)
    fiducials: list[MarkerObs] = field(default_factory=list)
    ms: float = 0.0
    shape: tuple[int, int] = (0, 0)
    t: float = 0.0
    thumb: np.ndarray | None = None  # ~960 px wide grey copy (toppled-piece finder)


def _params(min_perimeter_rate: float, ecr: float) -> cv2.aruco.DetectorParameters:
    p = cv2.aruco.DetectorParameters()
    p.cornerRefinementMethod = cv2.aruco.CORNER_REFINE_SUBPIX
    p.cornerRefinementWinSize = 4
    p.cornerRefinementMaxIterations = 50
    p.cornerRefinementMinAccuracy = 0.01
    p.minMarkerPerimeterRate = min_perimeter_rate
    p.maxMarkerPerimeterRate = 1.0
    p.errorCorrectionRate = ecr
    p.adaptiveThreshWinSizeMin = 5
    p.adaptiveThreshWinSizeMax = 35
    p.adaptiveThreshWinSizeStep = 10
    p.polygonalApproxAccuracyRate = 0.05
    # the 30 mm paper face around a 20 mm marker (and the quiet zone around a fiducial) forms a
    # nested quad 5 mm outside the marker; the default grouping (0.125) merges both and loses the
    # marker. 0.02 keeps them apart (found in test_fiducials, see REQ-0001 log).
    p.minMarkerDistanceRate = 0.02
    # isolated cells (a lone black cell among white ones) shrink under defocus; sampling only the
    # centre of each cell at 8 px/cell keeps them decodable (sim scenario "defocus", REQ-0001 log)
    p.perspectiveRemovePixelPerCell = 8
    p.perspectiveRemoveIgnoredMarginPerCell = 0.3
    return p


class Detector:
    """Detects piece markers and screen fiducials in one grey frame.

    detect_scale < 1 runs the quad search on a downscaled copy and refines the corners on the
    full-resolution image (sub-pixel), which keeps 4K processing within a few frames/s."""

    def __init__(self, detect_scale: float = 1.0, piece_ecr: float = 0.35, fid_scale: float = 0.5):
        self.detect_scale = detect_scale
        self.fid_scale = fid_scale
        self.piece = cv2.aruco.ArucoDetector(piece_dictionary(), _params(0.015, piece_ecr))
        self.fid = cv2.aruco.ArucoDetector(fid_dictionary(), _params(0.02, 0.6))

    @staticmethod
    def to_gray(frame: np.ndarray) -> np.ndarray:
        if frame.ndim == 2:
            return frame
        return cv2.cvtColor(frame, cv2.COLOR_BGR2GRAY)

    def _run(self, det, gray, scale):
        if scale >= 0.999:
            corners, ids, _ = det.detectMarkers(gray)
            return corners, ids
        small = cv2.resize(gray, None, fx=scale, fy=scale, interpolation=cv2.INTER_AREA)
        corners, ids, _ = det.detectMarkers(small)
        if ids is None:
            return corners, ids
        out = []
        crit = (cv2.TERM_CRITERIA_EPS | cv2.TERM_CRITERIA_COUNT, 50, 0.01)
        for c in corners:
            c = (c.reshape(-1, 1, 2).astype(np.float32) + 0.5) / scale - 0.5
            side = float(np.mean(np.linalg.norm(np.roll(c.reshape(4, 2), 1, 0) - c.reshape(4, 2), axis=1)))
            win = int(max(2, min(6, side / 14)))
            cv2.cornerSubPix(gray, c, (win, win), (-1, -1), crit)
            out.append(c.reshape(1, 4, 2))
        return out, ids

    @staticmethod
    def _dedupe(obs: list[MarkerObs]) -> list[MarkerObs]:
        """The same marker can be found by several threshold passes: keep one per place."""
        out: list[MarkerObs] = []
        for o in obs:
            side = float(np.mean(np.linalg.norm(np.roll(o.corners, -1, 0) - o.corners, axis=1)))
            if any(p.id == o.id and np.linalg.norm(p.corners.mean(0) - o.corners.mean(0)) < 0.3 * side for p in out):
                continue
            out.append(o)
        return out

    def detect(self, frame: np.ndarray) -> FrameDetections:
        t0 = time.perf_counter()
        gray = self.to_gray(frame)
        res = FrameDetections(shape=gray.shape[:2], t=time.time())
        fc, fids = self._run(self.fid, gray, self.fid_scale)
        if fids is not None:
            for c, i in zip(fc, fids.ravel()):
                if int(i) in FID_IDS:
                    res.fiducials.append(MarkerObs(int(i), c.reshape(4, 2).astype(np.float64)))
        pc, pids = self._run(self.piece, gray, self.detect_scale)
        res.fiducials = self._dedupe(res.fiducials)
        fid_polys = [f.corners.astype(np.float32) for f in res.fiducials]
        if pids is not None:
            for c, i in zip(pc, pids.ravel()):
                c = c.reshape(4, 2).astype(np.float64)
                ctr = tuple(float(v) for v in c.mean(axis=0))
                if any(cv2.pointPolygonTest(poly, ctr, True) > -10 for poly in fid_polys):
                    continue  # a piece-dictionary decode inside a fiducial: never a piece
                res.pieces.append(MarkerObs(int(i), c))
        res.pieces = self._dedupe(res.pieces)
        res.thumb = make_thumb(gray)
        res.ms = (time.perf_counter() - t0) * 1000
        return res
