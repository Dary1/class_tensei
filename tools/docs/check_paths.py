#!/usr/bin/env python3
"""Check that every repo path a document names in `code spans` exists (REQ-0017, audit minor finding 1).

Docs used to describe scripts that were never written (`tools/deploy/*`, `tools/unity/build_linux.ps1`,
`tools/Tensei.SemesterSim`). This checker scans README.md, docs/**/*.md and hardware/**/*.md for code spans that start
with a top-level repo directory (core/ server/ vision/ unity/ content/ tools/ hardware/ docs/ tests/) and fails when
the path does not exist in the checkout.

  tools/docs/check_paths.py [files...]

Rules:
  * globs (`*`, `?`, `[`) must match at least one path; `<placeholder>`, `NNNN`, `…`/`...` segments are skipped;
  * `path:line` / `path#anchor` suffixes are stripped; a trailing command line (`tools/x.sh --flag`) checks the path only;
  * a span may say it names something that does not exist on purpose with the marker `(not in repo)`, `(removed)`
    or `(not published)` (added by tools/publish/snapshot.py to paths a public snapshot leaves out, REQ-0020)
    right after it on the same line — e.g. history in REQs. REQ files (docs/REQ/**) and the audit report are history
    and are not checked.
"""
from __future__ import annotations

import glob
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
TOP = ("core", "server", "vision", "unity", "content", "tools", "hardware", "docs", "tests")
SPAN = re.compile(r"`([^`\n]+)`")
EXEMPT_AFTER = re.compile(r"^\s*\(?(not in repo|not published|removed|planned|未作成|削除済み)", re.I)
PLACEHOLDER = re.compile(r"<[^>]*>|NNNN|[{}]|…|\.\.\.|\bslug\b|YYYY|\$")


def default_files() -> list[Path]:
    fs = [ROOT / "README.md"]
    for pat in ("docs/**/*.md", "hardware/**/*.md", "tools/**/README.md", "vision/**/README.md", "server/**/README.md"):
        fs += sorted(ROOT.glob(pat))
    return [f for f in fs if f.is_file() and "docs/REQ/" not in f.as_posix() and "docs/audit/" not in f.as_posix()
            and "/node_modules/" not in f.as_posix()]


def candidates(span: str) -> list[str]:
    out = []
    for tok in re.split(r"[\s,;()=]+", span.strip()):
        tok = tok.strip("'\"").rstrip(".:")
        if not tok or "/" not in tok:
            continue
        if tok.startswith("./"):
            tok = tok[2:]
        if tok.split("/", 1)[0] not in TOP:
            continue
        tok = re.sub(r"(#.*|:\d+(-\d+)?(:\d+)?)$", "", tok)
        out.append(tok)
    return out


def exists(p: str) -> bool:
    if PLACEHOLDER.search(p):
        return True
    if any(c in p for c in "*?["):
        return bool(glob.glob(str(ROOT / p), recursive=True) or glob.glob(str(ROOT / "content" / "students" / "*" / p), recursive=True))
    q = ROOT / p
    if q.exists():
        return True
    # a path relative to a student folder (`tests/*.lua`, `unit/skill.lua`) in the student guides / Lua API
    if glob.glob(str(ROOT / "content" / "students" / "*" / p)):
        return True
    # `tools/x.sh daily` style: the first segment that is a file counts; `Foo.Bar` project dir with suffix `~`
    return (ROOT / (p.rstrip("/") + "~")).exists()


def check(files: list[Path]) -> list[str]:
    bad = []
    for f in files:
        text = f.read_text(encoding="utf-8", errors="replace")
        in_fence = False
        for ln, line in enumerate(text.splitlines(), 1):
            if line.lstrip().startswith("```"):
                in_fence = not in_fence
                continue
            if in_fence:
                continue
            for m in SPAN.finditer(line):
                if EXEMPT_AFTER.match(line[m.end():]):
                    continue
                for p in candidates(m.group(1)):
                    if not exists(p):
                        bad.append(f"{f.relative_to(ROOT) if f.is_relative_to(ROOT) else f}:{ln}: `{p}` does not exist")
    return bad


def main(argv: list[str]) -> int:
    files = [Path(a).resolve() for a in argv] if argv else default_files()
    bad = check(files)
    print(f"checked repo paths in {len(files)} files")
    for b in bad:
        print("MISSING", b)
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
