"""Camera sources: V4L2/UVC (manual focus/exposure lock), network stream (smartphone), replay, synthetic.

Every source runs a grab thread that keeps only the latest frame (older frames are dropped and
counted), so slow 4K detection never builds a backlog.
"""
from __future__ import annotations

import glob
import os
import threading
import time
from dataclasses import dataclass, field
from pathlib import Path

import cv2
import numpy as np


@dataclass
class Frame:
    image: np.ndarray
    t: float
    seq: int


class Source:
    kind = "base"

    def __init__(self):
        self._lock = threading.Condition()
        self._frame: Frame | None = None
        self._seq = 0
        self._stop = threading.Event()
        self._thread: threading.Thread | None = None
        self.connected = False
        self.fps_measured = 0.0
        self.error = ""

    # -- to implement
    def _open(self) -> None: ...
    def _read(self) -> np.ndarray | None: ...
    def _close(self) -> None: ...

    def wake(self, seconds: float) -> None:
        """Ask for frames at the full rate for `seconds` (a source with an idle rate renders slowly otherwise)."""
        self.demand_until = max(getattr(self, "demand_until", 0.0), time.time() + seconds)
        ev = getattr(self, "_wake_ev", None)
        if ev is not None:
            ev.set()

    def start(self) -> "Source":
        self._thread = threading.Thread(target=self._loop, name=f"src-{self.kind}", daemon=True)
        self._thread.start()
        return self

    def stop(self) -> None:
        self._stop.set()
        if self._thread:
            self._thread.join(timeout=3)
        self._close()

    def _loop(self) -> None:
        backoff = 0.5
        t_last = None
        while not self._stop.is_set():
            try:
                if not self.connected:
                    self._open()
                    self.connected = True
                    self.error = ""
                    backoff = 0.5
                img = self._read()
                if img is None:
                    raise IOError("no frame")
                now = time.time()
                if t_last is not None:
                    dt = now - t_last
                    self.fps_measured = 0.9 * self.fps_measured + 0.1 * (1 / dt) if self.fps_measured else 1 / max(dt, 1e-3)
                t_last = now
                with self._lock:
                    self._seq += 1
                    self._frame = Frame(img, now, self._seq)
                    self._lock.notify_all()
            except Exception as e:  # reconnect with backoff
                self.connected = False
                self.error = repr(e)
                try:
                    self._close()
                except Exception:
                    pass
                self._stop.wait(backoff)
                backoff = min(backoff * 2, 5.0)

    def latest(self) -> Frame | None:
        with self._lock:
            return self._frame

    def wait_newer(self, seq: int, timeout: float = 2.0) -> Frame | None:
        end = time.time() + timeout
        with self._lock:
            while self._frame is None or self._frame.seq <= seq:
                rem = end - time.time()
                if rem <= 0:
                    return None
                self._lock.wait(rem)
            return self._frame

    def status(self) -> dict:
        f = self.latest()
        return {"kind": self.kind, "connected": self.connected,
                "width": int(f.image.shape[1]) if f else None, "height": int(f.image.shape[0]) if f else None,
                "fps": round(self.fps_measured, 2), "last_frame_age_s": round(time.time() - f.t, 3) if f else None,
                "error": self.error}


class V4L2Source(Source):
    """UVC camera through V4L2. Focus and exposure are set manually and locked (spec 5.3/5.6)."""
    kind = "v4l2"

    def __init__(self, device="/dev/video0", width=3840, height=2160, fps=30, fourcc="MJPG",
                 exposure: float | None = None, focus: float | None = None, gain: float | None = None,
                 wb_temperature: float | None = None):
        super().__init__()
        self.cfg = dict(device=device, width=width, height=height, fps=fps, fourcc=fourcc, exposure=exposure,
                        focus=focus, gain=gain, wb_temperature=wb_temperature)
        self.cap = None
        self.applied: dict = {}

    def _open(self):
        c = self.cfg
        dev = c["device"]
        idx = int(dev.replace("/dev/video", "")) if isinstance(dev, str) and dev.startswith("/dev/video") else dev
        cap = cv2.VideoCapture(idx, cv2.CAP_V4L2)
        if not cap.isOpened():
            raise IOError(f"cannot open {dev}")
        cap.set(cv2.CAP_PROP_FOURCC, cv2.VideoWriter_fourcc(*c["fourcc"]))
        cap.set(cv2.CAP_PROP_FRAME_WIDTH, c["width"])
        cap.set(cv2.CAP_PROP_FRAME_HEIGHT, c["height"])
        cap.set(cv2.CAP_PROP_FPS, c["fps"])
        cap.set(cv2.CAP_PROP_BUFFERSIZE, 1)
        a = {}
        # V4L2: auto exposure 1 = manual, 3 = aperture priority (auto)
        if c["exposure"] is not None:
            a["auto_exposure"] = cap.set(cv2.CAP_PROP_AUTO_EXPOSURE, 1)
            a["exposure"] = cap.set(cv2.CAP_PROP_EXPOSURE, float(c["exposure"]))
        if c["focus"] is not None:
            a["autofocus_off"] = cap.set(cv2.CAP_PROP_AUTOFOCUS, 0)
            a["focus"] = cap.set(cv2.CAP_PROP_FOCUS, float(c["focus"]))
        if c["gain"] is not None:
            a["gain"] = cap.set(cv2.CAP_PROP_GAIN, float(c["gain"]))
        if c["wb_temperature"] is not None:
            a["auto_wb_off"] = cap.set(cv2.CAP_PROP_AUTO_WB, 0)
            a["wb_temperature"] = cap.set(cv2.CAP_PROP_WB_TEMPERATURE, float(c["wb_temperature"]))
        self.applied = a
        self.cap = cap

    def _read(self):
        ok, img = self.cap.read()
        return img if ok else None

    def _close(self):
        if self.cap is not None:
            self.cap.release()
            self.cap = None

    def status(self) -> dict:
        s = super().status()
        s["controls_applied"] = self.applied
        if self.cap is not None:
            s["actual"] = {"exposure": self.cap.get(cv2.CAP_PROP_EXPOSURE), "focus": self.cap.get(cv2.CAP_PROP_FOCUS),
                           "auto_exposure": self.cap.get(cv2.CAP_PROP_AUTO_EXPOSURE)}
        return s


class UrlSource(Source):
    """Network stream: RTSP/HTTP MJPEG (e.g. a smartphone IP-camera app; spec 1.7 prototype)."""
    kind = "url"

    def __init__(self, url: str):
        super().__init__()
        self.url = url
        self.cap = None

    def _open(self):
        cap = cv2.VideoCapture(self.url, cv2.CAP_FFMPEG)
        if not cap.isOpened():
            raise IOError(f"cannot open stream {self.url}")
        cap.set(cv2.CAP_PROP_BUFFERSIZE, 1)
        self.cap = cap

    def _read(self):
        ok, img = self.cap.read()
        return img if ok else None

    def _close(self):
        if self.cap is not None:
            self.cap.release()
            self.cap = None


class ReplaySource(Source):
    """Directory of images (sorted) or a video file, paced at `fps`."""
    kind = "replay"

    def __init__(self, path: str, fps: float = 10.0, loop: bool = True):
        super().__init__()
        self.path, self.fps, self.loop = path, fps, loop
        self.files: list[str] = []
        self.i = 0
        self.cap = None
        self._next_t = 0.0

    def _open(self):
        p = Path(self.path)
        if p.is_dir():
            self.files = sorted(str(f) for f in p.iterdir() if f.suffix.lower() in (".png", ".jpg", ".jpeg", ".bmp"))
            if not self.files:
                raise IOError(f"no images in {p}")
        else:
            self.cap = cv2.VideoCapture(str(p))
            if not self.cap.isOpened():
                raise IOError(f"cannot open {p}")
        self.i = 0

    def _pace(self):
        now = time.time()
        if self._next_t > now:
            time.sleep(self._next_t - now)
        self._next_t = max(now, self._next_t) + 1.0 / self.fps

    def _read(self):
        self._pace()
        if self.files:
            if self.i >= len(self.files):
                if not self.loop:
                    self._stop.wait(1.0)
                    return self._frame.image if self._frame else None
                self.i = 0
            img = cv2.imread(self.files[self.i], cv2.IMREAD_COLOR)
            self.i += 1
            return img
        ok, img = self.cap.read()
        if not ok and self.loop:
            self.cap.set(cv2.CAP_PROP_POS_FRAMES, 0)
            ok, img = self.cap.read()
        return img if ok else None

    def _close(self):
        if self.cap is not None:
            self.cap.release()
            self.cap = None


class SyntheticSource(Source):
    """Live synthetic camera from the simulator (scenario + seed). `set_screen()` switches the screen
    content (scan screen / game board / dark) like Unity would, so the full handshake is testable."""
    kind = "synthetic"

    def __init__(self, scenario: str = "nominal_95", seed: int = 1, fps: float = 4.0, ss: int = 2,
                 screen_mode: str | None = None, scale: float = 1.0, placement=None, idle_fps: float | None = None):
        super().__init__()
        # idle_fps: frame rate while nobody scans (dev instance: keeps the CPU low); wake() switches to fps
        self.idle_fps = idle_fps
        self.demand_until = 0.0
        self._wake_ev = threading.Event()
        self._last_t = 0.0
        self.placement = placement  # path or dict (tensei-placement/1); overrides scenario/seed
        self.scenario, self.seed, self.fps, self.ss, self.scale = scenario, seed, fps, ss, scale
        self.screen_mode = screen_mode
        self._k = 0
        self.setup = None
        self._next_t = 0.0

    def _open(self):
        from .sim import scenarios as S
        from .sim.render import Renderer, Screen
        from .sim.scene import screen_texture
        if self.placement is not None:
            from .sim.placement import build_from_placement
            self.setup = build_from_placement(self.placement)
        else:
            self.setup = S.build(S.SCENARIOS[self.scenario], self.seed)
        intr = self.setup.cam.intrinsics()
        if self.scale != 1.0:
            intr = intr.scaled(int(intr.width * self.scale), int(intr.height * self.scale))
        self.renderer = Renderer(intr, ss=self.ss)
        self._rng = np.random.default_rng(self.seed)
        self._screens = {}
        if self.screen_mode:
            self.set_screen(self.screen_mode)

    def set_screen(self, mode: str):
        from .sim.render import Screen
        from .sim.scene import screen_texture
        if self.setup is None:
            self.screen_mode = mode
            return
        if mode not in self._screens:
            self._screens[mode] = Screen(screen_texture(mode), sheet_thickness=self.setup.screen.sheet_thickness)
        self.setup.screen = self._screens[mode]
        self.screen_mode = mode

    def _read(self):
        from .sim import scenarios as S
        if self.idle_fps is None:
            now = time.time()
            if self._next_t > now:
                time.sleep(self._next_t - now)
            self._next_t = max(now, self._next_t) + 1.0 / self.fps
        else:
            while not self._stop.is_set():
                now = time.time()
                rate = self.fps if now < self.demand_until else self.idle_fps
                due = self._last_t + (1.0 / rate if rate > 0 else float("inf"))
                if due <= now or self._last_t == 0.0:  # the first frame comes at once
                    break
                self._wake_ev.wait(min(due - now, 1.0))
                self._wake_ev.clear()
            self._last_t = time.time()
        scene, pose, _ = S.frame_scene(self.setup, self._k, self._rng)
        self._k += 1
        return self.renderer.render(scene, pose, self.setup.pipe, self._rng)


def make_source(cfg: dict) -> Source:
    kind = cfg.get("kind", "synthetic")
    if kind == "v4l2":
        keys = ("device", "width", "height", "fps", "fourcc", "exposure", "focus", "gain", "wb_temperature")
        return V4L2Source(**{k: cfg[k] for k in keys if k in cfg})
    if kind == "url":
        return UrlSource(cfg["url"])
    if kind == "replay":
        return ReplaySource(cfg["path"], float(cfg.get("fps", 10)), bool(cfg.get("loop", True)))
    if kind == "synthetic":
        return SyntheticSource(cfg.get("scenario", "nominal_95"), int(cfg.get("seed", 1)), float(cfg.get("fps", 4.0)),
                               int(cfg.get("ss", 2)), cfg.get("screen_mode"), float(cfg.get("scale", 1.0)),
                               cfg.get("placement"), cfg.get("idle_fps"))
    raise ValueError(f"unknown source kind {kind}")
