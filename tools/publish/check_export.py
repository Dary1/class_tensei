#!/usr/bin/env python3
"""Pre-publication check of an open-source export (REQ-0017; docs/guides/publishing-ja.md §2).

Fails (exit 1) when the export directory contains
  * any e-mail address — in file contents, or in the metadata of any commit if the export is a git repository
    (allowed only: reserved example domains `*.invalid`, `*.test`, `*.example`, `example.com|net|org`, and the
    local parts `noreply` / `no-reply`, which name nobody);
  * a git history of more than ONE commit (publication must be a fresh, squashed history: the work repo's commit
    metadata carries the maintainer's address);
  * a secret-like string (private key blocks, Anthropic/GitHub/AWS/Slack/Cloudflare-style tokens, bearer tokens,
    `password|token|secret|api_key = "<8+ chars>"` assignments);
  * optionally (`--secrets-dir DIR`) the exact value of any file in that directory (values are never printed);
  * optionally (`--forbid REGEX`, repeatable) any other pattern, e.g. the work hostnames;
  * any artefact of a private avatar (REQ-0019: provenance tag, a file identical to one in the avatar stores, a
    VRM/glTF binary) — via tools/secrecy/avatar_leaks.py.

  check_export.py EXPORT_DIR [--secrets-dir ~/secrets/class_tensei] [--forbid 'work-host\\.example'] [--allow-email ADDR]

Only file names, line numbers and the kind of hit are printed — never the matched value.
"""
from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
from pathlib import Path

# bounded quantifiers: an unbounded local part backtracks quadratically on long base64 lines without an `@`
EMAIL = re.compile(r"(?<![A-Za-z0-9._%+-])[A-Za-z0-9._%+-]{1,64}@[A-Za-z0-9-]{1,63}(?:\.[A-Za-z0-9-]{1,63}){0,8}\.[A-Za-z]{2,24}\b")
RESERVED = re.compile(r"(?:^|\.)(?:invalid|test|example|localhost|example\.(?:com|net|org)|users\.noreply\.github\.com)$",
                      re.I)   # GitHub noreply addresses (the public commit identity, REQ-0020) name no mailbox
NOBODY = re.compile(r"^(?:noreply|no-reply)$", re.I)
SECRET_PATTERNS = [
    ("private key block", re.compile(r"-----BEGIN [A-Z ]*PRIVATE KEY-----")),
    ("Anthropic API key", re.compile(r"sk-ant-[A-Za-z0-9_-]{20,}")),
    ("OpenAI-style key", re.compile(r"\bsk-[A-Za-z0-9]{32,}\b")),
    ("GitHub token", re.compile(r"\bgh[pousr]_[A-Za-z0-9]{30,}\b")),
    ("AWS access key", re.compile(r"\bAKIA[0-9A-Z]{16}\b")),
    ("Slack token", re.compile(r"\bxox[abprs]-[A-Za-z0-9-]{10,}\b")),
    ("Cloudflare tunnel token", re.compile(r"\beyJhIjoi[A-Za-z0-9_=-]{40,}")),
    ("bearer token", re.compile(r"Bearer\s+[A-Za-z0-9._~+/-]{24,}")),
    ("credential assignment", re.compile(
        r"""(?i)\b(?:password|passwd|secret|token|api[_-]?key)\b["']?\s*[:=]\s*["'][^"'\s$<>{}]{8,}["']""")),
]
SKIP_DIRS = {".git", "node_modules", "Library", "Temp", "obj", "bin"}
MAX_BYTES = 20 * 1024 * 1024


def email_ok(addr: str, allowed: set[str]) -> bool:
    local, _, domain = addr.rpartition("@")
    return addr.lower() in allowed or bool(RESERVED.search(domain)) or bool(NOBODY.match(local))


def iter_files(root: Path):
    for d, dirs, files in os.walk(root):
        dirs[:] = [x for x in dirs if x not in SKIP_DIRS]
        for f in files:
            p = Path(d) / f
            if p.is_symlink() or not p.is_file():
                continue
            yield p


def load_secret_values(sdir: Path) -> list[tuple[str, str]]:
    vals = []
    for p in sorted(sdir.rglob("*")):
        if not p.is_file():
            continue
        try:
            text = p.read_text(encoding="utf-8").strip()
        except (UnicodeDecodeError, OSError):
            continue
        parts = [text]
        if p.suffix == ".json":
            try:
                obj = json.loads(text)
                if isinstance(obj, dict):
                    parts = [str(v) for v in obj.values()]
            except json.JSONDecodeError:
                pass
        elif p.suffix == ".tsv":
            parts = [c for line in text.splitlines() if not line.startswith("#") for c in line.split("\t")[2:]]
        vals += [(p.name, v) for v in parts if len(v) >= 8]
    return vals


def scan(root: Path, allowed: set[str], secret_values: list[tuple[str, str]], forbid: list[re.Pattern]) -> list[str]:
    hits = []
    for p in iter_files(root):
        if p.stat().st_size > MAX_BYTES:
            continue
        data = p.read_bytes()
        text = data.decode("utf-8", "replace")
        rel = p.relative_to(root)
        for ln, line in enumerate(text.splitlines(), 1):
            for m in (EMAIL.finditer(line) if "@" in line else ()):
                if not email_ok(m.group(0), allowed):
                    hits.append(f"{rel}:{ln}: e-mail address")
            for kind, rx in SECRET_PATTERNS:
                if rx.search(line):
                    hits.append(f"{rel}:{ln}: secret-like string ({kind})")
            for rx in forbid:
                if rx.search(line):
                    hits.append(f"{rel}:{ln}: forbidden pattern /{rx.pattern}/")
        for name, v in secret_values:
            if v in text:
                hits.append(f"{rel}: contains the value of secret file {name}")
    return hits


def check_history(root: Path, allowed: set[str]) -> list[str]:
    if not (root / ".git").exists():
        return []
    def git(*a):
        return subprocess.run(["git", "-C", str(root), *a], capture_output=True, text=True).stdout
    hits = []
    n = git("rev-list", "--all", "--count").strip()
    if n and int(n) > 1:
        hits.append(f".git: {n} commits — publish a fresh, squashed history (one commit), not the work repository")
    for line in git("log", "--all", "--format=%ae%n%ce%n%B").splitlines():
        for m in EMAIL.finditer(line):
            if not email_ok(m.group(0), allowed):
                hits.append(".git: e-mail address in commit metadata or message")
    return sorted(set(hits), key=hits.index)


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("export")
    ap.add_argument("--secrets-dir", default="")
    ap.add_argument("--forbid", action="append", default=[])
    ap.add_argument("--allow-email", action="append", default=[])
    ap.add_argument("--avatar-stores", nargs="*", default=None,
                    help="private avatar stores (default: the state dirs of this host); REQ-0019")
    a = ap.parse_args(argv)
    root = Path(a.export).resolve()
    if not root.is_dir():
        print(f"not a directory: {root}", file=sys.stderr)
        return 2
    allowed = {x.lower() for x in a.allow_email}
    secret_values = load_secret_values(Path(a.secrets_dir).expanduser()) if a.secrets_dir else []
    hits = check_history(root, allowed) + scan(root, allowed, secret_values, [re.compile(f) for f in a.forbid])
    # REQ-0019: nothing derived from a private avatar (tag, identical hash, undeclared VRM binary)
    sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "secrecy"))
    import avatar_leaks
    stores = [Path(x) for x in a.avatar_stores] if a.avatar_stores is not None else avatar_leaks.DEFAULT_STORES
    hashes = avatar_leaks.store_hashes(stores, memo=None)
    hits += [f"{n}: private avatar ({w})" for n, w in avatar_leaks.scan_dir(root, hashes)]
    for h in hits:
        print("FAIL", h)
    print(f"{'NOT READY' if hits else 'ok'}: {len(hits)} finding(s) in {root}"
          + (f" (also checked {len(secret_values)} secret values)" if secret_values else ""))
    return 1 if hits else 0


if __name__ == "__main__":
    sys.exit(main())
