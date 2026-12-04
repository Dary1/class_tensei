"""Camera sources: V4L2/UVC (manual focus/exposure lock), network stream (smartphone), replay, synthetic.

Every source runs a grab thread that keeps only the latest frame (older frames are dropped and
counted), so slow 4K detection never builds a backlog.

Idle rate (REQ-0025): nobody needs frames between scans, so every source delivers at `idle_fps` until a consumer
calls `wake()` (scan, calibration capture, mount check, snapshot), and at `fps` for the woken period. Defaults: 1 fps
for v4l2/replay, a 30 s probe for url, None (always full rate) for synthetic unless configured. A replay directory is
decoded once (cache): before REQ-0025 an idle service replaying one 4K PNG at 8 fps decoded it 8 times a second.

Freshness (REQ-0026): every frame carries `t_fresh`, a time it was certainly captured after. `wake()` returns the wake
instant and consumers take frames with `wait_fresh(t_wake)`, so no picture taken before the request (pieces not yet
placed or moved) can reach a scan, calibration capture, mount check or snapshot. Basis, read from OpenCV 5.x
(installed 5.1.0) `cap_v4l.cpp` / `cap_ffmpeg_impl.hpp`:
- V4L2: `grab()` = QBUF of the previously held buffer + one VIDIOC_DQBUF, strictly the driver's FIFO order, no decode
  (the MJPEG decode is in `retrieve()`); `CAP_PROP_BUFFERSIZE` (1–10, default 4) re-requests buffers and the driver may
  grant a different count, which `get(CAP_PROP_BUFFERSIZE)` returns. A UVC driver with no free buffer drops NEW frames,
  so a slowly drained queue holds OLD pictures. The source therefore drains the device at its own rate at all times
  (grab only — cheap) and decodes only when a frame is due, and it proves freshness by count: the frame returned by
  grab i was captured after grab i-(depth+1) started (at most `depth` buffers can hold older pictures, +1 for a frame
  in flight); a grab that had to wait half a frame period found the queue empty (fresh from its start minus one period).
- url (FFmpeg): `grab()` reads AND decodes (only the colour conversion is in `retrieve()`), CAP_PROP_BUFFERSIZE is not
  supported, and an under-read network stream backs up in socket buffers (measured: a 1080p30 MJPEG stream paused for
  5 s returned 70 queued frames = 2.3 s of lag). So a url source does not read at all while idle (it disconnects:
  ~0 % CPU instead of ~9 % for draining 1080p MJPEG), probes the stream every 1/idle_fps s (connect, one frame,
  disconnect) for /health, and reconnects on every wake: all frames of a connection opened after the wake are fresh.
"""
from __future__ import annotations

import collections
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
    t_fresh: float = 0.0   # the picture was certainly captured after this time (REQ-0026)


class Source:
    kind = "base"

    def __init__(self, idle_fps: float | None = None):
        self._lock = threading.Condition()
        self._frame: Frame | None = None
        self._seq = 0
        self._stop = threading.Event()
        self._thread: threading.Thread | None = None
        self.connected = False
        self.fps_measured = 0.0
        self.error = ""
        # idle_fps: frame rate while nobody asks for frames (None = always the full rate, 0 = no frames until woken)
        self.idle_fps = None if idle_fps is None else float(idle_fps)
        self.demand_until = 0.0
        self.wake_t = 0.0
        self._wake_ev = threading.Event()
        self._last_emit = 0.0
        self._fresh_t = 0.0

    # -- to implement
    def _open(self) -> None: ...
    def _read(self) -> np.ndarray | None: ...
    def _close(self) -> None: ...

    def wake(self, seconds: float) -> float:
        """Ask for frames at the full rate for `seconds`; returns the wake instant (pass it to `wait_fresh`)."""
        t = time.time()
        self.demand_until = max(self.demand_until, t + seconds)
        self.wake_t = t
        self._wake_ev.set()
        return t

    def idle(self) -> bool:
        return self.idle_fps is not None and time.time() >= self.demand_until

    def _due(self) -> bool:
        """A frame is due: while woken always, else every 1/idle_fps (the first frame at once)."""
        if self.idle_fps is None or time.time() < self.demand_until or self._last_emit == 0.0:
            return True
        return self.idle_fps > 0 and time.time() >= self._last_emit + 1.0 / self.idle_fps

    def _due_wait(self) -> None:
        """Rendered/replayed sources: sleep (woken early by wake()) until the next frame is due."""
        if self.idle_fps is not None:
            while not self._stop.is_set() and not self._due():
                due = self._last_emit + (1.0 / self.idle_fps if self.idle_fps > 0 else float("inf"))
                self._wake_ev.wait(min(max(due - time.time(), 0.01), 1.0))
                self._wake_ev.clear()
        self._last_emit = time.time()
        self._fresh_t = self._last_emit   # rendered / read from disk now: the content is current

    def start(self) -> "Source":
        self._thread = threading.Thread(target=self._loop, name=f"src-{self.kind}", daemon=True)
        self._thread.start()
        return self

    def stop(self) -> None:
        self._stop.set()
        self._wake_ev.set()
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
                    if self._stop.is_set():
                        break
                    raise IOError("no frame")
                now = time.time()
                if t_last is not None:
                    dt = now - t_last
                    self.fps_measured = 0.9 * self.fps_measured + 0.1 * (1 / dt) if self.fps_measured else 1 / max(dt, 1e-3)
                t_last = now
                with self._lock:
                    self._seq += 1
                    self._frame = Frame(img, now, self._seq, self._fresh_t)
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

    def wait_fresh(self, after: float, timeout: float = 5.0) -> Frame | None:
        """The first frame certainly captured after `after` (a wake instant), or None after `timeout`."""
        end = time.time() + timeout
        with self._lock:
            while self._frame is None or self._frame.t_fresh < after:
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
    DEFAULT_DEPTH = 4   # OpenCV's DEFAULT_V4L_BUFFERS, if the backend does not report the granted count

    def __init__(self, device="/dev/video0", width=3840, height=2160, fps=30, fourcc="MJPG",
                 exposure: float | None = None, focus: float | None = None, gain: float | None = None,
                 wb_temperature: float | None = None, idle_fps: float | None = 1.0):
        super().__init__(idle_fps)
        self.cfg = dict(device=device, width=width, height=height, fps=fps, fourcc=fourcc, exposure=exposure,
                        focus=focus, gain=gain, wb_temperature=wb_temperature)
        self.cap = None
        self.applied: dict = {}
        self.depth = self.DEFAULT_DEPTH
        self._period = 1.0 / float(fps or 30)
        self._starts: collections.deque = collections.deque(maxlen=self.depth + 2)
        self._t_open = 0.0
        self._floor = 0.0

    def _open(self):
        c = self.cfg
        dev = c["device"]
        idx = int(dev.replace("/dev/video", "")) if isinstance(dev, str) and dev.startswith("/dev/video") else dev
        self._t_open = time.time()   # nothing in the queue of a freshly opened device predates this
        cap = cv2.VideoCapture(idx, cv2.CAP_V4L2)
        if not cap.isOpened():
            raise IOError(f"cannot open {dev}")
        cap.set(cv2.CAP_PROP_FOURCC, cv2.VideoWriter_fourcc(*c["fourcc"]))
        cap.set(cv2.CAP_PROP_FRAME_WIDTH, c["width"])
        cap.set(cv2.CAP_PROP_FRAME_HEIGHT, c["height"])
        cap.set(cv2.CAP_PROP_FPS, c["fps"])
        cap.set(cv2.CAP_PROP_BUFFERSIZE, 1)
        granted = int(cap.get(cv2.CAP_PROP_BUFFERSIZE) or 0)   # the driver may grant more (or fewer) buffers
        self.depth = granted if granted > 0 else self.DEFAULT_DEPTH
        self._starts = collections.deque(maxlen=self.depth + 2)
        self._floor = self._t_open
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

    def _grab_fresh(self) -> float:
        """One grab (DQBUF, no decode); returns the time the dequeued picture was certainly captured after."""
        t0 = time.time()
        if not self.cap.grab():
            raise IOError("grab failed")
        t1 = time.time()
        self._starts.append(t0)
        fresh = self._t_open
        if len(self._starts) == self._starts.maxlen:   # count rule: depth older pictures + 1 in flight
            fresh = max(fresh, self._starts[0])
        if t1 - t0 >= 0.5 * self._period:              # it had to wait: the queue was empty when it started
            fresh = max(fresh, t0 - self._period)
        self._floor = fresh = max(fresh, self._floor)  # FIFO: a later picture is never older than an earlier one
        return fresh

    def _read(self):
        # drain at the device's rate at all times (grab only), decode when a frame is due (idle: 1/idle_fps)
        while not self._stop.is_set():
            fresh = self._grab_fresh()
            if self._due():
                ok, img = self.cap.retrieve()
                self._last_emit = time.time()
                self._fresh_t = fresh
                return img if ok else None
        return None

    def _close(self):
        if self.cap is not None:
            self.cap.release()
            self.cap = None

    def status(self) -> dict:
        s = super().status()
        s["controls_applied"] = self.applied
        s["queue_depth"] = self.depth
        if self.cap is not None:
            s["actual"] = {"exposure": self.cap.get(cv2.CAP_PROP_EXPOSURE), "focus": self.cap.get(cv2.CAP_PROP_FOCUS),
                           "auto_exposure": self.cap.get(cv2.CAP_PROP_AUTO_EXPOSURE)}
        return s


class UrlSource(Source):
    """Network stream: RTSP/HTTP MJPEG (e.g. a smartphone IP-camera app; spec 1.7 prototype).

    Idle: disconnected (an under-read stream lags by seconds); every 1/idle_fps s a probe connects for one frame.
    Woken: (re)connected after the wake instant and read at full rate, so every frame delivered is fresh."""
    kind = "url"

    def __init__(self, url: str, idle_fps: float | None = 1.0 / 30):
        super().__init__(idle_fps)
        self.url = url
        self.cap = None
        self._t_open = 0.0
        self.parked = False

    def _open(self):
        self._connect()

    def _connect(self):
        self._close()
        t = time.time()
        cap = cv2.VideoCapture(self.url, cv2.CAP_FFMPEG)
        if not cap.isOpened():
            raise IOError(f"cannot open stream {self.url}")
        self.cap, self._t_open, self.parked = cap, t, False

    def _read(self):
        while not self._stop.is_set():
            if self.idle_fps is not None and self.idle():
                if self.cap is not None and self._last_emit > 0.0:   # idle: let go of the stream
                    self._close()
                    self.parked = True
                if not self._due():
                    self._wake_ev.wait(1.0)
                    self._wake_ev.clear()
                    continue
                self._connect()                                       # probe: one frame for /health, then park
            elif self.cap is None or self._t_open < self.wake_t:
                self._connect()                                       # woken: a connection newer than the wake
            ok, img = self.cap.read()
            if not ok:
                return None
            self._last_emit = time.time()
            self._fresh_t = self._t_open
            return img
        return None

    def _close(self):
        if self.cap is not None:
            self.cap.release()
            self.cap = None

    def status(self) -> dict:
        s = super().status()
        s["parked"] = self.parked
        if self.parked:
            s["connected"] = not self.error   # parked on purpose; the last probe decides
        return s


class ReplaySource(Source):
    """Directory of images (sorted) or a video file, paced at `fps`."""
    kind = "replay"

    CACHE_BYTES = 1 << 30   # decoded images kept in memory (a 4K BGR frame is 25 MB; the simulations replay 1–8)

    def __init__(self, path: str, fps: float = 10.0, loop: bool = True, idle_fps: float | None = 1.0):
        super().__init__(idle_fps)
        self.path, self.fps, self.loop = path, fps, loop
        self.files: list[str] = []
        self.i = 0
        self.cap = None
        self._next_t = 0.0
        self._cache: dict[int, np.ndarray] = {}
        self._cache_bytes = 0
        self.decodes = 0   # images decoded so far (tests: a cached directory is decoded once per image)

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

    def _image(self, i: int) -> np.ndarray | None:
        img = self._cache.get(i)
        if img is None:
            img = cv2.imread(self.files[i], cv2.IMREAD_COLOR)
            self.decodes += 1
            if img is not None and self._cache_bytes + img.nbytes <= self.CACHE_BYTES:
                img.flags.writeable = False   # shared by every frame that shows it: consumers must copy to draw
                self._cache[i] = img
                self._cache_bytes += img.nbytes
        return img

    def _pace(self):
        now = time.time()
        if self._next_t > now:
            time.sleep(self._next_t - now)
        self._next_t = max(now, self._next_t) + 1.0 / self.fps

    def _read(self):
        self._due_wait()
        self._pace()
        if self.files:
            if self.i >= len(self.files):
                if not self.loop:
                    self._stop.wait(1.0)
                    return self._frame.image if self._frame else None
                self.i = 0
            img = self._image(self.i)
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
        # idle_fps: frame rate while nobody scans (dev instance: keeps the CPU low); wake() switches to fps
        super().__init__(idle_fps)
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
        self._due_wait()
        now = time.time()
        if self._next_t > now:
            time.sleep(self._next_t - now)
        self._next_t = max(now, self._next_t) + 1.0 / self.fps
        scene, pose, _ = S.frame_scene(self.setup, self._k, self._rng)
        self._k += 1
        return self.renderer.render(scene, pose, self.setup.pipe, self._rng)


def make_source(cfg: dict) -> Source:
    kind = cfg.get("kind", "synthetic")
    # idle_fps: absent = the source's default (1 fps for v4l2/url/replay), null = always the full rate
    if kind == "v4l2":
        keys = ("device", "width", "height", "fps", "fourcc", "exposure", "focus", "gain", "wb_temperature", "idle_fps")
        return V4L2Source(**{k: cfg[k] for k in keys if k in cfg})
    if kind == "url":
        return UrlSource(cfg["url"], cfg.get("idle_fps", 1.0 / 30))
    if kind == "replay":
        return ReplaySource(cfg["path"], float(cfg.get("fps", 10)), bool(cfg.get("loop", True)), cfg.get("idle_fps", 1.0))
    if kind == "synthetic":
        return SyntheticSource(cfg.get("scenario", "nominal_95"), int(cfg.get("seed", 1)), float(cfg.get("fps", 4.0)),
                               int(cfg.get("ss", 2)), cfg.get("screen_mode"), float(cfg.get("scale", 1.0)),
                               cfg.get("placement"), cfg.get("idle_fps"))
    raise ValueError(f"unknown source kind {kind}")
