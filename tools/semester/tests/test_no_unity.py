"""REQ-0026: `semester.py --no-unity` runs the daily sequence with tools/Tensei.FakeCabinet as the cabinet.

Before REQ-0026 the mode started no cabinet at all, so the first scan waited for the Unity player (UNITY_OFFLINE) until
the day timed out. This smoke run (setup, lesson 3, the first school day, lesson 4) must publish the first wave with the
cabinet's hash check, read all 25 pieces through the real vision service, and leave nothing running.

Runs only with CT_SEMESTER_SMOKE=1 (test_all --e2e, step semester-smoke: ~3 min, needs Forgejo with the sandbox repo
class/tensei-sim of an earlier full run, the private repo and the toolchains of devserver).
"""
from __future__ import annotations

import json
import os
import shutil
import socket
import subprocess
import sys
import tempfile
from pathlib import Path

import pytest

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[2]
STATE = Path(os.environ.get("CLASS_TENSEI_STATE", str(Path.home() / "class_tensei_state")))
VPY = STATE / "venvs/vision/bin/python"

pytestmark = pytest.mark.skipif(os.environ.get("CT_SEMESTER_SMOKE") != "1",
                                reason="semester smoke run: set CT_SEMESTER_SMOKE=1 (test_all --e2e step semester-smoke)")

EXPECTED_FAIL = {"semester.cleared_within_limit"}   # one school day cannot clear the season


def _free_port() -> int:
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def test_semester_no_unity_smoke():
    sys.path.insert(0, str(REPO / "tools" / "forgejo"))
    import fj
    if not fj.admin().exists("/repos/class/tensei-sim"):
        pytest.skip("no sandbox repo class/tensei-sim on Forgejo (run one full semester first)")
    run = Path(tempfile.mkdtemp(prefix="smoke-nounity-", dir=STATE / "sim"))
    env = {**os.environ, "SIM_PORT": str(_free_port()), "VISION_PORT": str(_free_port()), "VISION_DIR": str(REPO / "vision")}
    try:
        r = subprocess.run([str(VPY), str(REPO / "tools/semester/semester.py"), "--run", str(run), "--no-unity",
                            "--reuse-repo", "--max-days", "1"], env=env, capture_output=True, text=True, timeout=1500)
        rep = json.loads((run / "report.json").read_text(encoding="utf-8"))
        bad = [c for c in rep["checks"] if not c["ok"] and c["name"] not in EXPECTED_FAIL]
        assert not bad, json.dumps(bad, ensure_ascii=False)[:2000] + r.stdout[-1500:]
        day1 = rep["days"][0]
        assert day1["status"] == "published" and day1["unity_hash_ok"] == 1 and not day1["fallback_used"], day1
        assert day1["pos_err_mm"]["n"] == 25 and day1["pos_err_mm"]["max"] <= 5.0, day1["pos_err_mm"]
        names = {c["name"] for c in rep["checks"] if c["ok"]}
        assert {"setup.fakecabinet_connected", "day.cabinet_hash_ok", "teardown.nothing_left"} <= names
        assert r.returncode == 1   # only the expected "not cleared after 1 day" check failed
        left = subprocess.run(["bash", str(REPO / "tools/semester/instance.sh"), "verify", str(run)], capture_output=True,
                              text=True, timeout=60)
        assert left.returncode == 0, left.stdout + left.stderr
    finally:
        shutil.rmtree(run, ignore_errors=True)
