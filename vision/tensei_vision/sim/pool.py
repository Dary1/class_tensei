"""Worker pool for the accuracy sweeps that never outlives its parent (REQ-0017, audit minor finding 5).

The final audit found three sweep workers still running ~13 h after their parent had died (re-parented to init,
~1.8 GB). Every worker started here
  * asks the kernel to SIGKILL it when the parent dies (Linux `prctl(PR_SET_PDEATHSIG)`), and
  * runs a watchdog thread that exits the worker as soon as its parent pid changes (any OS; also covers the race of
    the parent dying before `prctl` ran);
and `sweep_pool()` shuts the pool down (queued tasks cancelled, live workers killed) when the block is left by an
exception, Ctrl-C or SIGTERM (the CLI turns SIGTERM into SystemExit).
"""
from __future__ import annotations

import contextlib
import multiprocessing as mp
import os
import signal
import sys
import threading
import time
from concurrent.futures import ProcessPoolExecutor

PR_SET_PDEATHSIG = 1


def _die_with_parent(parent_pid: int, poll_s: float = 0.5) -> None:
    """Pool initializer: run inside each worker before any task."""
    if sys.platform.startswith("linux"):
        try:
            import ctypes
            ctypes.CDLL(None, use_errno=True).prctl(PR_SET_PDEATHSIG, int(signal.SIGKILL), 0, 0, 0)
        except (OSError, AttributeError):
            pass

    def watch() -> None:
        while True:
            if os.getppid() != parent_pid:
                os._exit(70)
            time.sleep(poll_s)

    if os.getppid() != parent_pid:
        os._exit(70)
    threading.Thread(target=watch, name="die-with-parent", daemon=True).start()


def make_pool(workers: int) -> ProcessPoolExecutor:
    return ProcessPoolExecutor(workers, mp_context=mp.get_context("spawn"), initializer=_die_with_parent,
                               initargs=(os.getpid(),))


def _kill_workers(pool: ProcessPoolExecutor) -> None:
    for p in list((getattr(pool, "_processes", None) or {}).values()):
        with contextlib.suppress(Exception):
            if p.is_alive():
                p.kill()


@contextlib.contextmanager
def sweep_pool(workers: int):
    pool = make_pool(workers)
    ok = False
    try:
        yield pool
        ok = True
    finally:
        if ok:
            pool.shutdown(wait=True)
        else:
            _kill_workers(pool)
            pool.shutdown(wait=False, cancel_futures=True)


def term_as_exit() -> None:
    """Make SIGTERM unwind the stack (finally blocks, pool shutdown) instead of killing the process outright."""
    def _h(signum, _frame):
        raise SystemExit(128 + signum)
    signal.signal(signal.SIGTERM, _h)
