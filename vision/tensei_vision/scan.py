"""Scan accumulation over ~5 s and the ok/error decision (spec 4.4, contract 3.2)."""
from __future__ import annotations

import math
import time
from dataclasses import dataclass, field

import numpy as np

from .detect import FrameDetections, MarkerObs
from .geometry import Geometry, Intrinsics, heading_diff
from .localize import BoardPose, PieceObs, localize_marker, solve_board_pose
from .topple import find_objects

ERROR_PRIORITY = ["CAMERA_UNAVAILABLE", "NOT_CALIBRATED", "BOARD_NOT_FOUND", "TOO_FEW_FRAMES",
                  "DUPLICATE_ID", "PIECE_NOT_UPRIGHT", "MISSING_PIECES", "UNEXPECTED_PIECES"]
DUPLICATE_MM = 25.0
CLUSTER_MM = 12.0
MOVED_MM = 5.0
MIN_FRAMES = 3


def _circ_mean(deg: list[float]) -> float:
    a = np.radians(deg)
    return float(math.degrees(math.atan2(np.mean(np.sin(a)), np.mean(np.cos(a)))) % 360)


def _cluster(points: np.ndarray, radius: float) -> list[list[int]]:
    """Greedy clustering around the densest points."""
    idx = list(range(len(points)))
    clusters = []
    while idx:
        pts = points[idx]
        d = np.linalg.norm(pts[:, None] - pts[None], axis=2)
        cnt = (d < radius).sum(axis=1)
        k = int(np.argmax(cnt))
        members = [idx[j] for j in np.nonzero(d[k] < radius)[0]]
        centre = np.median(points[members], axis=0)
        members = [i for i in idx if np.linalg.norm(points[i] - centre) < radius]
        if not members:
            members = [idx[k]]
        clusters.append(members)
        idx = [i for i in idx if i not in members]
    return clusters


@dataclass
class ScanAccumulator:
    intr: Intrinsics
    geo: Geometry
    frames: list[FrameDetections] = field(default_factory=list)
    received: int = 0

    def add(self, det: FrameDetections) -> None:
        self.frames.append(det)

    def ids_seen(self) -> list[int]:
        return sorted({p.id for f in self.frames for p in f.pieces})

    def frames_with_board(self) -> int:
        return sum(1 for f in self.frames if len(f.fiducials) >= 2)

    def finalize(self, expected_ids: list[int], debug: bool = False, duration_s: float | None = None,
                 cached_pose: BoardPose | None = None) -> dict:
        expected = sorted(set(int(i) for i in expected_ids))
        errors: list[str] = []
        warnings: list[str] = []
        # 1) board pose per frame; frames without enough fiducials borrow the nearest pose
        poses: list[BoardPose | None] = [solve_board_pose(f.fiducials, self.intr, self.geo) for f in self.frames]
        good = [i for i, p in enumerate(poses) if p is not None]
        fid_seen = sorted({o.id for f in self.frames for o in f.fiducials})
        result: dict = {"api_version": "1", "ok": False, "expected_count": len(expected)}
        frames_info = {"processed": len(self.frames), "with_board": len(good),
                       "received": max(self.received, len(self.frames)),
                       "dropped": max(0, self.received - len(self.frames))}
        if duration_s is not None:
            frames_info["duration_s"] = duration_s
        if self.frames:
            frames_info["per_frame_ms"] = round(float(np.mean([f.ms for f in self.frames])), 1)
        result["frames"] = frames_info
        if not good:
            errors.append("BOARD_NOT_FOUND" if self.frames else "CAMERA_UNAVAILABLE")
            return self._finish(result, errors, warnings, expected, [], [], [], [], {}, None)
        if len(good) < MIN_FRAMES:
            errors.append("TOO_FEW_FRAMES")
        for i in range(len(poses)):
            if poses[i] is None:
                j = min(good, key=lambda g: abs(g - i))
                poses[i] = poses[j]
        for fid in range(8):
            if fid not in fid_seen:
                warnings.append(f"FIDUCIAL_OCCLUDED:{fid}")
        if len(fid_seen) < 4:
            # e.g. only two tiles of one edge visible: positions far from them degrade to ~3 mm (simulation)
            warnings.append("WEAK_BOARD_POSE")
        # camera pose summary: median over frames
        ref = poses[good[len(good) // 2]]
        cam = ref.pose.describe()
        cam["fiducials_seen"] = fid_seen
        cam["reprojection_px"] = round(float(np.median([poses[i].reproj_px for i in good])), 3)
        C = np.median([poses[i].pose.centre for i in good], axis=0)
        cam["position_mm"] = [round(float(v), 2) for v in C]
        cam["height_mm"] = round(float(-C[2]), 2)
        if cached_pose is not None:
            dc = float(np.linalg.norm(cached_pose.pose.centre - C))
            if dc > 3.0:
                warnings.append("CAMERA_MOVED")
        # 2) localise every piece detection
        per_id: dict[int, list[tuple[int, PieceObs]]] = {}
        for fi, f in enumerate(self.frames):
            for o in f.pieces:
                po = localize_marker(o, poses[fi], self.intr, self.geo)
                per_id.setdefault(o.id, []).append((fi, po))
        pieces, duplicates, not_upright = [], [], []
        res_pnp, res_scale = [], []
        nboard = len(good)
        for pid in sorted(per_id):
            obs = per_id[pid]
            ok_obs = [(fi, p) for fi, p in obs if p.upright]
            if not ok_obs and len({fi for fi, _ in obs}) == 1 and nboard >= MIN_FRAMES:
                # a single-frame decode with impossible geometry: a spurious decode (seen in the
                # simulation on piece side art), not a toppled piece -> ignore, but say so
                warnings.append(f"IGNORED_SPURIOUS:{pid}")
                continue
            if len(ok_obs) * 2 < len(obs) or not ok_obs:
                not_upright.append(pid)
                continue
            pts = np.array([[p.x, p.y] for _, p in ok_obs])
            clusters = _cluster(pts, CLUSTER_MM)
            chosen = clusters[0]
            if len(clusters) > 1:
                # distinct places: same frame -> duplicate id; disjoint in time -> moved
                cents = [np.median(pts[c], axis=0) for c in clusters]
                far = [c for c, ce in zip(clusters, cents) if np.linalg.norm(ce - cents[0]) > DUPLICATE_MM]
                if far:
                    frames_sets = [set(ok_obs[i][0] for i in c) for c in clusters]
                    overlap = any(frames_sets[a] & frames_sets[b] for a in range(len(clusters))
                                  for b in range(a + 1, len(clusters)))
                    if overlap:
                        duplicates.append(pid)
                    else:
                        last = max(range(len(clusters)), key=lambda c: max(frames_sets[c]))
                        chosen = clusters[last]
                        warnings.append(f"PIECE_MOVED:{pid}")
            sel = [ok_obs[i][1] for i in chosen]
            fr = sorted({ok_obs[i][0] for i in chosen})
            xy = np.median(np.array([[p.x, p.y] for p in sel]), axis=0)
            spread = float(np.sqrt(np.mean(np.sum((np.array([[p.x, p.y] for p in sel]) - xy) ** 2, axis=1))))
            if spread > MOVED_MM and f"PIECE_MOVED:{pid}" not in warnings:
                warnings.append(f"PIECE_MOVED:{pid}")
            hd = _circ_mean([p.heading for p in sel])
            pnp = np.nanmedian(np.array([p.pnp_xy for p in sel]), axis=0)
            scl = np.median(np.array([p.scale_xy for p in sel]), axis=0)
            res_pnp.append(float(np.linalg.norm(pnp - xy)))
            res_scale.append(float(np.linalg.norm(scl - xy)))
            seen = len({fi for fi, _ in obs})
            quality = len(ok_obs) / len(obs)
            conf = min(1.0, seen / nboard) * quality
            if seen < 0.2 * nboard:
                warnings.append(f"LOW_CONFIDENCE:{pid}")
            pitch = self.geo.pitch_mm
            item = {"id": pid, "x_mm": round(float(xy[0]), 2), "y_mm": round(float(xy[1]), 2),
                    "x_px": round(float(xy[0] / pitch), 1), "y_px": round(float(xy[1] / pitch), 1),
                    "heading_deg": round(hd, 2), "frames_seen": seen, "confidence": round(conf, 3),
                    "spread_mm": round(spread, 3), "upright": True}
            if debug:
                item["methods"] = {"ray_plane": [round(float(xy[0]), 2), round(float(xy[1]), 2)],
                                   "marker_pnp": [round(float(pnp[0]), 2), round(float(pnp[1]), 2)],
                                   "scale_centre": [round(float(scl[0]), 2), round(float(scl[1]), 2)]}
                item["pnp_height_mm"] = round(float(np.nanmedian([p.pnp_height for p in sel])), 2)
                item["side_ratio"] = round(float(np.median([p.side_ratio for p in sel])), 4)
                item["img_side_px"] = round(float(np.median([p.img_side_px for p in sel])), 1)
            pieces.append(item)
        residuals = {}
        if res_pnp:
            residuals = {"marker_pnp": {"mean_mm": round(float(np.mean(res_pnp)), 3), "max_mm": round(float(np.max(res_pnp)), 3)},
                         "scale_centre": {"mean_mm": round(float(np.mean(res_scale)), 3), "max_mm": round(float(np.max(res_scale)), 3)}}
            if residuals["scale_centre"]["max_mm"] > 10:
                warnings.append("SCALE_CENTRE_DISAGREES")
        if duplicates:
            errors.append("DUPLICATE_ID")
        if not_upright:
            errors.append("PIECE_NOT_UPRIGHT")
        found = {p["id"] for p in pieces} | set(duplicates) | set(not_upright)
        missing = [i for i in expected if i not in found]
        unexpected = sorted(i for i in found if i not in expected)
        # 3) static objects on the dark board that no decoded piece explains (a lying piece hides its marker)
        hints = []
        for pid, obs in per_id.items():
            xy = np.median(np.array([[p.x, p.y] for _, p in obs]), axis=0)
            hints.append((float(xy[0]), float(xy[1]), _circ_mean([p.heading for _, p in obs])))
        th_idx = [i for i in good if self.frames[i].thumb is not None]
        try:
            objects, obj_info = find_objects([self.frames[i].thumb for i in th_idx], [poses[i] for i in th_idx],
                                             self.intr, self.geo, hints)
        except Exception as e:  # the finder only refines the error code; never let it break a scan
            objects, obj_info = [], {"skipped": f"error: {e}"}
        lying = [o for o in objects if o["lying_piece"]]
        if lying and missing:
            # the missing piece is most likely lying here: report it as toppled (the scan fails either way)
            errors.append("PIECE_NOT_UPRIGHT")
        elif objects:
            warnings.append(f"UNEXPLAINED_OBJECT:{len(objects)}")
        result["toppled_candidates"] = lying
        if debug:
            result["objects"] = {"found": objects, **obj_info}
        if missing:
            errors.append("MISSING_PIECES")
        if unexpected:
            errors.append("UNEXPECTED_PIECES")
        return self._finish(result, errors, warnings, expected, pieces, missing, unexpected,
                            duplicates, residuals, cam, not_upright)

    @staticmethod
    def _finish(result, errors, warnings, expected, pieces, missing, unexpected, duplicates,
                residuals, cam, not_upright=()):
        errors = [e for e in ERROR_PRIORITY if e in errors]
        msgs = {
            "CAMERA_UNAVAILABLE": "no frames from the camera",
            "BOARD_NOT_FOUND": "fewer than 2 screen fiducials visible (is the scan screen shown?)",
            "TOO_FEW_FRAMES": "fewer than 3 frames with a board pose",
            "DUPLICATE_ID": f"same id at two places: {list(duplicates)}",
            "PIECE_NOT_UPRIGHT": (f"marker(s) not on an upright piece (toppled/held): {list(not_upright)}" if not_upright
                                  else "a piece seems to lie on the board at " + ", ".join(
                                      f"({o['x_mm']:.0f}, {o['y_mm']:.0f}) mm" for o in result.get("toppled_candidates", []))),
            "MISSING_PIECES": f"{len(missing)} piece(s) missing: {list(missing)}",
            "UNEXPECTED_PIECES": f"unexpected id(s): {list(unexpected)}",
        }
        result.update({
            "ok": not errors,
            "error_code": errors[0] if errors else "OK",
            "error_message": "; ".join(msgs.get(e, e) for e in errors) if errors else "",
            "errors": errors, "warnings": warnings, "found_count": len(pieces),
            "pieces": pieces, "missing": list(missing), "unexpected": list(unexpected),
            "duplicates": list(duplicates), "not_upright": list(not_upright),
            "camera_pose": cam or {}, "method": "ray_plane", "residuals": residuals,
        })
        # invariant: never ok with missing/unexpected
        assert not (result["ok"] and (missing or unexpected or duplicates or not_upright))
        result.setdefault("toppled_candidates", [])
        return result
