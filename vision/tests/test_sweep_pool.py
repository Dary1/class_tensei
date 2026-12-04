"""REQ-0017: sweep workers never outlive the sweep (the audit found orphaned workers running for ~13 h)."""
import os
import signal
import subprocess
import sys
import textwrap
import time

import pytest

pytestmark = pytest.mark.skipif(not sys.platform.startswith("linux"), reason="process-tree checks use /proc (Linux CI)")

PARENT = textwrap.dedent("""
    import sys, time
    from tensei_vision.sim.pool import make_pool, sweep_pool, term_as_exit

    def busy(pool):
        for _ in range(4):
            pool.submit(time.sleep, 600)
        time.sleep(3)   # workers spawned and busy
        print(" ".join(str(p) for p in pool._processes), flush=True)
        time.sleep(600)

    if sys.argv[1] == "kill":
        busy(make_pool(2))
    else:
        term_as_exit()
        with sweep_pool(2) as pool:
            busy(pool)
""")


def _alive(pid: int) -> bool:
    try:
        with open(f"/proc/{pid}/stat") as f:
            return f.read().split(")")[-1].split()[0] != "Z"
    except (FileNotFoundError, ProcessLookupError):  # the process can vanish while /proc is read (ESRCH)
        return False


def _run(mode: str, stop) -> list[int]:
    env = {**os.environ, "PYTHONPATH": os.path.dirname(os.path.dirname(os.path.abspath(__file__)))}
    p = subprocess.Popen([sys.executable, "-c", PARENT, mode], stdout=subprocess.PIPE, text=True, env=env,
                         start_new_session=True)
    try:
        line = p.stdout.readline()
        pids = [int(x) for x in line.split()]
        assert len(pids) == 2 and all(_alive(x) for x in pids), line
        stop(p)
        p.wait(timeout=30)
        t0 = time.time()   # timing-ok: liveness deadline — workers normally die within a second; 15 s only catches survivors
        while time.time() - t0 < 15 and any(_alive(x) for x in pids):
            time.sleep(0.2)
        return [x for x in pids if _alive(x)]
    finally:
        try:
            os.killpg(p.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass


def test_workers_die_when_the_parent_is_killed():
    """SIGKILL of the sweep (no cleanup code can run): the kernel / watchdog ends the busy workers."""
    assert _run("kill", lambda p: p.send_signal(signal.SIGKILL)) == []


def test_sigterm_shuts_the_pool_down():
    """SIGTERM of the CLI unwinds through sweep_pool(): queued tasks are cancelled and live workers killed."""
    assert _run("term", lambda p: p.send_signal(signal.SIGTERM)) == []
