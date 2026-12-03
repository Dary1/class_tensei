#!/usr/bin/env python3
"""History-aware leak check of class-visible git data (REQ-0021; spec 3.8/3.9, D8).

Students can read the WHOLE history of the class repos on Forgejo, so a hidden value that was ever committed stays
readable even after a later commit removed it. This check reads every blob (and every commit message) reachable from
the given revisions — or only those new relative to `--not` revisions — and fails on any LIVE hidden value:

  * the hidden cooldown level→seconds table (as a sequence), production map rows and lanes (check_private_leak.py);
  * the production master seed of the private pipeline config (with the public generator it would let anyone
    regenerate the production stages);
  * a file identical to any file of the private repo, and paths that name private-repo files (`cooldown_seconds.yaml`,
    `pipeline/config.yaml`, `stages/<season>/`; prices are not hidden — students see them in the shop);
  * the exact value of every secret in the secrets dir (teacher/admin passwords, tokens, login codes) in all encodings.

Values come from the private repo and the secrets dir at run time and are never printed: findings name the commit /
blob path and the kind only. Exit 1 on any finding.

  check_history_leak.py --repo R [REV ...] [--not REV ...] [--private DIR] [--secrets-dir DIR] [--report OUT.json]
  (no REV: --all refs; used by tools/forgejo/sync.sh on the commits Forgejo does not have yet)
"""
from __future__ import annotations

import argparse
import hashlib
import json
import re
import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(HERE.parent / "publish"))
import check_private_leak as cpl  # noqa: E402
import yaml  # noqa: E402
from scan_snapshot import secret_values, views  # noqa: E402

PRIVATE_PATH = re.compile(r"(^|/)(cooldown_seconds\.ya?ml|pipeline/config\.ya?ml)$|(^|/)stages/20\d\d[a-z]/")


def git(repo: str, *a: str) -> str:
    return subprocess.run(["git", "-C", repo, *a], capture_output=True, text=True, check=True).stdout


def private_needles(priv: Path):
    seq, rows, lanes = cpl.needles(priv)
    extra = []
    cfg = yaml.safe_load((priv / "pipeline" / "config.yaml").read_text()) or {}
    seed = cfg.get("master_seed")
    if seed is not None and len(str(seed)) >= 5:
        extra.append(("production-master-seed", re.compile(rf"(?<![0-9]){seed}(?![0-9])")))
    hashes = {hashlib.sha256(p.read_bytes()).hexdigest() for p in priv.rglob("*")
              if p.is_file() and ".git" not in p.parts and p.stat().st_size >= 64}
    return seq, rows, lanes, extra, hashes


def objects(repo: str, revs: list[str], nots: list[str]) -> list[tuple[str, str]]:
    args = ["rev-list", "--objects"] + (revs or ["--all"]) + (["--not", *nots] if nots else [])
    out = []
    for ln in git(repo, *args).splitlines():
        sha, _, path = ln.partition(" ")
        out.append((sha, path))
    return out


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--repo", required=True)
    ap.add_argument("revs", nargs="*")
    ap.add_argument("--not", dest="nots", action="append", default=[])
    ap.add_argument("--private", default=str(Path.home() / "class_tensei_state" / "private"))
    ap.add_argument("--secrets-dir", action="append", default=[])
    ap.add_argument("--report")
    a = ap.parse_args(argv)
    seq, rows, lanes, extra, hashes = private_needles(Path(a.private))
    values = secret_values([Path(d).expanduser() for d in a.secrets_dir]) if a.secrets_dir else []
    objs = objects(a.repo, a.revs, a.nots)
    kinds = dict(ln.split() for ln in subprocess.run(
        ["git", "-C", a.repo, "cat-file", "--batch-check=%(objectname) %(objecttype)"],
        input="".join(s + "\n" for s, _ in objs), capture_output=True, text=True, check=True).stdout.splitlines())
    findings, seen = [], set()

    def hit(kind: str, where: str):
        if (kind, where) not in seen:
            seen.add((kind, where))
            findings.append({"kind": kind, "where": where})

    proc = subprocess.Popen(["git", "-C", a.repo, "cat-file", "--batch"], stdin=subprocess.PIPE, stdout=subprocess.PIPE)
    n_blobs = n_commits = 0
    try:
        for sha, path in objs:
            typ = kinds.get(sha)
            if typ not in ("blob", "commit"):
                continue
            if path and PRIVATE_PATH.search(path):
                hit("private-repo path", path)
            proc.stdin.write(sha.encode() + b"\n"); proc.stdin.flush()
            size = int(proc.stdout.readline().split()[2])
            data = proc.stdout.read(size); proc.stdout.read(1)
            where = f"commit {sha[:12]} (message)" if typ == "commit" else f"{path} (blob {sha[:12]})"
            if typ == "commit":
                n_commits += 1
                data = data.split(b"\n\n", 1)[-1]          # the message only (identities are checked elsewhere)
            else:
                n_blobs += 1
                if hashlib.sha256(data).hexdigest() in hashes:
                    hit("identical to a private-repo file", where)
            text = data.decode("utf-8", "replace") if len(data) <= 5_000_000 else ""
            if text:
                if seq.search(text):
                    hit("hidden cooldown table", where)
                if any(cpl.block_in(text, b) for b in rows):
                    hit("production map rows", where)
                if any(rx.search(text) for rx in lanes):
                    hit("production lane cells", where)
                for kind, rx in extra:
                    if rx.search(text):
                        hit(kind, where)
            all_views = [v for _l, v in views(path or "", data)] if typ == "blob" else [data]
            for src, v, short in values:
                if short and b"\0" in data[:8000]:
                    continue
                for view in all_views:
                    if (re.search(rb"(?<![A-Za-z0-9])" + re.escape(v) + rb"(?![A-Za-z0-9])", view) if short
                            else v in view):
                        hit(f"secret value ({src})", where)
                        break
    finally:
        proc.stdin.close(); proc.wait()
    for f in findings:
        print(f"LEAK {f['kind']}: {f['where']}")
    scope = " ".join(a.revs) or "--all"
    print(f"checked {n_commits} commits, {n_blobs} blobs ({scope}{' --not ' + ' '.join(a.nots) if a.nots else ''}): "
          f"{len(findings)} finding(s); needles: table 1, {len(rows)} row blocks, {len(lanes)} lanes, {len(extra)} "
          f"config values, {len(hashes)} private files, {len(values)} encoded secret values")
    if a.report:
        Path(a.report).write_text(json.dumps({"findings": findings, "commits": n_commits, "blobs": n_blobs}, indent=1))
    return 1 if findings else 0


if __name__ == "__main__":
    sys.exit(main())
