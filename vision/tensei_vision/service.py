"""FastAPI vision service on 127.0.0.1:8931 (contract: docs/design/vision-interface.md)."""
from __future__ import annotations

import copy
import json
import os
import secrets
import threading
import time
from datetime import datetime, timezone
from pathlib import Path

import cv2
import numpy as np

from . import __version__, calib
from . import fiducials as F
from .detect import Detector, FrameDetections, MarkerObs
from .geometry import Geometry, Intrinsics
from .localize import BoardPose, solve_board_pose
from .scan import ScanAccumulator
from .sources import Source, make_source

API_VERSION = "1"
FRESH_TIMEOUT_S = 10.0   # longest wait for the first picture captured after a request (v4l2: depth+2 frames; url: reconnect)

DEFAULT_CONFIG = {
    "source": {"kind": "v4l2", "device": "/dev/video0", "width": 3840, "height": 2160, "fps": 30, "fourcc": "MJPG"},
    "display": {"fid_white": F.FID_WHITE_DEFAULT},
    "geometry": Geometry().to_json(),
    "detection": {"detect_scale": 1.0, "min_fiducials": 2},
    "scan": {"duration_s": 5.0, "settle_s": None, "board_timeout_s": 3.0},
}


def state_dir() -> Path:
    return Path(os.environ.get("TENSEI_VISION_STATE", str(Path.home() / "class_tensei_state" / "vision")))


def _now_iso() -> str:
    return datetime.now(timezone.utc).astimezone().isoformat(timespec="seconds")


def _atomic_write(path: Path, text: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp = path.with_suffix(path.suffix + ".tmp")
    tmp.write_text(text)
    tmp.replace(path)


class ScanInProgress(Exception):
    pass


class VisionService:
    def __init__(self, root: Path | None = None, source_override: dict | None = None, start_source: bool = True):
        self.root = Path(root) if root else state_dir()
        self.root.mkdir(parents=True, exist_ok=True)
        self.cfg_path = self.root / "config.json"
        self.config = copy.deepcopy(DEFAULT_CONFIG)
        if self.cfg_path.exists():
            saved = json.loads(self.cfg_path.read_text())
            for k, v in saved.items():
                if isinstance(v, dict) and isinstance(self.config.get(k), dict):
                    self.config[k].update(v)
                else:
                    self.config[k] = v
        if source_override:
            self.config["source"] = dict(source_override)
        self.intr_path = self.root / "calibration" / "intrinsics.json"
        self.intr: Intrinsics | None = calib.load_intrinsics(self.intr_path)
        self.cached_pose: BoardPose | None = None
        self.source: Source | None = None
        self.detector = Detector(detect_scale=float(self.config["detection"].get("detect_scale", 1.0)))
        self._scan_lock = threading.Lock()
        self.current: dict = {"scan_id": None, "state": "idle", "progress": 0.0}
        self.results: dict[str, dict] = {}
        self.latest_result: dict | None = None
        self._last_det: FrameDetections | None = None
        if start_source:
            self.restart_source()

    # ---------------------------------------------------------------- config
    def geometry(self) -> Geometry:
        return Geometry.from_json(self.config["geometry"])

    def save_config(self) -> None:
        _atomic_write(self.cfg_path, json.dumps(self.config, indent=1))

    def restart_source(self) -> None:
        if self.source is not None:
            self.source.stop()
        self.source = make_source(self.config["source"]).start()

    def set_source(self, cfg: dict) -> dict:
        make_source(cfg)  # validates
        self.config["source"] = dict(cfg)
        self.save_config()
        self.restart_source()
        return self.config["source"]

    # ---------------------------------------------------------------- status
    def health(self) -> dict:
        st = self.source.status() if self.source else {"kind": None, "connected": False}
        age = st.get("last_frame_age_s")
        max_age = 2.0
        idle_fps = getattr(self.source, "idle_fps", None)
        if idle_fps is not None and time.time() >= getattr(self.source, "demand_until", 0.0):
            st["idle"] = True  # the source delivers at its idle rate between scans (contract §3.5; REQ-0025)
            max_age = (1.0 / idle_fps if idle_fps > 0 else float("inf")) + 5.0
        return {"ok": bool(st.get("connected")) and age is not None and age < max_age, "api_version": API_VERSION,
                "service": "tensei-vision", "version": __version__, "source": st,
                "calibrated": self.intr is not None, "board_pose_cached": self.cached_pose is not None,
                "scan_state": self.current["state"]}

    def _intrinsics_for(self, img: np.ndarray) -> Intrinsics | None:
        if self.intr is None:
            return None
        h, w = img.shape[:2]
        if (w, h) != (self.intr.width, self.intr.height):
            return self.intr.scaled(w, h)  # same lens, other stream resolution (same aspect)
        return self.intr

    # ---------------------------------------------------------------- scan
    def start_scan(self, req: dict) -> str:
        if not self._scan_lock.acquire(blocking=False):
            raise ScanInProgress()
        scan_id = datetime.now().strftime("%Y%m%dT%H%M%S") + "-" + secrets.token_hex(2)
        self.current = {"scan_id": scan_id, "state": "settling", "progress": 0.0, "elapsed_s": 0.0,
                        "frames_processed": 0, "ids_seen": []}
        th = threading.Thread(target=self._run_scan, args=(scan_id, req), daemon=True)
        th.start()
        return scan_id

    def _fail(self, scan_id, code, msg, t0, extra=None) -> dict:
        r = {"api_version": API_VERSION, "scan_id": scan_id, "ok": False, "error_code": code, "error_message": msg,
             "errors": [code], "warnings": [], "expected_count": 0, "found_count": 0, "pieces": [], "missing": [],
             "unexpected": [], "duplicates": [], "not_upright": [], "frames": {"processed": 0, "with_board": 0},
             "camera_pose": {}, "method": "ray_plane", "residuals": {}, "timing": {"total_s": round(time.time() - t0, 3)}}
        if extra:
            r.update(extra)
        return r

    def _run_scan(self, scan_id: str, req: dict) -> None:
        t0 = time.time()
        try:
            res = self._scan_body(scan_id, req, t0)
        except Exception as e:  # never leave the server hanging
            res = self._fail(scan_id, "CAMERA_UNAVAILABLE", f"internal error: {e!r}", t0)
        res["scan_id"] = scan_id
        res["finished"] = _now_iso()
        self.results[scan_id] = res
        if len(self.results) > 50:
            for k in list(self.results)[:-50]:
                del self.results[k]
        self.latest_result = res
        try:
            _atomic_write(self.root / "scans" / f"{scan_id}.json", json.dumps(res, indent=1))
            files = sorted((self.root / "scans").glob("*.json"))
            for f in files[:-200]:
                f.unlink()
        except OSError:
            pass
        self.current = {"scan_id": scan_id, "state": "done" if res["ok"] else "failed", "progress": 1.0,
                        "elapsed_s": round(time.time() - t0, 2), "frames_processed": res.get("frames", {}).get("processed", 0),
                        "ids_seen": [p["id"] for p in res.get("pieces", [])]}
        self._scan_lock.release()

    def _scan_body(self, scan_id: str, req: dict, t0: float) -> dict:
        expected = [int(i) for i in req["expected_ids"]]
        sc = self.config["scan"]
        duration = float(req.get("duration_s") or sc["duration_s"])
        default_settle = 1.0 if self.config["source"].get("kind") in ("v4l2", "url") else 0.0
        settle = req.get("settle_s")
        settle = float(settle if settle is not None else (sc.get("settle_s") if sc.get("settle_s") is not None else default_settle))
        board_timeout = float(req.get("board_timeout_s") or sc["board_timeout_s"])
        debug = bool(req.get("debug", False))
        if self.intr is None:
            return self._fail(scan_id, "NOT_CALIBRATED", "no lens calibration stored", t0)
        src = self.source
        if src is None:
            return self._fail(scan_id, "CAMERA_UNAVAILABLE", "no camera source", t0)
        # REQ-0026: only pictures captured after this request count (a queued/idle frame may predate the placement)
        t_w = src.wake(settle + board_timeout + duration + 3.0 + FRESH_TIMEOUT_S)
        f0 = src.wait_fresh(t_w, timeout=FRESH_TIMEOUT_S)
        if f0 is None:
            return self._fail(scan_id, "CAMERA_UNAVAILABLE", "no frame captured after the scan request", t0)
        fresh_wait = time.time() - t_w
        seq = f0.seq
        # 1) settle: discard frames
        t_set = time.time()
        while time.time() - t_set < settle:
            f = src.wait_newer(seq, timeout=0.5)
            if f is not None:
                seq = f.seq
        settle_s = time.time() - t_set
        geo = self.geometry()
        acc: ScanAccumulator | None = None
        # 2) wait for the board (>= 2 fiducials)
        self.current.update(state="waiting_board")
        t_b = time.time()
        first = None
        while time.time() - t_b < board_timeout:
            f = src.wait_newer(seq, timeout=1.0)
            if f is None:
                continue
            seq = f.seq
            det = self.detector.detect(f.image)
            self._last_det = det
            if len(det.fiducials) >= 2:
                first = (f, det)
                break
        board_wait = time.time() - t_b
        if first is None:
            return self._fail(scan_id, "BOARD_NOT_FOUND",
                              "fewer than 2 screen fiducials visible (is the scan screen shown?)", t0,
                              {"timing": {"settle_s": round(settle_s, 3), "board_wait_s": round(board_wait, 3)}})
        intr = self._intrinsics_for(first[0].image)
        acc = ScanAccumulator(intr, geo)
        seq_start = first[0].seq
        acc.add(first[1])
        # 3) accumulate for duration_s
        self.current.update(state="accumulating")
        t_a = time.time()
        while time.time() - t_a < duration:
            f = src.wait_newer(seq, timeout=min(1.0, max(0.05, duration - (time.time() - t_a))))
            if f is None:
                continue
            seq = f.seq
            det = self.detector.detect(f.image)
            self._last_det = det
            acc.add(det)
            el = time.time() - t_a
            self.current.update(progress=round(min(1.0, el / duration), 3), elapsed_s=round(time.time() - t0, 2),
                                frames_processed=len(acc.frames), ids_seen=acc.ids_seen())
        acc.received = seq - seq_start + 1
        res = acc.finalize(expected, debug=debug, duration_s=round(time.time() - t_a, 3), cached_pose=self.cached_pose)
        res["api_version"] = API_VERSION
        res["timing"] = {"fresh_wait_s": round(fresh_wait, 3), "settle_s": round(settle_s, 3), "board_wait_s": round(board_wait, 3),
                         "accumulate_s": round(time.time() - t_a, 3), "per_frame_ms": res["frames"].get("per_frame_ms"),
                         "total_s": round(time.time() - t0, 3)}
        # cache the board pose of a good scan (used for CAMERA_MOVED warnings)
        bp = self._median_pose(acc)
        if bp is not None and "BOARD_NOT_FOUND" not in res["errors"]:
            self.cached_pose = bp
            _atomic_write(self.root / "board_pose.json", json.dumps({"rvec": bp.pose.rvec.tolist(), "tvec": bp.pose.t.tolist(),
                                                                     "reproj_px": bp.reproj_px, "fid_ids": bp.fid_ids, "ts": _now_iso()}))
        return res

    def _median_pose(self, acc: ScanAccumulator) -> BoardPose | None:
        # average fiducial corners over frames per id, then one PnP
        corners: dict[int, list] = {}
        for f in acc.frames:
            for o in f.fiducials:
                corners.setdefault(o.id, []).append(o.corners)
        obs = [MarkerObs(i, np.median(np.array(c), axis=0)) for i, c in corners.items()]
        return solve_board_pose(obs, acc.intr, acc.geo)

    def scan_blocking(self, req: dict, timeout: float | None = None) -> dict:
        scan_id = self.start_scan(req)
        dur = float(req.get("duration_s") or 5.0) + float(req.get("settle_s") or 1.0) + float(req.get("board_timeout_s") or 3.0)
        end = time.time() + (timeout or dur + 30)
        while time.time() < end:
            if scan_id in self.results:
                return self.results[scan_id]
            time.sleep(0.05)
        raise TimeoutError(scan_id)

    # ---------------------------------------------------------------- calibration
    def _fresh_frame(self, wake_s: float):
        """Wake the source (idle rate between scans) and return a frame captured after the wake (None if none comes)."""
        src = self.source
        if src is None:
            return None
        return src.wait_fresh(src.wake(wake_s), timeout=FRESH_TIMEOUT_S)

    def capture_calibration(self) -> dict:
        f = self._fresh_frame(5.0)
        if f is None:
            raise RuntimeError("no frame")
        d = self.root / "calibration" / "captures"
        d.mkdir(parents=True, exist_ok=True)
        geo = self.geometry()
        found = {}
        for kind in ("a4", "screen"):
            v = calib.detect_view(f.image, kind, geo.pitch_mm)
            if v is not None:
                found[kind] = len(v.obj)
        if not found:
            return {"ok": False, "error_message": "calibration target not detected", "captures": len(list(d.glob("*.png")))}
        name = d / f"cap_{datetime.now().strftime('%Y%m%dT%H%M%S%f')}.png"
        cv2.imwrite(str(name), f.image)
        views = self._load_views()
        cover = self._coverage(views, f.image.shape[1], f.image.shape[0])
        return {"ok": True, "captures": len(list(d.glob("*.png"))), "corners": int(sum(found.values())), "kinds": found,
                "coverage": cover}

    def _load_views(self):
        geo = self.geometry()
        views = []
        size = None
        for p in sorted((self.root / "calibration" / "captures").glob("*.png")):
            img = cv2.imread(str(p), cv2.IMREAD_GRAYSCALE)
            size = (img.shape[1], img.shape[0])
            for kind in ("a4", "screen"):
                v = calib.detect_view(img, kind, geo.pitch_mm)
                if v is not None:
                    views.append(v)
        return views, size

    @staticmethod
    def _coverage(views_size, w, h) -> float:
        views, _ = views_size
        grid = np.zeros((6, 10), bool)
        for v in views:
            for x, y in v.img:
                grid[min(5, int(y / h * 6)), min(9, int(x / w * 10))] = True
        return round(float(grid.mean()), 3)

    def solve_calibration(self) -> dict:
        views, size = self._load_views()
        if len(views) < 10:
            return {"ok": False, "error_message": f"need >= 10 views, have {len(views)}", "captures": len(views)}
        intr, info = calib.calibrate(views, size, self.geometry())
        info["created"] = _now_iso()
        calib.save_intrinsics(self.intr_path, intr, info)
        self.intr = intr
        return {"ok": True, "rms_px": round(info["rms_px"], 4), "captures": len(views)}

    def set_intrinsics(self, intr: Intrinsics, info: dict | None = None) -> None:
        calib.save_intrinsics(self.intr_path, intr, info or {"created": _now_iso(), "source": "imported"})
        self.intr = intr

    def calibration_status(self) -> dict:
        d = {"calibrated": self.intr is not None}
        if self.intr is not None:
            raw = json.loads(self.intr_path.read_text())
            d.update({"image_size": raw["image_size"], "camera_matrix": raw["camera_matrix"],
                      "dist_coeffs": raw["dist_coeffs"], "rms_px": raw.get("info", {}).get("rms_px"),
                      "created": raw.get("info", {}).get("created")})
        mp = self.root / "calibration" / "mount.json"
        if mp.exists():
            d["mount"] = json.loads(mp.read_text())
        return d

    def mount_check(self, frames: int = 8) -> dict:
        if self.intr is None:
            return {"ok": False, "error_code": "NOT_CALIBRATED", "advice": ["先にレンズのキャリブレーションを行ってください。"]}
        src = self.source
        if src is not None:
            f = src.wait_fresh(src.wake(20.0 + FRESH_TIMEOUT_S), timeout=FRESH_TIMEOUT_S)
            if f is None:
                return {"ok": False, "error_code": "CAMERA_UNAVAILABLE", "advice": ["カメラの映像が届いていません。"]}
        seq = f.seq - 1 if src is not None else 0   # REQ-0026: start at the first picture taken after the request
        dets, imgs = [], []
        end = time.time() + 15
        while len(dets) < frames and time.time() < end:
            f = src.wait_newer(seq, timeout=2.0)
            if f is None:
                break
            seq = f.seq
            dets.append(self.detector.detect(f.image))
            imgs.append(f.image)
        if not dets:
            return {"ok": False, "error_code": "CAMERA_UNAVAILABLE", "advice": ["カメラの映像が届いていません。"]}
        intr = self._intrinsics_for(imgs[-1])
        acc = ScanAccumulator(intr, self.geometry())
        for d in dets:
            acc.add(d)
        bp = self._median_pose(acc)
        if bp is None:
            return {"ok": False, "error_code": "BOARD_NOT_FOUND",
                    "advice": ["基準マーカーが2個以上見えません。スキャン画面を表示してください。"]}
        gray = cv2.cvtColor(imgs[-1], cv2.COLOR_BGR2GRAY) if imgs[-1].ndim == 3 else imgs[-1]
        paper = _paper_level(gray, dets[-1].pieces)
        fidw = _fid_white_level(gray, dets[-1].fiducials)
        rep = calib.mount_check(bp.pose, intr, self.geometry(), bp.reproj_px, bp.fid_ids, paper, fidw)
        rep["paper_white_dn"] = paper
        rep["fiducial_white_dn"] = fidw
        rep["ts"] = _now_iso()
        _atomic_write(self.root / "calibration" / "mount.json", json.dumps(rep, indent=1, ensure_ascii=False))
        return rep

    # ---------------------------------------------------------------- debug
    def snapshot(self, annotate: bool = True, scale: float = 0.5) -> bytes:
        f = self._fresh_frame(10.0)   # contract §3.5: a snapshot wakes the source (a preview poller keeps it awake)
        if f is None:
            raise RuntimeError("no frame")
        img = f.image.copy()
        if img.ndim == 2:
            img = cv2.cvtColor(img, cv2.COLOR_GRAY2BGR)
        if annotate:
            det = self.detector.detect(img)
            for o in det.fiducials:
                cv2.polylines(img, [o.corners.astype(np.int32)], True, (255, 160, 0), 4)
                cv2.putText(img, f"F{o.id}", tuple(int(v) for v in o.corners[0]), cv2.FONT_HERSHEY_SIMPLEX, 2, (255, 160, 0), 4)
            for o in det.pieces:
                cv2.polylines(img, [o.corners.astype(np.int32)], True, (0, 255, 0), 3)
                cv2.line(img, tuple(int(v) for v in o.corners[0]), tuple(int(v) for v in o.corners[1]), (0, 0, 255), 4)
                cv2.putText(img, str(o.id), tuple(int(v) for v in o.corners.mean(0)), cv2.FONT_HERSHEY_SIMPLEX, 1.5, (0, 255, 255), 3)
        scale = float(min(1.0, max(0.1, scale)))
        if scale != 1.0:
            img = cv2.resize(img, None, fx=scale, fy=scale, interpolation=cv2.INTER_AREA)
        ok, buf = cv2.imencode(".jpg", img, [cv2.IMWRITE_JPEG_QUALITY, 85])
        return buf.tobytes()

    def close(self):
        if self.source:
            self.source.stop()


def _paper_level(gray, pieces) -> float | None:
    vals = []
    for o in pieces[:10]:
        c = o.corners
        ctr = c.mean(0)
        # the white margin lies 1/8 of the marker side outside the black border
        for k in range(4):
            p = c[k] + (c[k] - ctr) * 0.18
            x, y = int(round(p[0])), int(round(p[1]))
            if 0 <= x < gray.shape[1] and 0 <= y < gray.shape[0]:
                vals.append(float(gray[y, x]))
    return round(float(np.median(vals)), 1) if vals else None


def _fid_white_level(gray, fids) -> float | None:
    vals = []
    for o in fids:
        c = o.corners
        ctr = c.mean(0)
        for k in range(4):
            p = c[k] + (c[k] - ctr) * 0.12
            x, y = int(round(p[0])), int(round(p[1]))
            if 0 <= x < gray.shape[1] and 0 <= y < gray.shape[0]:
                vals.append(float(gray[y, x]))
    return round(float(np.median(vals)), 1) if vals else None


# ==================================================================== FastAPI
from pydantic import BaseModel, Field  # noqa: E402  (module level: FastAPI resolves string annotations here)


class ScanRequest(BaseModel):
    expected_ids: list[int] = Field(..., description="ids of all students (incl. absent)")
    duration_s: float = 5.0
    settle_s: float | None = None
    board_timeout_s: float = 3.0
    wait: bool = True
    debug: bool = False


def create_app(service: VisionService | None = None):
    from fastapi import FastAPI, HTTPException, Query
    from fastapi.responses import JSONResponse, Response
    app = FastAPI(title="tensei-vision", version=__version__)
    holder = {"svc": service}

    def svc() -> VisionService:
        if holder["svc"] is None:
            holder["svc"] = VisionService()
        return holder["svc"]

    @app.get("/health")
    def health():
        return svc().health()

    @app.post("/scan")
    def scan(req: ScanRequest):
        ids = req.expected_ids
        if len(set(ids)) != len(ids) or any(i < 0 or i > 49 for i in ids):
            return JSONResponse(status_code=422, content={"error_code": "BAD_REQUEST",
                                                          "error_message": "expected_ids must be unique ids 0-49"})
        if not (0.5 <= req.duration_s <= 30):
            return JSONResponse(status_code=422, content={"error_code": "BAD_REQUEST", "error_message": "duration_s out of range"})
        s = svc()
        try:
            scan_id = s.start_scan(req.model_dump())
        except ScanInProgress:
            return JSONResponse(status_code=409, content={"error_code": "SCAN_IN_PROGRESS", "error_message": "a scan is already running"})
        if not req.wait:
            return JSONResponse(status_code=202, content={"scan_id": scan_id})
        end = time.time() + req.duration_s + (req.settle_s or 1.0) + req.board_timeout_s + 30
        while time.time() < end:
            if scan_id in s.results:
                return s.results[scan_id]
            time.sleep(0.05)
        return JSONResponse(status_code=504, content={"error_code": "TIMEOUT", "error_message": scan_id})

    @app.get("/scan/current")
    def scan_current():
        return svc().current

    @app.get("/scan/latest")
    def scan_latest():
        r = svc().latest_result
        if r is None:
            raise HTTPException(404, "no scan yet")
        return r

    @app.get("/scan/{scan_id}")
    def scan_get(scan_id: str):
        s = svc()
        if scan_id in s.results:
            return s.results[scan_id]
        if s.current.get("scan_id") == scan_id:
            return s.current
        p = s.root / "scans" / f"{scan_id}.json"
        if p.exists() and p.parent == s.root / "scans":
            return json.loads(p.read_text())
        raise HTTPException(404, "unknown scan_id")

    @app.get("/calibration")
    def calibration():
        return svc().calibration_status()

    @app.post("/calibration/intrinsics/capture")
    def cal_capture():
        return svc().capture_calibration()

    @app.put("/calibration/intrinsics")
    def cal_import(d: dict):
        """Import a lens calibration (camera_matrix, dist_coeffs, image_size), e.g. from the simulator."""
        try:
            intr = Intrinsics.from_json(d)
            assert intr.K.shape == (3, 3) and len(intr.dist) in (4, 5, 8, 12, 14)
        except Exception as e:
            raise HTTPException(422, f"bad intrinsics: {e!r}")
        svc().set_intrinsics(intr, {"created": _now_iso(), "source": "imported", "rms_px": d.get("info", {}).get("rms_px")})
        return svc().calibration_status()

    @app.post("/calibration/intrinsics/solve")
    def cal_solve():
        return svc().solve_calibration()

    @app.delete("/calibration/intrinsics/captures")
    def cal_clear():
        d = svc().root / "calibration" / "captures"
        n = 0
        for p in d.glob("*.png"):
            p.unlink()
            n += 1
        return {"deleted": n}

    @app.post("/calibration/mount-check")
    def cal_mount():
        return svc().mount_check()

    @app.get("/debug/snapshot")
    def snapshot(annotate: int = 1, scale: float = Query(0.5, ge=0.1, le=1.0)):
        try:
            return Response(svc().snapshot(bool(annotate), scale), media_type="image/jpeg")
        except RuntimeError as e:
            raise HTTPException(503, str(e))

    @app.get("/config")
    def get_config():
        s = svc()
        return s.config

    @app.put("/config/source")
    def put_source(cfg: dict):
        try:
            return svc().set_source(cfg)
        except (KeyError, ValueError, TypeError) as e:
            raise HTTPException(422, f"bad source config: {e!r}")

    @app.put("/config/display")
    def put_display(cfg: dict):
        s = svc()
        v = int(cfg.get("fid_white", s.config["display"]["fid_white"]))
        if not 32 <= v <= 255:
            raise HTTPException(422, "fid_white must be 32..255")
        s.config["display"]["fid_white"] = v
        s.save_config()
        return s.config["display"]

    @app.put("/config/geometry")
    def put_geometry(cfg: dict):
        s = svc()
        g = Geometry.from_json(s.config["geometry"] | cfg)
        s.config["geometry"] = g.to_json()
        s.save_config()
        return s.config["geometry"]

    return app
