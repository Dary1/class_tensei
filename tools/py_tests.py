#!/usr/bin/env python3
"""Every Python test of this checkout — discovered, not listed (REQ-0024).

Discovers the test files (`test_*.py`; `*_test.py` when it defines a test) that git tracks or would track (without git:
every file on disk outside build/venv directories), runs all of them outside the --elsewhere directories in ONE pytest
session, and fails when
  - a test fails or errors, or a file cannot be collected;
  - a discovered test file yields no result at all (a script pytest cannot run, a module without a test) — so a new
    test file or directory can never be left out silently: give it a pytest test that skips with a stated reason when
    its inputs (private repo, secrets, Unity, the server state, a live service) are absent;
  - an --elsewhere directory holds no test file (a stale exception).
Skips must state a reason; the step prints the skip count and every reason. Per-directory counts are printed.

  python tools/py_tests.py [--root DIR] [--elsewhere DIR=STEP ...] [--junit OUT.xml] [--json OUT.json] [--list]
                           [-- EXTRA PYTEST ARGS]
"""
from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
from collections import Counter, defaultdict
from pathlib import Path

SKIP_DIRS = {".git", "node_modules", "__pycache__", ".venv", "venv", "site-packages", "bin", "obj", "Library", "Temp",
             ".pytest_cache", "artifacts~"}
RANK = {"passed": 0, "skipped": 1, "failed": 2, "error": 3}


def discover(root: Path) -> list[str]:
    try:
        out = subprocess.run(["git", "-C", str(root), "ls-files", "-z", "--cached", "--others", "--exclude-standard"],
                             capture_output=True, check=True, timeout=60).stdout.decode("utf-8", "surrogateescape")
        paths = sorted({p for p in out.split("\0") if p})
    except (OSError, subprocess.SubprocessError):
        paths = []
        for d, dirs, files in os.walk(root):
            dirs[:] = sorted(x for x in dirs if x not in SKIP_DIRS)
            paths += [(Path(d) / f).relative_to(root).as_posix() for f in files]
    tests = []
    for p in sorted(paths):
        name = p.rsplit("/", 1)[-1]
        if not name.endswith(".py") or not (root / p).is_file():
            continue
        if name.startswith("test_"):
            tests.append(p)
        elif name.endswith("_test.py"):
            text = (root / p).read_text(encoding="utf-8", errors="replace")
            if re.search(r"^\s*(?:async\s+)?def test_|^class Test", text, re.M):
                tests.append(p)
    return tests


class Recorder:
    """Final outcome per test id, skip reasons, and which file each result belongs to."""

    def __init__(self):
        self.outcome: dict[str, str] = {}
        self.reason: dict[str, str] = {}

    def _set(self, nodeid: str, outcome: str, reason: str = ""):
        if not nodeid:
            nodeid = "<session>"
        if RANK[outcome] >= RANK.get(self.outcome.get(nodeid, "passed"), 0) or nodeid not in self.outcome:
            self.outcome[nodeid] = outcome
            if reason:
                self.reason[nodeid] = reason

    @staticmethod
    def _skip_reason(report) -> str:
        lr = report.longrepr
        msg = lr[2] if isinstance(lr, tuple) and len(lr) == 3 else str(lr or "")
        if getattr(report, "wasxfail", None) is not None:
            msg = "xfail: " + str(report.wasxfail)
        return re.sub(r"^Skipped: ", "", msg).strip() or "(no reason given)"

    def pytest_collectreport(self, report):
        if report.failed:
            self._set(report.nodeid, "error")
        elif report.skipped:
            self._set(report.nodeid, "skipped", self._skip_reason(report))

    def pytest_runtest_logreport(self, report):
        if report.failed:
            self._set(report.nodeid, "failed" if report.when == "call" else "error")
        elif report.skipped:
            self._set(report.nodeid, "skipped", self._skip_reason(report))
        elif report.when == "call":
            self._set(report.nodeid, "passed")


def main(argv=None) -> int:
    argv = list(sys.argv[1:] if argv is None else argv)
    extra = []
    if "--" in argv:
        i = argv.index("--")
        argv, extra = argv[:i], argv[i + 1:]
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--root", default=str(Path(__file__).resolve().parent.parent))
    ap.add_argument("--elsewhere", action="append", default=[], metavar="DIR=STEP",
                    help="a directory whose tests another step runs (they are listed, not run here)")
    ap.add_argument("--junit")
    ap.add_argument("--json")
    ap.add_argument("--list", action="store_true")
    a = ap.parse_args(argv)
    root = Path(a.root).resolve()
    elsewhere = {}
    for e in a.elsewhere:
        d, _, step = e.partition("=")
        elsewhere[d.strip("/")] = step or "another step"
    files = discover(root)
    mine, other = [], defaultdict(list)
    for f in files:
        hit = next((d for d in elsewhere if f == d or f.startswith(d + "/")), None)
        (other[hit].append(f) if hit else mine.append(f))
    problems = []
    for d, step in elsewhere.items():
        print(f"elsewhere  {d}: {len(other[d])} test file(s) run by step {step}")
        if not other[d]:
            problems.append(f"--elsewhere {d}: no test file there (stale exception)")
    by_dir = defaultdict(list)
    for f in mine:
        by_dir[f.rsplit("/", 1)[0] if "/" in f else "."].append(f)
    print(f"discovered {len(mine)} test file(s) in {len(by_dir)} director(ies) to run here")
    if a.list:
        for d, fs in sorted(by_dir.items()):
            print(f"  {d}: {', '.join(x.rsplit('/', 1)[-1] for x in fs)}")
        return 1 if problems else 0
    if not mine:
        print("FAIL no test file discovered")
        return 1

    import pytest
    rec = Recorder()
    os.chdir(root)
    args = [*mine, "-q", "-p", "no:cacheprovider", f"--rootdir={root}", "-o", "addopts=", *extra]
    if a.junit:
        args += ["--junitxml", a.junit]
    rc = int(pytest.main(args, plugins=[rec]))

    per_file: dict[str, Counter] = defaultdict(Counter)
    skips: Counter = Counter()
    for nodeid, outcome in rec.outcome.items():
        f = nodeid.split("::", 1)[0]
        per_file[f][outcome] += 1
        if outcome == "skipped":
            skips[rec.reason.get(nodeid, "(no reason given)")] += 1
    session = per_file.pop("<session>", Counter())
    print("\n== per directory (passed / failed / skipped / errors)")
    total = Counter(session)
    for d, fs in sorted(by_dir.items()):
        c = sum((per_file.get(f, Counter()) for f in fs), Counter())
        total += c
        print(f"  {d}: {c['passed']} / {c['failed']} / {c['skipped']} / {c['error']}  ({len(fs)} file(s))")
        for f in fs:
            if not per_file.get(f):
                problems.append(f"{f}: no test result (not collected, or a script without a pytest test) — "
                                "add a test that skips with a reason when its inputs are absent")
    stray = sorted(set(per_file) - set(mine))
    if stray:
        print(f"  (results outside the discovered files: {', '.join(stray)})")
        for f in stray:
            total += per_file[f]
    print(f"\nSKIPPED {sum(skips.values())} test(s):" if skips else "\nSKIPPED 0 tests")
    for why, n in sorted(skips.items(), key=lambda x: (-x[1], x[0])):
        print(f"  {n:3d} × {why}")
        if why == "(no reason given)":
            problems.append("a test skipped without a reason")
    for p in problems:
        print(f"FAIL {p}")
    summary = {"files": len(mine), "dirs": len(by_dir), "passed": total["passed"], "failed": total["failed"],
               "skipped": total["skipped"], "errors": total["error"], "pytest_rc": rc,
               "skip_reasons": dict(skips), "elsewhere": {d: len(v) for d, v in other.items()}, "problems": problems,
               "per_dir": {d: dict(sum((per_file.get(f, Counter()) for f in fs), Counter())) for d, fs in by_dir.items()}}
    if a.json:
        Path(a.json).write_text(json.dumps(summary, indent=1, ensure_ascii=False) + "\n", encoding="utf-8")
    ok = rc == 0 and not problems
    print(f"{'ok' if ok else 'FAIL'}: {total['passed']} passed, {total['failed']} failed, {total['skipped']} skipped, "
          f"{total['error']} errors — {len(mine)} file(s) in {len(by_dir)} director(ies)"
          + (f"; {sum(len(v) for v in other.values())} file(s) covered by other steps" if other else ""))
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
