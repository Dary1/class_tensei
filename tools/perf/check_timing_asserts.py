#!/usr/bin/env python3
"""Flag wall-clock reads in test code (REQ-0029; rule in docs/design/80-test-strategy.md §8).

A test that reads a clock usually asserts on elapsed time, and an absolute time budget fails at random on the shared
host and in CPU-limited CI containers. This scan lists every clock read in test files of the repository:

  C#      Stopwatch, .Elapsed*, DateTime(Offset).Now/UtcNow, Environment.TickCount
  Python  time.time/monotonic/perf_counter(_ns)(), datetime.now/utcnow(), `from time import time|monotonic|perf_counter`
  shell   date +%s / +%s%N, $SECONDS, $EPOCHREALTIME

Each one needs an explicit opt-out with a reason (at least 8 characters), either on the line or in the 6 lines above:
  `timing-ok: <reason>`              e.g. `# timing-ok: liveness deadline, 100x the normal 1 s`
or once for a whole file, in its first 40 lines:
  `timing-ok-file: <reason>`         e.g. a simulated camera that stamps frames with the wall clock
or, for files that cannot carry a marker cheaply (Unity test assemblies), a line `<path>  <reason>` in
tools/perf/timing_allowlist.txt.
Valid reasons: a liveness deadline (fails only when something never happens, far above normal), a simulated device's
clock, a Category=Perf / perf-step measurement that is relative or a generous floor — never an absolute budget in a gate.

  tools/perf/check_timing_asserts.py [--root DIR] [--list]    exit 1 = an unmarked clock read (printed as path:line)
  --list prints every clock read with its marker (the inventory).
"""
from __future__ import annotations

import argparse
import re
import subprocess
import sys
from pathlib import Path

RULES = {
    "cs": re.compile(r"\bStopwatch\b|\.Elapsed(?:Milliseconds|Ticks)?\b|\bDateTime(?:Offset)?\.(?:Utc)?Now\b|\bEnvironment\.TickCount"),
    "py": re.compile(r"\btime\.(?:time|monotonic|perf_counter)(?:_ns)?\s*\(|\bdatetime\.(?:now|utcnow)\s*\("
                     r"|^\s*from\s+time\s+import\s+.*\b(?:time|monotonic|perf_counter)\b"),
    "sh": re.compile(r"date\s+\+%s|\$\{?SECONDS\b|\$\{?EPOCHREALTIME\b"),
}
WINDOW = 6   # a marker covers its own line and the 6 lines below it (a measurement and its assertion)
MARK = re.compile(r"timing-ok:\s*(\S.{7,})")
FILE_MARK = re.compile(r"timing-ok-file:\s*(\S.{7,})")
STRINGS = {"cs": re.compile(r'"(?:[^"\\]|\\.)*"'), "py": re.compile(r'"(?:[^"\\]|\\.)*"' + r"|'(?:[^'\\]|\\.)*'")}


def allowlist(root: Path) -> dict[str, str]:
    out = {}
    f = root / "tools" / "perf" / "timing_allowlist.txt"
    if f.exists():
        for ln in f.read_text(encoding="utf-8").splitlines():
            if ln.strip() and not ln.lstrip().startswith("#"):
                path, _, reason = ln.strip().partition(" ")
                if len(reason.strip()) >= 8:
                    out[path] = reason.strip()
    return out


def is_test_file(path: str) -> str | None:
    p = "/" + path
    name = p.rsplit("/", 1)[-1]
    if "/bin/" in p or "/obj/" in p or p.startswith("/tests/fixtures/") or p.startswith("/unity/Library/"):
        return None   # build outputs; fixtures are inputs of other tests (e.g. a deliberately non-deterministic extension)
    in_tests = bool(re.search(r"/(tests~|tests|Tests)/", p)) or re.search(r"/[^/]*Tests?/", p) is not None
    if name.endswith(".cs") and (in_tests or name.endswith("Tests.cs")):
        return "cs"
    if name.endswith(".py") and (name.startswith("test_") or name == "conftest.py" or in_tests and name.endswith("_test.py")):
        return "py"
    if name.endswith(".sh") and in_tests:
        return "sh"
    return None


def scan(root: Path) -> list[dict]:
    files = subprocess.run(["git", "-C", str(root), "ls-files", "-z"], capture_output=True, check=True).stdout.decode().split("\0")
    found, allowed = [], allowlist(root)
    for rel in files:
        kind = rel and is_test_file(rel)
        if not kind or rel == "tools/perf/check_timing_asserts.py":
            continue
        try:
            lines = (root / rel).read_text(encoding="utf-8", errors="replace").splitlines()
        except OSError:
            continue
        file_reason = next((m.group(1).strip() for l in lines[:40] for m in [FILE_MARK.search(l)] if m), allowed.get(rel))
        for i, line in enumerate(lines):
            # a clock API named inside a string literal is data (analyzer tests), not a clock read; then drop comments
            code = STRINGS[kind].sub('""', line) if kind in STRINGS else line
            code = code.split("//", 1)[0] if kind == "cs" else code.split("#", 1)[0] if kind == "py" else code
            if not RULES[kind].search(code):
                continue
            reason = None
            for j in range(i, max(-1, i - 1 - WINDOW), -1):
                m = MARK.search(lines[j])
                if m:
                    reason = m.group(1).strip()
                    break
            found.append({"path": rel, "line": i + 1, "text": line.strip()[:120],
                          "reason": reason or file_reason, "file_level": reason is None and file_reason is not None})
    return found


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--root", default=str(Path(__file__).resolve().parents[2]))
    ap.add_argument("--list", action="store_true")
    a = ap.parse_args()
    found = scan(Path(a.root))
    bad = [f for f in found if not f["reason"]]
    if a.list:
        for f in found:
            how = "file" if f["file_level"] else "line" if f["reason"] else "NONE"
            print(f"{f['path']}:{f['line']}  [{how}] {f['reason'] or '-'}  |  {f['text']}")
    for f in bad:
        print(f"{f['path']}:{f['line']}: clock read in a test without `timing-ok: <reason>`: {f['text']}")
    files = len({f["path"] for f in found})
    print(f"timing scan: {len(found)} clock reads in {files} test files, {len(bad)} without a reason"
          + ("" if not bad else " — see docs/design/80-test-strategy.md §8"))
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
