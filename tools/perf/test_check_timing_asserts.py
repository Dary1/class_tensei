"""REQ-0029: the timing scan finds unmarked clock reads in test code and accepts marked ones."""
from __future__ import annotations

import subprocess
import sys
from pathlib import Path

import pytest

sys.path.insert(0, str(Path(__file__).resolve().parent))
import check_timing_asserts as T  # noqa: E402


def _repo(tmp_path: Path, files: dict[str, str]) -> Path:
    for rel, text in files.items():
        p = tmp_path / rel
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(text, encoding="utf-8")
    subprocess.run(["git", "init", "-q", str(tmp_path)], check=True)
    subprocess.run(["git", "-C", str(tmp_path), "add", "-A"], check=True)
    return tmp_path


def test_unmarked_reads_are_found_and_marked_ones_pass(tmp_path):
    root = _repo(tmp_path, {
        "core/tests~/X.Tests/A.cs": 'var sw = Stopwatch.StartNew();\nAssert.Equal("DateTime.Now", n);\n'
                                     '// timing-ok: liveness deadline far above normal\nvar d = DateTime.UtcNow;\n',
        "vision/tests/test_b.py": "import time\nt0 = time.time()\nx = 'time.time()'\n",
        "vision/tests/test_c.py": "# timing-ok-file: simulated camera clock, nothing asserted on durations\nt = time.monotonic()\n",
        "tools/x/tests/run.sh": "t0=$(date +%s)\n",
        "tools/dash/publish_test.py": "now = datetime.now()\n",            # not a test file
        "tests/fixtures/bad/Lucky.cs": "var r = DateTime.Now.Millisecond;\n",  # fixture input of another test
        "unity/Assets/T/Tests/P.cs": "var sw = new Stopwatch();\n",
        "tools/perf/timing_allowlist.txt": "unity/Assets/T/Tests/P.cs dev-machine perf run, never a gate\n",
    })
    found = T.scan(root)
    bad = sorted((f["path"], f["line"]) for f in found if not f["reason"])
    assert bad == [("core/tests~/X.Tests/A.cs", 1), ("tools/x/tests/run.sh", 1), ("vision/tests/test_b.py", 2)]
    ok = {(f["path"], f["line"]) for f in found if f["reason"]}
    assert ok == {("core/tests~/X.Tests/A.cs", 4), ("vision/tests/test_c.py", 2), ("unity/Assets/T/Tests/P.cs", 1)}


@pytest.mark.parametrize("marker", ["# timing-ok: short", "# timing-ok:"])
def test_a_marker_needs_a_reason(tmp_path, marker):
    root = _repo(tmp_path, {"vision/tests/test_d.py": f"t0 = time.time()  {marker}\n"})
    assert [f["line"] for f in T.scan(root) if not f["reason"]] == [1]


def test_this_repository_has_no_unmarked_clock_read():
    assert [f"{f['path']}:{f['line']}" for f in T.scan(Path(__file__).resolve().parents[2]) if not f["reason"]] == []
