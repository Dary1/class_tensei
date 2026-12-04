"""REQ-0028: throwaway test instances take free ports and X displays (tools/proc/free.py)."""
from __future__ import annotations

import os
import socket
import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
import free  # noqa: E402


def _listen():
    s = socket.socket()
    s.bind(("127.0.0.1", 0))
    s.listen(1)
    return s, s.getsockname()[1]


def test_free_port_keeps_a_free_preference():
    s, p = _listen()
    s.close()
    assert free.free_port(p) == p


def test_busy_port_is_skipped():
    s, p = _listen()          # someone else's service on the preferred port
    try:
        q = free.free_port(p)
        assert q != p and free.port_free(q)
        out = subprocess.run([sys.executable, str(HERE.parent / "free.py"), "port", str(p)], capture_output=True,
                             text=True, timeout=30)
        assert out.returncode == 0 and int(out.stdout) != p
    finally:
        s.close()


def test_display_lock_of_a_live_process_is_busy_and_a_stale_one_is_not(tmp_path):
    lock, sock = str(tmp_path / "X{}-lock"), str(tmp_path / "X{}")
    Path(lock.format(50)).write_text(f"{os.getpid():>10}\n")        # live owner (this test)
    gone = subprocess.Popen([sys.executable, "-c", "pass"])
    gone.wait(30)
    Path(lock.format(51)).write_text(f"{gone.pid:>10}\n")           # its owner has exited: a stale lock
    Path(sock.format(52)).write_text("")                              # a socket without a lock
    assert not free.display_free(50, lock, sock)
    assert free.display_free(51, lock, sock)
    assert not free.display_free(52, lock, sock)
    assert free.free_display(50, lock_fmt=lock, sock_fmt=sock) == 51
    assert free.free_display(52, lock_fmt=lock, sock_fmt=sock) == 53


def test_usage_error():
    out = subprocess.run([sys.executable, str(HERE.parent / "free.py"), "nope", "x"], capture_output=True, text=True,
                         timeout=30)
    assert out.returncode == 2
