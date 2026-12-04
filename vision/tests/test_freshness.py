"""REQ-0026: no picture captured before a request reaches a scan, calibration capture, mount check or snapshot.

Stand-ins with the behaviour that matters (OpenCV 5.x `cap_v4l.cpp`, `cap_ffmpeg_impl.hpp`; see sources.py):
- `FifoCam`: a UVC device behind OpenCV's V4L2 backend — a 30 fps producer filling a bounded FIFO of driver buffers
  (drops NEW frames when no buffer is queued), `grab()` = QBUF of the held buffer + DQBUF of the oldest filled one
  (blocks until one is filled), `retrieve()` = decode + QBUF; the driver grants at least `min_buffers`; every picture
  carries its capture time (exposure start, 30 ms before it is filled).
- `MjpegServer`: a live HTTP multipart-MJPEG camera (like a smartphone IP-camera app) whose JPEGs carry the time they
  were taken; an unread client backs up in the socket buffers (the producer blocks), exactly like a real stream.
A test passes only if every frame a consumer gets was captured at or after the request instant.
timing-ok-file: the stand-ins are real-time devices that stamp each picture with the wall clock; freshness is asserted
causally (capture time >= request instant); the latency and CPU bounds are measured under a one-core CPU throttle
(REQ-0029 inventory #6, 80-test-strategy §8).
"""
from __future__ import annotations

import collections
import http.server
import os
import socket
import socketserver
import threading
import time

import cv2
import numpy as np
import pytest

from tensei_vision import sources as S
from tensei_vision.service import VisionService

EXPOSURE_S = 0.03


# ---------------------------------------------------------------------------------------------- timestamped pictures

def stamp(t: float, h: int = 64, w: int = 128) -> np.ndarray:
    """A picture carrying `t` as 64 big black/white blocks (survives JPEG)."""
    bits = np.unpackbits(np.frombuffer(np.float64(t).tobytes(), np.uint8))
    img = np.zeros((h, w, 3), np.uint8)
    bh, bw = h // 4, w // 16
    for k, b in enumerate(bits):
        r, c = divmod(k, 16)
        img[r * bh:(r + 1) * bh, c * bw:(c + 1) * bw] = 255 if b else 0
    return img


def read_stamp(img: np.ndarray) -> float:
    h, w = img.shape[:2]
    bh, bw = h // 4, w // 16
    g = img if img.ndim == 2 else img[..., 1]
    bits = np.array([g[r * bh + bh // 2, c * bw + bw // 2] > 127 for r in range(4) for c in range(16)], np.uint8)
    return float(np.frombuffer(np.packbits(bits).tobytes(), np.float64)[0])


class FifoCam:
    """cv2.VideoCapture stand-in for a UVC camera on OpenCV's V4L2 backend (bounded FIFO of driver buffers)."""
    fps = 30.0
    min_buffers = 3          # what the driver grants at least (OpenCV asks for CAP_PROP_BUFFERSIZE = 1)
    instances: list = []

    def __init__(self, *a, **k):
        self.n = 4
        self.cv = threading.Condition()
        self.queued = self.n             # buffers queued to the driver (free)
        self.done: collections.deque = collections.deque()   # filled, waiting for DQBUF (oldest first)
        self.held = False
        self.grabs = self.decodes = self.dropped = 0
        self.alive = True
        threading.Thread(target=self._produce, daemon=True).start()
        FifoCam.instances.append(self)

    def _produce(self):
        nxt = time.time()
        while self.alive:
            nxt += 1 / self.fps
            time.sleep(max(0.0, nxt - time.time()))
            with self.cv:
                if self.queued > 0:
                    self.queued -= 1
                    self.done.append(time.time() - EXPOSURE_S)
                    self.cv.notify_all()
                else:
                    self.dropped += 1    # no free buffer: the NEW picture is lost, the old ones stay queued

    def isOpened(self):
        return True

    def set(self, prop, v):
        if prop == cv2.CAP_PROP_BUFFERSIZE:
            with self.cv:
                self.n = max(int(v), self.min_buffers)
                self.queued, self.done, self.held = self.n, collections.deque(), False
        return True

    def get(self, prop):
        return float(self.n) if prop == cv2.CAP_PROP_BUFFERSIZE else 0.0

    def grab(self):
        with self.cv:
            if self.held is not False:
                self.queued += 1
                self.held = False
            if not self.cv.wait_for(lambda: self.done, timeout=10):
                return False
            self.held = self.done.popleft()
            self.grabs += 1
            return True

    def retrieve(self):
        with self.cv:
            t, self.held = self.held, False
            self.queued += 1
            self.decodes += 1
        return True, stamp(t)

    def read(self):
        return (self.grab() and self.retrieve()) or (False, None)

    def release(self):
        self.alive = False


@pytest.fixture()
def fifo(monkeypatch):
    FifoCam.instances = []
    monkeypatch.setattr(S.cv2, "VideoCapture", FifoCam)
    yield FifoCam


def _v4l2(idle_fps=1.0):
    return S.V4L2Source("/dev/video9", fps=30, idle_fps=idle_fps).start()


# ----------------------------------------------------------------------------------------- (a) the stand-in has teeth

def test_standin_holds_stale_pictures_for_a_slow_reader(fifo):
    """Reading the device once a second (no draining) gets pictures that are ~depth/fps … seconds old: the risk."""
    cam = FifoCam()
    cam.set(cv2.CAP_PROP_BUFFERSIZE, 1)
    try:
        cam.read()
        time.sleep(2.0)                          # idle: the driver queue filled up and then dropped NEW pictures
        t_req = time.time()
        ok, img = cam.read()                     # what a naive "read after the request" returns
        assert ok and read_stamp(img) < t_req - 1.5, "the stand-in must model a queue of OLD pictures"
    finally:
        cam.release()


def test_naive_latest_after_wake_is_stale(fifo):
    """Taking the latest decoded frame right after a wake (what snapshot did before REQ-0026) is a stale picture."""
    src = _v4l2()
    try:
        assert src.wait_newer(0, timeout=5)
        time.sleep(1.5)
        t_w = src.wake(5.0)
        assert read_stamp(src.latest().image) < t_w     # the idle frame (≤ 1 s old) is still the latest
    finally:
        src.stop()


# ------------------------------------------------------------------------------- (b) the fixed path never is stale

def _check_fresh_after_idle(src, idle_s: float, trials: int = 3) -> list[float]:
    lat = []
    for _ in range(trials):
        time.sleep(idle_s)
        t_w = src.wake(2.0)
        f = src.wait_fresh(t_w, timeout=5)
        assert f is not None, "no fresh frame"
        assert read_stamp(f.image) >= t_w, f"stale picture: captured {t_w - read_stamp(f.image):.3f} s before the wake"
        g = src.wait_newer(f.seq, timeout=2)               # and every later one
        assert g is not None and read_stamp(g.image) >= t_w
        lat.append(time.time() - t_w)
        time.sleep(2.1)                                    # back to idle
    return lat


@pytest.mark.parametrize("buffers", [1, 4, 8])
def test_v4l2_fresh_after_1s_idle(fifo, buffers):
    FifoCam.min_buffers = buffers
    src = _v4l2()
    try:
        assert src.wait_newer(0, timeout=5)
        lat = _check_fresh_after_idle(src, 1.0, trials=4)
        assert src.depth == buffers
        assert max(lat) <= (buffers + 3) / 30 + 0.25, lat  # (c) ≈ depth+2 frames, far inside the scan budget
    finally:
        FifoCam.min_buffers = 3
        src.stop()


def test_v4l2_fresh_after_60s_idle(fifo):
    src = _v4l2()
    try:
        assert src.wait_newer(0, timeout=5)
        _check_fresh_after_idle(src, 60.0, trials=1)
    finally:
        src.stop()


@pytest.mark.longidle
def test_v4l2_fresh_after_10min_idle(fifo):
    src = _v4l2()
    try:
        assert src.wait_newer(0, timeout=5)
        _check_fresh_after_idle(src, 600.0, trials=1)
    finally:
        src.stop()


def test_service_consumers_only_see_fresh_pictures(fifo, tmp_path, monkeypatch):
    """Through VisionService: snapshot, calibration capture, mount check and a scan get only post-request pictures,
    and the scan's first fresh frame arrives well inside its budget (c)."""
    svc = VisionService(tmp_path / "state", start_source=False)
    svc.source = _v4l2()
    seen: list[tuple[float, float]] = []      # (request instant, capture time) of every picture a consumer analysed
    req = {"t": 0.0}

    class Det:
        fiducials, pieces = [], []

    def detect(img):
        seen.append((req["t"], read_stamp(img)))
        return Det()

    monkeypatch.setattr(svc.detector, "detect", detect)
    try:
        assert svc.source.wait_newer(0, timeout=5)
        from tensei_vision import calib
        monkeypatch.setattr(calib, "detect_view", lambda img, kind, pitch: seen.append((req["t"], read_stamp(img))))
        from tensei_vision.geometry import Intrinsics
        svc.set_intrinsics(Intrinsics(np.array([[100.0, 0, 64], [0, 100.0, 32], [0, 0, 1]]), np.zeros(5), 128, 64))
        for call in ("snapshot", "capture", "mount", "scan"):
            time.sleep(1.5)
            req["t"] = time.time()
            if call == "snapshot":
                f = svc._fresh_frame(10.0)
                seen.append((req["t"], read_stamp(f.image)))
            elif call == "capture":
                svc.capture_calibration()
            elif call == "mount":
                svc.mount_check(frames=3)
            else:
                r = svc.scan_blocking({"expected_ids": [1, 2], "settle_s": 0.0, "board_timeout_s": 1.0, "duration_s": 1.0})
                assert r["error_code"] == "BOARD_NOT_FOUND"
                assert time.time() - req["t"] <= 0.0 + 1.0 + 1.0 + 2.0 + 0.5   # settle + board + duration + 2 s
        assert seen and all(c >= t for t, c in seen), [(round(t - c, 3)) for t, c in seen if c < t]
    finally:
        svc.close()


def _thread_cpu_s(th: threading.Thread) -> float:
    f = open(f"/proc/self/task/{th.native_id}/stat").read().rsplit(")", 1)[1].split()
    return (int(f[11]) + int(f[12])) / os.sysconf("SC_CLK_TCK")


@pytest.mark.skipif(not os.path.exists("/proc/self/task"), reason="needs /proc")
def test_v4l2_idle_cpu_of_the_draining_thread(fifo):
    """(d) the source thread drains 30 grabs/s and decodes 1/s while idle: its own CPU stays near zero."""
    src = _v4l2()
    try:
        assert src.wait_newer(0, timeout=5)
        time.sleep(1.0)
        c0, t0 = _thread_cpu_s(src._thread), time.time()
        time.sleep(10)
        pct = (_thread_cpu_s(src._thread) - c0) / (time.time() - t0) * 100
        cam = FifoCam.instances[-1]
        print(f"v4l2 source thread while idle: {pct:.2f} % CPU, {cam.grabs} grabs, {cam.decodes} decodes, {cam.dropped} dropped")
        assert pct < 2.0
        assert cam.dropped <= 3          # drained at the device's rate: the driver never had to drop pictures
    finally:
        src.stop()


# ---------------------------------------------------------------------------------------------------- url sources

class _Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a):
        pass

    def do_GET(self):
        self.send_response(200)
        self.send_header("Content-Type", "multipart/x-mixed-replace; boundary=frame")
        self.end_headers()
        self.server.clients += 1
        nxt = time.time()
        try:
            while self.server.alive:
                nxt += 1 / 30
                time.sleep(max(0.0, nxt - time.time()))
                ok, jpg = cv2.imencode(".jpg", stamp(time.time() - EXPOSURE_S, 96, 192), [cv2.IMWRITE_JPEG_QUALITY, 90])
                self.wfile.write(b"--frame\r\nContent-Type: image/jpeg\r\nContent-Length: %d\r\n\r\n" % len(jpg) + jpg.tobytes() + b"\r\n")
        except (BrokenPipeError, ConnectionResetError):
            pass


class MjpegServer(socketserver.ThreadingMixIn, http.server.HTTPServer):
    daemon_threads = True
    allow_reuse_address = True

    def __init__(self):
        super().__init__(("127.0.0.1", 0), _Handler)
        self.alive, self.clients = True, 0
        self.url = f"http://127.0.0.1:{self.server_address[1]}/video.mjpg"
        threading.Thread(target=self.serve_forever, daemon=True).start()

    def close(self):
        self.alive = False
        self.shutdown()
        self.server_close()


@pytest.fixture()
def mjpeg():
    s = MjpegServer()
    yield s
    s.close()


def test_url_standin_lags_when_under_read(mjpeg):
    """Teeth: a stream read once a second lags — the picture read after a pause was taken long before."""
    cap = cv2.VideoCapture(mjpeg.url, cv2.CAP_FFMPEG)
    try:
        assert cap.isOpened() and cap.read()[0]
        time.sleep(3.0)
        t_req = time.time()
        ok, img = cap.read()
        assert ok and read_stamp(img) < t_req - 1.0, "an under-read stream must lag"
    finally:
        cap.release()


def test_url_parks_while_idle_and_is_fresh_after_wake(mjpeg):
    src = S.UrlSource(mjpeg.url, idle_fps=1 / 30).start()
    try:
        assert src.wait_newer(0, timeout=10)
        time.sleep(3.0)
        assert src.parked and src.cap is None                         # idle: not reading the stream at all
        c0, t0 = _thread_cpu_s(src._thread), time.time()
        time.sleep(5.0)
        pct = (_thread_cpu_s(src._thread) - c0) / (time.time() - t0) * 100
        lat = []
        for _ in range(3):
            t_w = src.wake(1.5)
            f = src.wait_fresh(t_w, timeout=10)
            assert f is not None and read_stamp(f.image) >= t_w, "stale picture after the wake"
            g = src.wait_newer(f.seq, timeout=3)
            assert g is not None and read_stamp(g.image) >= t_w
            lat.append(time.time() - t_w)
            time.sleep(3.0)
        print(f"url source: idle {pct:.2f} % CPU (parked), fresh frame after wake in {max(lat):.2f} s (reconnect)")
        assert pct < 1.0
        assert max(lat) < 5.0      # (c) a reconnect fits the scan budget (settle 1 s + board_timeout 3 s + …)
        assert src.status()["connected"]
    finally:
        src.stop()
