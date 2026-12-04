#!/usr/bin/env python3
"""Compare Lua probe results (REQ-0031).

  compare.py A.tsv B.tsv [--cases cases.tsv] [--samples N] [--all]

Prints how many case results differ between A and B (e.g. a runtime's results and tests/lua_probe/expected.tsv, or the
results of two runtimes), grouped by case kind, with samples. Ids starting with "x." (informational) are reported
separately. Exit code 0 when nothing (non-informational) differs, 1 otherwise.
"""
import argparse
import collections
import os
import sys

def load(path):
    d = {}
    with open(path, encoding="utf-8") as f:
        for line in f:
            line = line.rstrip("\n")
            if not line or line.startswith("#"): continue
            k, _, v = line.partition("\t")
            d[k] = v
    return d

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("a"); ap.add_argument("b")
    ap.add_argument("--cases", default=os.path.join(os.path.dirname(__file__), "..", "..", "tests", "lua_probe", "cases.tsv"))
    ap.add_argument("--samples", type=int, default=3)
    ap.add_argument("--all", action="store_true", help="list every difference")
    a, b = None, None
    args = ap.parse_args()
    a, b = load(args.a), load(args.b)
    cases = {}
    with open(args.cases, encoding="utf-8") as f:
        for line in f:
            if line.startswith("#"): continue
            p = line.rstrip("\n").split("\t")
            cases[p[0]] = p[1:]
    ids = [k for k in cases]
    diff = collections.OrderedDict()
    info = 0
    for k in ids:
        if a.get(k) != b.get(k):
            if k.startswith("x."): info += 1
            key = cases[k][0] + (" " + cases[k][1] if cases[k][0] in ("fmt", "bit32") else "")
            diff.setdefault(key, []).append(k)
    total = sum(len(v) for v in diff.values()) - info
    print("%d of %d cases differ (%d informational differ)" % (total, len(ids) - sum(1 for k in ids if k.startswith("x.")), info))
    for key, ks in diff.items():
        print("  %-14s %4d" % (key, len(ks)))
        for k in (ks if args.all else ks[:args.samples]):
            print("      %s %s | %s | %s" % (k, "\t".join(cases[k][1:])[:60], a.get(k), b.get(k)))
    return 0 if total == 0 else 1

if __name__ == "__main__":
    sys.exit(main())
