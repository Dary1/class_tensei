#!/usr/bin/env python3
"""Free TCP ports and X displays for throwaway test instances on a shared host (REQ-0028).

  free.py port PREFERRED      PREFERRED if 127.0.0.1 can bind it, else the next free port above it (up to +200),
                              else one the OS assigns
  free.py display PREFERRED   PREFERRED if X display :N is free (no lock file of a live process, no socket), else the
                              next free one above it (up to +200)
Prints the number. Another project may start a service on any port at any time: a fixed port in a test runner is a
collision waiting to happen (REQ-0028: a foreign service took 127.0.0.1:8961, the private server of own_server_e2e.sh).
"""
from __future__ import annotations

import os
import socket
import sys
from pathlib import Path

X_LOCK = "/tmp/.X{}-lock"
X_SOCK = "/tmp/.X11-unix/X{}"


def port_free(port: int, host: str = "127.0.0.1") -> bool:
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        try:
            s.bind((host, port))
        except OSError:
            return False
    return True


def free_port(preferred: int, span: int = 200) -> int:
    for p in range(preferred, min(preferred + span, 65535) + 1):
        if port_free(p):
            return p
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def _pid_alive(pid: int) -> bool:
    try:
        os.kill(pid, 0)
    except (ProcessLookupError, OverflowError):
        return False
    except PermissionError:
        return True        # someone else's live process
    return True


def display_free(n: int, lock_fmt: str = X_LOCK, sock_fmt: str = X_SOCK) -> bool:
    lock = Path(lock_fmt.format(n))
    if lock.exists():
        try:
            pid = int("".join(c for c in lock.read_text() if c.isdigit()) or "0")
        except OSError:
            return False   # unreadable lock: someone else's
        # a stale lock (dead owner) and its socket are removed by Xvfb itself when it starts
        return pid > 0 and not _pid_alive(pid)
    return not Path(sock_fmt.format(n)).exists()   # a socket without a lock: some X server we cannot identify


def free_display(preferred: int, span: int = 200, lock_fmt: str = X_LOCK, sock_fmt: str = X_SOCK) -> int:
    for n in range(preferred, preferred + span + 1):
        if display_free(n, lock_fmt, sock_fmt):
            return n
    raise SystemExit(f"no free X display in :{preferred}..:{preferred + span}")


def main(argv=None) -> int:
    a = list(sys.argv[1:] if argv is None else argv)
    if len(a) != 2 or a[0] not in ("port", "display") or not a[1].isdigit():
        print(__doc__.strip().splitlines()[2], file=sys.stderr)
        return 2
    print(free_port(int(a[1])) if a[0] == "port" else free_display(int(a[1])))
    return 0


if __name__ == "__main__":
    sys.exit(main())
