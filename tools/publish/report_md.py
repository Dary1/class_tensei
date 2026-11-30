#!/usr/bin/env python3
"""Markdown report of one GitHub snapshot (REQ-0020) from the builder manifest, the scanner reports and, optionally,
the standalone check logs. Never contains a secret value (the inputs do not have any); it DOES show the replacement
rules, so it stays in the maintainer's state dir / private notes.

  report_md.py --git PUB --rev SHA --manifest M.json --scan S.json --verify V.json --site SITE.json
               [--allowlist A.tsv] [--inventory INV.tsv] [--standalone DIR] [--pc-verify P.json] > report.md
"""
from __future__ import annotations

import argparse
import json
import re
import subprocess
from collections import defaultdict
from pathlib import Path


def git(repo, *a):
    return subprocess.run(["git", "-C", repo, *a], capture_output=True, text=True, check=True).stdout


def scanner_table(rep: dict) -> list[str]:
    out = ["| Scanner | Findings (incl. allowlisted) | Details |", "|---|---|---|"]
    allowed = defaultdict(int)
    for f in rep.get("findings", []):
        if f.get("allowed_by"):
            allowed[f["scanner"]] += 1
    for name, info in rep.get("scanners", {}).items():
        det = {k: v for k, v in info.items() if k != "findings"}
        out.append(f"| {name} | {info.get('findings', 0)} ({allowed.get(name, 0)} allowlisted) | "
                   f"{json.dumps(det, ensure_ascii=False) if det else ''} |")
    for k, why in rep.get("skipped", {}).items():
        out.append(f"| {k} | skipped | {why} |")
    return out


def standalone_numbers(d: Path) -> list[str]:
    out = []
    summ = (d / "summary.log").read_text(errors="replace") if (d / "summary.log").is_file() else ""
    out += [f"- {ln}" for ln in summ.splitlines() if re.match(r"^(PASS|FAIL) |^FAILED_STEPS", ln)]
    for log in sorted(d.glob("*.log")):
        text = log.read_text(errors="replace")
        for m in re.finditer(r"(Passed!|Failed!)\s+-\s+Failed:\s+(\d+), Passed:\s+(\d+), Skipped:\s+(\d+), Total:\s+(\d+).*? - (\S+)", text):
            out.append(f"  - {log.stem}: {m.group(6)} — passed {m.group(3)}, failed {m.group(2)}, skipped {m.group(4)}")
        for m in re.finditer(r"^=*\s*(\d+ passed[^\n=]*?)\s*=*$", text, re.M):
            out.append(f"  - {log.stem}: {m.group(1).strip()}")
    return out


def main() -> None:
    ap = argparse.ArgumentParser()
    for k in ("--git", "--rev", "--manifest", "--scan", "--verify", "--site"):
        ap.add_argument(k, required=True)
    ap.add_argument("--allowlist")
    ap.add_argument("--inventory", default=str(Path(__file__).with_name("licence_inventory.tsv")))
    ap.add_argument("--standalone")
    ap.add_argument("--pc-verify")
    a = ap.parse_args()
    man = json.loads(Path(a.manifest).read_text())
    scan = json.loads(Path(a.scan).read_text())
    ver = json.loads(Path(a.verify).read_text())
    site = json.loads(Path(a.site).read_text())
    sha = git(a.git, "rev-parse", a.rev).strip()
    parent = git(a.git, "rev-parse", sha + "^").strip()
    head = git(a.git, "log", "-n1", "--format=%an <%ae>|%cn <%ce>|%ad|%s", "--date=iso-strict", sha).strip().split("|")
    sizes = []
    for ln in git(a.git, "ls-tree", "-r", "-l", sha).splitlines():
        meta, path = ln.split("\t", 1)
        sizes.append((int(meta.split()[3]), path))
    sizes.sort(reverse=True)
    L = [f"# GitHub snapshot report — `{sha[:12]}`", "",
         f"- Snapshot commit: `{sha}`", f"- Parent (GitHub main): `{parent}`",
         f"- Source (server main): `{man['source_rev']}`", f"- Author: {head[0]} · Committer: {head[1]} · Date: {head[2]}",
         f"- Message: {head[3]}",
         f"- Files: **{len(sizes)}**, total **{sum(s for s, _ in sizes):,} bytes** "
         f"({sum(s for s, _ in sizes) / 1048576:.1f} MiB); new objects pushed: "
         f"{ver.get('objects', {}).get('new', '?')} (stray: {ver.get('objects', {}).get('stray', '?')}, commits ahead of "
         f"GitHub main: {ver.get('objects', {}).get('commits_ahead_of_base', '?')})",
         f"- Result: scan of the exported tree **{'ok' if scan['ok'] else 'NOT READY'}**, verification of the commit "
         f"**{'ok' if ver['ok'] else 'NOT READY'}**", ""]
    L += ["## Largest files", "", "| Bytes | Path |", "|---|---|"] + [f"| {s:,} | `{p}` |" for s, p in sizes[:15]]
    L += ["", f"Files over 10 MB: {len([1 for s, _ in sizes if s > 10 * 1048576])}; over 50 MB: "
          f"{len([1 for s, _ in sizes if s > 50 * 1048576])}.", ""]
    L += ["## Excluded paths", "", "| Rule | Reason | Paths |", "|---|---|---|"]
    by = defaultdict(list)
    for e in man["excluded"]:
        by[(e["rule"], e["reason"])].append(e["path"])
    for (rule, why), paths in by.items():
        L.append(f"| `{rule}` | {why} | {len(paths)}: " + ", ".join(f"`{p}`" for p in paths) + " |")
    L += ["", "## Replacement rules (in order; text files only)", "", "| Id | Pattern | Replacement | Applied |", "|---|---|---|---|"]
    for r in site.get("replace", []):
        hits = man["replacements"].get(r["id"], {})
        rx = r["regex"].replace("|", "\\|")
        L.append(f"| {r['id']} | `{rx}` | `{r['to']}` | {sum(hits.values())} in {len(hits)} files"
                 + (": " + ", ".join(f"`{p}` ({n})" for p, n in sorted(hits.items())) if hits else "") + " |")
    L += ["", f"Markdown links into excluded files turned into text: {sum(man['links_unlinked'].values())}; code spans "
          f"naming excluded paths marked `(not published)`: {sum(man.get('spans_marked', {}).values())} "
          f"({', '.join(f'`{p}`' for p in sorted(man.get('spans_marked', {})))}). Kept byte for byte from GitHub: "
          f"{', '.join(man['kept'])}.", "",
          "Forbidden needles after the replacements (static, case-insensitive): "
          + ", ".join(f"{n['id']}" for n in site.get("needles", [])) + " — plus the dynamic needles of the server and "
          "the PC (counts below).", ""]
    L += ["## Scanners — exported tree (server)", ""] + scanner_table(scan)
    L += ["", "## Scanners — snapshot commit (server)", ""] + scanner_table(ver)
    if a.pc_verify and Path(a.pc_verify).is_file():
        L += ["", "## Scanners — snapshot commit (Windows PC)", ""] + scanner_table(json.loads(Path(a.pc_verify).read_text()))
    L += ["", "## Allowlisted findings", "", "| Scanner | Path | Key | Reason |", "|---|---|---|---|"]
    rows = {}
    if a.allowlist and Path(a.allowlist).is_file():
        for i, ln in enumerate(Path(a.allowlist).read_text().splitlines(), 1):
            if ln.strip() and not ln.startswith("#"):
                rows[f"row {i}"] = ln.split("\t")[3] if ln.count("\t") >= 3 else ""
    for f in ver.get("findings", []):
        if f.get("allowed_by"):
            L.append(f"| {f['scanner']} | `{f['path']}`{':' + str(f['line']) if f.get('line') else ''} | {f['key']} | "
                     f"{rows.get(f['allowed_by'], f['allowed_by'])} |")
    L += ["", "## Licence inventory (binary and vendored files)", "", "| Glob | Licence | Source | Notes |", "|---|---|---|---|"]
    for ln in Path(a.inventory).read_text().splitlines():
        if ln.strip() and not ln.startswith("#"):
            p = (ln.split("\t") + ["", "", "", ""])[:4]
            L.append(f"| `{p[0]}` | {p[1]} | {p[2]} | {p[3]} |")
    L += ["", "PDF metadata keys present: " + "; ".join(f"`{k}`: {', '.join(v) or '—'}" for k, v in
                                                        sorted(ver.get("pdf_metadata", {}).items())), ""]
    if a.standalone and Path(a.standalone).is_dir():
        L += ["## Standalone build and tests (CI job image, nothing of the work environment mounted)", ""]
        L += standalone_numbers(Path(a.standalone))
    print("\n".join(L))


if __name__ == "__main__":
    main()
