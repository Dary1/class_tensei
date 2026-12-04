#!/usr/bin/env python3
"""Publish one test-suite run to the dashboard (stdlib only, Python >= 3.8).

Writes   <data>/tests/<suite>.json            (latest run, atomic .tmp + rename)
Appends  <data>/tests/history/<suite>.jsonl   (one line per run, for the sparkline)
Copies   artifacts to <data>/artifacts/<suite>/<run-id>/  (last 5 runs per suite are kept)
Records  --metric NAME=NUMBER values (repeatable) in both, so a performance run is shown as a trend (REQ-0029)
Optionally appends a `test` event to events.jsonl (--req).

Counts come from flags and/or result files (summed):
  --junit FILE   JUnit XML (pytest --junitxml, many others)
  --trx FILE     Visual Studio TRX (dotnet test --logger trx)

Examples
  python3 tools/dash/publish_test.py --suite core-unit --trx TestResults/x.trx \
      --summary "コアの単体テスト" --req REQ-0004 --agent core
  python3 tools/dash/publish_test.py --suite vision-sim --passed 12 --failed 0 --duration 41 \
      --summary "合成映像で25駒を検出" --artifact out/frame.png --artifact out/report.pdf
"""
import argparse
import fcntl
import json
import os
import re
import shutil
import subprocess
import sys
import xml.etree.ElementTree as ET
from datetime import datetime, timezone

KEEP_RUNS = 5
MAX_ARTIFACT_BYTES = 50 * 1024 * 1024


def data_dir():
    return os.environ.get("CLASS_TENSEI_DASH_DATA",
                          os.path.expanduser("~/class_tensei_state/dashboard/data"))


def atomic_write(path, text):
    tmp = "%s.tmp.%d" % (path, os.getpid())
    with open(tmp, "w", encoding="utf-8") as f:
        f.write(text)
    os.replace(tmp, path)


def locked_append(path, lock_path, line):
    with open(lock_path, "a") as lk:
        fcntl.flock(lk, fcntl.LOCK_EX)
        with open(path, "a", encoding="utf-8") as f:
            f.write(line + "\n")


def parse_junit(path):
    root = ET.parse(path).getroot()
    suites = [root] if root.tag == "testsuite" else root.findall(".//testsuite")
    p = f = s = 0
    dur = 0.0
    for su in suites:
        # only leaf suites carry the cases; avoid double counting nested suites
        if su.find("testsuite") is not None:
            continue
        tests = int(su.get("tests", 0))
        fail = int(su.get("failures", 0)) + int(su.get("errors", 0))
        skip = int(su.get("skipped", su.get("disabled", 0)) or 0)
        p += tests - fail - skip
        f += fail
        s += skip
        dur += float(su.get("time", 0) or 0)
    return p, f, s, dur


def parse_trx(path):
    root = ET.parse(path).getroot()
    ns = {"t": root.tag.split("}")[0].strip("{")} if root.tag.startswith("{") else {}
    c = root.find(".//t:ResultSummary/t:Counters", ns) if ns else root.find(".//ResultSummary/Counters")
    if c is None:
        raise ValueError("no Counters in TRX")
    total = int(c.get("total", 0))
    passed = int(c.get("passed", 0))
    failed = int(c.get("failed", 0)) + int(c.get("error", 0)) + int(c.get("timeout", 0)) + int(c.get("aborted", 0))
    skipped = max(0, total - passed - failed)
    dur = 0.0
    times = root.find(".//t:Times", ns) if ns else root.find(".//Times")
    if times is not None and times.get("start") and times.get("finish"):
        try:
            a = datetime.fromisoformat(times.get("start")[:26])
            b = datetime.fromisoformat(times.get("finish")[:26])
            dur = max(0.0, (b - a).total_seconds())
        except ValueError:
            pass
    return passed, failed, skipped, dur


def git_commit():
    try:
        return subprocess.run(["git", "rev-parse", "--short=12", "HEAD"], capture_output=True,
                              text=True, check=True).stdout.strip()
    except Exception:
        return ""


def main():
    ap = argparse.ArgumentParser(description="Publish a test-suite run to the class_tensei dashboard")
    ap.add_argument("--suite", required=True, help="suite name, e.g. core-unit (lowercase, digits, -)")
    ap.add_argument("--passed", type=int, default=0)
    ap.add_argument("--failed", type=int, default=0)
    ap.add_argument("--skipped", type=int, default=0)
    ap.add_argument("--duration", type=float, default=None, help="seconds (default: from result files)")
    ap.add_argument("--summary", default="", help="one Japanese sentence")
    ap.add_argument("--commit", default=None, help="commit sha (default: HEAD of the current dir)")
    ap.add_argument("--junit", action="append", default=[])
    ap.add_argument("--trx", action="append", default=[])
    ap.add_argument("--artifact", action="append", default=[], help="file to copy and show (repeatable)")
    ap.add_argument("--metric", action="append", default=[], help="NAME=NUMBER, e.g. hook_us=1.2 (repeatable; trend)")
    ap.add_argument("--req", default=None, help="also log a `test` event for this REQ")
    ap.add_argument("--agent", default="tester", help="agent name for the event (with --req)")
    a = ap.parse_args()

    if not re.fullmatch(r"[a-z0-9][a-z0-9-]{0,47}", a.suite):
        sys.exit("publish_test: bad suite name %r" % a.suite)
    if a.req and not re.fullmatch(r"REQ-\d{4}|PROJECT", a.req):
        sys.exit("publish_test: bad REQ id %r" % a.req)
    metrics = {}
    for m in a.metric:
        k, _, v = m.partition("=")
        if not re.fullmatch(r"[a-z][a-z0-9_]{0,31}", k):
            sys.exit("publish_test: bad metric name %r" % k)
        try:
            metrics[k] = float(v)
        except ValueError:
            sys.exit("publish_test: metric %s is not a number: %r" % (k, v))

    passed, failed, skipped, dur = a.passed, a.failed, a.skipped, 0.0
    for fp in a.junit:
        r = parse_junit(fp)
        passed, failed, skipped, dur = passed + r[0], failed + r[1], skipped + r[2], dur + r[3]
    for fp in a.trx:
        r = parse_trx(fp)
        passed, failed, skipped, dur = passed + r[0], failed + r[1], skipped + r[2], dur + r[3]
    if a.duration is not None:
        dur = a.duration

    d = data_dir()
    tests = os.path.join(d, "tests")
    hist = os.path.join(tests, "history")
    arts_root = os.path.join(d, "artifacts")
    for p in (tests, hist, arts_root):
        os.makedirs(p, exist_ok=True)

    now = datetime.now(timezone.utc)
    ts = now.strftime("%Y-%m-%dT%H:%M:%SZ")
    run_id = now.strftime("%Y%m%dT%H%M%SZ")
    rel_arts = []
    if a.artifact:
        run_dir = os.path.join(arts_root, a.suite, run_id)
        os.makedirs(run_dir, exist_ok=True)
        for src in a.artifact:
            if not os.path.isfile(src):
                sys.exit("publish_test: artifact not found: %s" % src)
            if os.path.getsize(src) > MAX_ARTIFACT_BYTES:
                sys.exit("publish_test: artifact over 50 MB: %s" % src)
            name = re.sub(r"[^A-Za-z0-9._-]", "_", os.path.basename(src)) or "artifact"
            shutil.copyfile(src, os.path.join(run_dir, name))
            rel_arts.append("%s/%s/%s" % (a.suite, run_id, name))
        # prune old runs of this suite
        suite_dir = os.path.join(arts_root, a.suite)
        runs = sorted(x for x in os.listdir(suite_dir) if os.path.isdir(os.path.join(suite_dir, x)))
        for old in runs[:-KEEP_RUNS]:
            shutil.rmtree(os.path.join(suite_dir, old), ignore_errors=True)

    commit = a.commit if a.commit is not None else git_commit()
    rec = {"suite": a.suite, "ts": ts, "commit": commit, "passed": passed, "failed": failed,
           "skipped": skipped, "duration_s": round(dur, 2), "summary": a.summary, "artifacts": rel_arts}
    if metrics:
        rec["metrics"] = metrics
    atomic_write(os.path.join(tests, a.suite + ".json"), json.dumps(rec, ensure_ascii=False, indent=1) + "\n")
    h = {k: rec[k] for k in ("ts", "commit", "passed", "failed", "skipped", "duration_s")}
    if metrics:
        h["metrics"] = metrics
    locked_append(os.path.join(hist, a.suite + ".jsonl"), os.path.join(hist, ".lock"),
                  json.dumps(h, ensure_ascii=False))

    if a.req:
        verdict = "成功" if failed == 0 else "失敗あり"
        msg = "テスト %s: %s（成功 %d / 失敗 %d / スキップ %d）" % (a.suite, verdict, passed, failed, skipped)
        if a.summary:
            msg += " — " + a.summary
        ev = {"ts": ts, "req": a.req, "agent": a.agent, "kind": "test", "msg": msg}
        locked_append(os.path.join(d, "events.jsonl"), os.path.join(d, "events.lock"),
                      json.dumps(ev, ensure_ascii=False))
    print(json.dumps(rec, ensure_ascii=False))
    return 0  # publishing succeeded; the test verdict is in the record, not the exit code


if __name__ == "__main__":
    sys.exit(main())
