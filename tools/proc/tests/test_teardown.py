"""REQ-0025 leak check: a simulation instance (REAL vision service + Xvfb via tools/semester/instance.sh, plus an
"escapee" that double-forks, setsid's, ignores SIGTERM and drops the instance tag) is ended in every way a run can end —
success, failure, timeout, SIGINT/SIGTERM/SIGHUP of the driver, SIGKILL of the launched driver (the client) and SIGKILL
of the driver process inside its unit — and no process of it may survive within a bounded time.

Needs a systemd user manager (systemd-run --user) and Xvfb: skipped with the reason elsewhere (e.g. the CI container).
"""
from __future__ import annotations

import json
import os
import shutil
import signal
import socket
import subprocess
import sys
import time
from pathlib import Path

import pytest

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[2]
sys.path.insert(0, str(HERE.parent))
import supervise  # noqa: E402

DRIVER = HERE / "leak_driver.py"
INSTANCE = REPO / "tools/semester/instance.sh"
VPY = Path(os.environ.get("CLASS_TENSEI_STATE", str(Path.home() / "class_tensei_state"))) / "venvs/vision/bin/python"
BOUND_S = 45          # every process of the instance is gone within this many seconds of the end
GRACE_S = 8           # supervise --grace for the tests (systemd's SIGKILL after this)


def _systemd_user() -> bool:
    if not shutil.which("systemd-run") or not shutil.which("systemctl"):
        return False
    r = subprocess.run(["systemctl", "--user", "is-system-running"], capture_output=True, text=True, timeout=20)
    return r.stdout.strip() in ("running", "degraded")


pytestmark = [
    pytest.mark.skipif(not Path("/proc/self/environ").exists(), reason="needs Linux /proc"),
    pytest.mark.skipif(not (Path("/proc/self/environ").exists() and _systemd_user()),
                       reason="needs a systemd user manager (systemd-run --user); not available on this host"),
    pytest.mark.skipif(not shutil.which("Xvfb"), reason="needs Xvfb"),
    pytest.mark.skipif(not VPY.exists(), reason="needs the vision venv (~/class_tensei_state/venvs/vision)"),
]


def _free_port() -> int:
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def _free_display() -> int:
    for n in range(150, 250):
        lock = Path(f"/tmp/.X{n}-lock")
        if not lock.exists() and not Path(f"/tmp/.X11-unix/X{n}").exists():
            return n
    raise RuntimeError("no free display number")


def _survivors(run: Path, unit: str, escapee: int | None) -> list[str]:
    pids = set(supervise.tagged("CT_SIM_INSTANCE", str(run))) | set(supervise.tagged(supervise.TAG, unit))
    if escapee and supervise.proc_alive(escapee, None):
        pids.add(escapee)
    return [supervise.describe(p) for p in sorted(pids)]


class Instance:
    def __init__(self, tmp: Path, name: str):
        base = Path(os.environ.get("CLASS_TENSEI_STATE", str(Path.home() / "class_tensei_state"))) / "sim"
        base.mkdir(parents=True, exist_ok=True)
        self.run = Path(__import__("tempfile").mkdtemp(prefix=f"leak-{name}-", dir=base))
        self.env = {**os.environ, "VISION_PORT": str(_free_port()), "DISPLAY_NUM": str(_free_display()),
                    "VISION_DIR": str(REPO / "vision"), "CT_SUPERVISE_GRACE": str(GRACE_S)}
        for k in ("CT_SUPERVISED_UNIT", supervise.SHIM_TAG, "CT_SIM_INSTANCE", "CT_UNSUPERVISED"):
            self.env.pop(k, None)
        self.p: subprocess.Popen | None = None

    def start(self, mode: str, max_sec: int | None = None) -> dict:
        env = dict(self.env)
        if max_sec:
            env["CT_SUPERVISE_MAX_SEC"] = str(max_sec)
        self.p = subprocess.Popen([str(VPY), str(DRIVER), "--run", str(self.run), "--mode", mode], env=env,
                                  stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        self.unit = f"{supervise.PREFIX}{supervise._sanitize('leaktest-' + self.run.name)}-{self.p.pid}"
        ready = self.run / "ready"
        t0 = time.time()   # timing-ok: liveness deadline — an instance normally comes up in seconds
        while not ready.exists():
            if self.p.poll() is not None:
                break
            assert time.time() - t0 < 120, "instance did not come up"
            time.sleep(0.3)
        self.info = json.loads(ready.read_text()) if ready.exists() else {}
        return self.info

    def finish(self, timeout: float = 120) -> tuple[int, str]:
        out, _ = self.p.communicate(timeout=timeout)
        return self.p.returncode, out

    def assert_gone(self) -> float:
        t0 = time.time()   # timing-ok: liveness deadline — processes are normally gone in ~1 s; BOUND_S catches survivors
        while True:
            left = _survivors(self.run, self.unit, self.info.get("escapee"))
            if not left:
                return time.time() - t0
            if time.time() - t0 > BOUND_S:
                pytest.fail(f"{len(left)} process(es) survived {BOUND_S} s: " + "; ".join(left))
            time.sleep(0.5)

    def assert_stop_idempotent(self) -> None:
        r = subprocess.run(["bash", str(INSTANCE), "stop", str(self.run)], env=self.env, capture_output=True, text=True, timeout=120)
        assert r.returncode == 0 and "nothing running" in r.stdout, r.stdout + r.stderr

    def cleanup(self) -> None:
        if self.p and self.p.poll() is None:   # only our own client; the unit is stopped by it
            self.p.kill()
            self.p.wait(30)
        subprocess.run(["systemctl", "--user", "stop", self.unit + ".service"], capture_output=True, timeout=60)
        esc = self.info.get("escapee") if hasattr(self, "info") else None
        if esc and supervise.proc_alive(esc, None) and supervise.environ(esc).get(supervise.TAG) == self.unit:
            os.kill(esc, signal.SIGKILL)       # recorded PID of the escapee this test started (never anything else)
        shutil.rmtree(self.run, ignore_errors=True)


@pytest.fixture()
def inst(tmp_path, request):
    i = Instance(tmp_path, request.node.name.split("[")[-1].rstrip("]")[:12])
    yield i
    i.cleanup()


def _check(i: Instance, rc_ok) -> None:
    gone = i.assert_gone()
    i.assert_stop_idempotent()
    print(f"{i.unit}: rc ok, all processes gone {gone:.1f} s after the end")


def test_success(inst):
    assert inst.start("success")
    rc, out = inst.finish()
    assert rc == 0, out
    _check(inst, rc)


def test_failure(inst):
    assert inst.start("failure")
    rc, out = inst.finish()
    assert rc == 1 and "driver failed on purpose" in out, out
    _check(inst, rc)


def test_timeout(inst):
    assert inst.start("hang", max_sec=25)
    rc, out = inst.finish(timeout=120)
    assert rc not in (0, 70), out        # RuntimeMaxSec stopped the unit: a failure, but no leak (70 = leak)
    _check(inst, rc)


@pytest.mark.parametrize("sig", [signal.SIGINT, signal.SIGTERM, signal.SIGHUP], ids=["sigint", "sigterm", "sighup"])
def test_signal_to_driver(inst, sig):
    assert inst.start("hang")
    inst.p.send_signal(sig)
    rc, out = inst.finish()
    assert rc == 128 + sig, out
    _check(inst, rc)


def test_sigkill_of_launched_driver(inst):
    """The PID the user started (the supervise client) is killed with SIGKILL: the in-unit shim notices and ends all."""
    info = inst.start("hang")
    assert info
    inst.p.kill()
    inst.p.wait(10)
    inst.assert_gone()
    inst.assert_stop_idempotent()


def test_sigkill_of_driver_process(inst):
    """The driver process itself (inside its unit) is killed with SIGKILL: no finally runs; systemd ends the rest."""
    info = inst.start("hang")
    assert supervise.environ(info["driver"]).get(supervise.TAG) == inst.unit
    os.kill(info["driver"], signal.SIGKILL)     # the driver this test started (PID recorded in its ready file)
    rc, out = inst.finish()
    assert rc not in (0, 70), out
    _check(inst, rc)


def test_unsupervised_start_is_refused(tmp_path):
    env = {k: v for k, v in os.environ.items() if k not in ("CT_SUPERVISED_UNIT", "CT_UNSUPERVISED")}
    env["VISION_PORT"] = str(_free_port())
    r = subprocess.run(["bash", str(INSTANCE), "start-vision", str(tmp_path / "run")], env=env, capture_output=True,
                       text=True, timeout=60)
    assert r.returncode == 3 and "refusing" in r.stderr, r.stdout + r.stderr
    assert not supervise.tagged("CT_SIM_INSTANCE", str(tmp_path / "run"))


def test_verify_lists_survivors_and_stop_removes_them(tmp_path):
    run = tmp_path / "run"
    run.mkdir()
    env = {**os.environ, "CT_SIM_INSTANCE": str(run)}
    p = subprocess.Popen([sys.executable, "-c", "import signal,time; signal.signal(signal.SIGTERM, signal.SIG_IGN); time.sleep(300)"],
                         env=env)
    try:
        time.sleep(0.5)
        v = subprocess.run(["bash", str(INSTANCE), "verify", str(run)], capture_output=True, text=True, timeout=60)
        assert v.returncode == 1 and f"pid {p.pid}" in v.stderr, v.stdout + v.stderr
        s = subprocess.run(["bash", str(INSTANCE), "stop", str(run)], capture_output=True, text=True, timeout=120)
        assert s.returncode == 0 and "nothing running" in s.stdout, s.stdout + s.stderr
        p.wait(5)
        s2 = subprocess.run(["bash", str(INSTANCE), "stop", str(run)], capture_output=True, text=True, timeout=120)
        assert s2.returncode == 0, s2.stdout + s2.stderr    # idempotent
    finally:
        if p.poll() is None:
            p.kill()
            p.wait(5)


def test_leftovers_reports_what_a_run_left(tmp_path):
    tag = f"leaktest-{os.getpid()}"
    p = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(120)"], env={**os.environ, "CT_TEST_ALL_RUN": tag},
                         start_new_session=True)
    try:
        time.sleep(0.5)
        found = supervise.leftovers(1e6, [], tag)
        assert [d["pid"] for d in found] == [p.pid] and found[0]["why"] == "left behind by this test run"
    finally:
        p.kill()
        p.wait(5)
    assert not supervise.leftovers(1e6, [], tag)
    # the project's systemd services are never reported, whatever their age
    assert not [d for d in supervise.leftovers(0.0, [], "") if supervise.MANAGED.match(d["unit"])]
