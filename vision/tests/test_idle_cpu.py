"""REQ-0025: an idle vision service uses ~0 % CPU.

The REQ-0021 semester simulation left its vision service running with a replay source (one 4K PNG, 8 fps, loop): it
decoded that PNG 8 times a second for three days (one full core) with nobody asking for frames. Sources now deliver at
an idle rate until a consumer wakes them, live devices drain without decoding, and a replay directory is decoded once.
"""
from __future__ import annotations

import json
import os
import socket
import subprocess
import sys
import time
import urllib.request
from pathlib import Path

import cv2
import numpy as np
import pytest

from tensei_vision import sources as S

VISION = Path(__file__).resolve().parents[1]


def _frames(src, seconds: float) -> int:
    f0 = src.latest()
    s0 = f0.seq if f0 else 0
    time.sleep(seconds)
    f1 = src.latest()
    return (f1.seq if f1 else 0) - s0


def _png_dir(tmp_path: Path, n: int, w: int = 320, h: int = 180) -> Path:
    d = tmp_path / "frames"
    d.mkdir()
    rng = np.random.default_rng(1)
    for i in range(n):
        cv2.imwrite(str(d / f"frame_{i:03d}.png"), rng.integers(0, 255, (h, w, 3), dtype=np.uint8))
    return d


def test_replay_directory_is_decoded_once(tmp_path):
    src = S.ReplaySource(str(_png_dir(tmp_path, 2)), fps=40, loop=True, idle_fps=None).start()
    try:
        assert src.wait_newer(0, timeout=5) is not None
        n = _frames(src, 1.0)
        assert n >= 15, n                      # full rate, looping over the two images
        assert src.decodes == 2, src.decodes   # ... decoded once each
        with pytest.raises(ValueError):        # the cached image is shared: read-only
            src.latest().image[0, 0, 0] = 1
    finally:
        src.stop()


def test_replay_idles_until_woken(tmp_path):
    src = S.ReplaySource(str(_png_dir(tmp_path, 1)), fps=20, loop=True).start()   # default idle_fps 1
    try:
        f = src.wait_newer(0, timeout=5)
        assert f is not None
        assert _frames(src, 2.5) <= 4          # idle: ~1 frame per second, not 20
        src.wake(1.5)
        g = src.wait_newer(src.latest().seq, timeout=1.0)
        assert g is not None                   # a wake is served at once (no wait for the idle period)
        assert _frames(src, 1.0) >= 10         # woken: the full rate
    finally:
        src.stop()


class _FakeCap:
    """cv2.VideoCapture stand-in: a 30 fps device; counts grab() (cheap, blocks one frame) and decodes (retrieve)."""

    def __init__(self, *a, **k):
        self.grabs = 0
        self.reads = 0
        _FakeCap.last = self

    def isOpened(self):
        return True

    def set(self, *a):
        return True

    def get(self, *a):
        return 0.0

    def grab(self):
        time.sleep(1 / 30)
        self.grabs += 1
        return True

    def retrieve(self):
        self.reads += 1                        # the decode
        return True, np.zeros((4, 4, 3), np.uint8)

    def read(self):
        self.grab()
        return self.retrieve()

    def release(self):
        pass


def test_v4l2_idle_drains_without_decoding(monkeypatch):
    monkeypatch.setattr(S.cv2, "VideoCapture", _FakeCap)
    src = S.V4L2Source("/dev/video9").start()   # default idle_fps 1
    try:
        assert src.wait_newer(0, timeout=5) is not None
        time.sleep(2.0)
        cap = _FakeCap.last
        r0, g0 = cap.reads, cap.grabs
        assert r0 <= 4, r0                      # decoded ~1/s while idle
        assert g0 >= 30, g0                     # ... but the device is drained at its own rate
        src.wake(1.0)
        time.sleep(1.0)
        assert cap.reads - r0 >= 15             # woken: every frame decoded
        assert src.status()["error"] == ""
    finally:
        src.stop()


def test_make_source_idle_defaults():
    assert S.make_source({"kind": "replay", "path": "/nonexistent"}).idle_fps == 1.0
    assert S.make_source({"kind": "replay", "path": "/nonexistent", "idle_fps": None}).idle_fps is None
    assert S.make_source({"kind": "v4l2"}).idle_fps == 1.0
    assert S.make_source({"kind": "url", "url": "rtsp://x", "idle_fps": 0.5}).idle_fps == 0.5
    assert S.make_source({"kind": "synthetic"}).idle_fps is None


# ---------------------------------------------------------------------------------------------- the service process

def _cpu_s(pid: int) -> float:
    f = Path(f"/proc/{pid}/stat").read_text().rsplit(")", 1)[1].split()
    return (int(f[11]) + int(f[12])) / os.sysconf("SC_CLK_TCK")


def _free_port() -> int:
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def _req(url: str, method: str = "GET", body: dict | None = None, timeout: float = 20):
    data = json.dumps(body).encode() if body is not None else None
    r = urllib.request.Request(url, data=data, method=method, headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(r, timeout=timeout) as resp:
        return resp.read()


@pytest.mark.e2e
@pytest.mark.skipif(not Path("/proc/self/stat").exists(), reason="needs /proc (Linux) to measure the process CPU")
def test_idle_service_uses_no_cpu(tmp_path):
    """The simulation's setup: `serve` with a replay of one 4K PNG at 8 fps; driven (snapshot = woken), then left
    idle. Before REQ-0025 the idle service used ~100 % of a core; the bound here is 3 % (measured: ~0)."""
    d = tmp_path / "frames"
    d.mkdir()
    rng = np.random.default_rng(2)
    img = rng.integers(0, 255, (2160, 3840, 3), dtype=np.uint8)   # incompressible: a slow decode, like a 4K render
    cv2.imwrite(str(d / "frame_000.png"), img)
    port = _free_port()
    base = f"http://127.0.0.1:{port}"
    env = {**os.environ, "TENSEI_VISION_STATE": str(tmp_path / "state")}
    p = subprocess.Popen([sys.executable, "-m", "tensei_vision", "serve", "--port", str(port), "--state", str(tmp_path / "state")],
                         cwd=VISION, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, start_new_session=True)
    try:
        for _ in range(120):
            try:
                _req(base + "/health", timeout=2)
                break
            except Exception:
                assert p.poll() is None, "vision service exited"
                time.sleep(0.5)
        _req(base + "/config/source", "PUT", {"kind": "replay", "path": str(d), "fps": 8, "loop": True})
        for _ in range(80):
            if json.loads(_req(base + "/health"))["source"].get("last_frame_age_s") is not None:
                break
            time.sleep(0.25)
        snap = _req(base + "/debug/snapshot?annotate=0&scale=0.1")   # driven: woken, a fresh frame
        assert snap[:2] == b"\xff\xd8"
        time.sleep(12)                                               # the 10 s wake of the snapshot runs out
        # timing-ok: CPU share of an idle process, an upper bound — foreign load only lowers it (measured ~0 %, bound 3 %)
        c0, t0 = _cpu_s(p.pid), time.time()
        time.sleep(10)
        cpu = (_cpu_s(p.pid) - c0) / (time.time() - t0) * 100
        print(f"idle vision service: {cpu:.2f} % CPU")
        assert cpu < 3.0, f"idle vision service uses {cpu:.1f} % CPU"
        h = json.loads(_req(base + "/health"))
        assert h["ok"] and h["source"].get("idle") is True, h      # idle, and healthy with the older frame
    finally:
        p.terminate()
        try:
            p.wait(10)
        except subprocess.TimeoutExpired:
            p.kill()
            p.wait(5)
