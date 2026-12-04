#!/usr/bin/env python3
"""Driver for the teardown tests (REQ-0025), shaped like semester.py: supervises itself, starts a simulation instance
through tools/semester/instance.sh (the REAL vision service and Xvfb) plus an "escapee" — a helper that double-forks,
calls setsid, ignores SIGTERM and drops the instance tag, i.e. one that no pid file or process group finds — then
ends as told and stops the instance in `finally`.

  leak_driver.py --run DIR --mode success|failure|hang
Writes DIR/ready ({"driver": pid, "escapee": pid}) once everything is up. Env: VISION_PORT, DISPLAY_NUM, VISION_DIR.
"""
from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[2]
sys.path.insert(0, str(HERE.parent))
import supervise  # noqa: E402

ESCAPE = r"""
import os, signal, sys, time
if os.fork():
    os._exit(0)
os.setsid()
if os.fork():
    os._exit(0)
signal.signal(signal.SIGTERM, signal.SIG_IGN)
signal.signal(signal.SIGHUP, signal.SIG_IGN)
open(sys.argv[1], "w").write(str(os.getpid()))
while True:
    time.sleep(1)
"""


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--run", required=True)
    ap.add_argument("--mode", choices=("success", "failure", "hang"), required=True)
    a = ap.parse_args()
    run = Path(a.run).resolve()
    supervise.ensure_supervised("leaktest-" + run.name)
    supervise.raise_on_signals()
    inst = ["bash", str(REPO / "tools/semester/instance.sh")]
    try:
        for c in ("start-vision", "start-xvfb"):
            r = subprocess.run([*inst, c, str(run)], capture_output=True, text=True, timeout=120)
            if r.returncode != 0:
                print(f"{c} failed: {r.stdout} {r.stderr}", file=sys.stderr)
                return 2
        env = {k: v for k, v in os.environ.items() if k != "CT_SIM_INSTANCE"}
        subprocess.run([sys.executable, "-c", ESCAPE, str(run / "escapee.pid")], env=env, timeout=10)
        for _ in range(50):
            if (run / "escapee.pid").exists() and (run / "escapee.pid").read_text():
                break
            time.sleep(0.1)
        (run / "ready").write_text(json.dumps({"driver": os.getpid(), "escapee": int((run / "escapee.pid").read_text())}))
        print("ready", flush=True)
        if a.mode == "failure":
            raise RuntimeError("driver failed on purpose")
        if a.mode == "hang":
            while True:
                time.sleep(1)
        return 0
    finally:
        r = subprocess.run([*inst, "stop", str(run)], capture_output=True, text=True, timeout=120)
        print("instance stop:", r.returncode, (r.stdout + r.stderr).strip(), flush=True)


if __name__ == "__main__":
    sys.exit(main())
