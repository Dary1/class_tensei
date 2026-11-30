#!/usr/bin/env python3
"""Sanitised public snapshot of one git revision (REQ-0020; docs/guides/publishing-ja.md §5). Python 3.12 stdlib only.

  snapshot.py export --repo R --rev REV --site SITE.json --dest DIR [--keep PATH=FILE ...] [--manifest OUT.json]
  snapshot.py commit --dir DIR --into PUBREPO --parent REF --message MSG --name NAME --email EMAIL

export — reads the tree of REV straight from the object database (`git ls-tree` + `git cat-file --batch`: no checkout,
no clean/smudge filters, no export-ignore), drops every path the site rules exclude, applies the site's replacement
rules to text files (deterministic, in order), turns markdown links into excluded files into plain text, puts the
`--keep` files in place byte for byte (e.g. the LICENSE already on GitHub) and writes the tree to DIR with the
executable bits kept. The manifest lists excluded paths with their reasons and the number of replacements per rule and
file — never a replaced value.
commit — writes DIR as ONE commit with the given parent into PUBREPO using plumbing only (hash-object --no-filters,
update-index --index-info, write-tree, commit-tree --no-gpg-sign): no .gitignore / .gitattributes effects, no hooks,
a fixed identity for author and committer. Prints the commit id.

Site rules (JSON; maintainer-private, never part of a snapshot): {"exclude": [{"glob", "reason"}], "replace": [{"id",
"regex", "to"}], ...}. Globs: `**` any number of directories, `*` within one path segment, `?` one character.
"""
from __future__ import annotations

import argparse
import json
import os
import posixpath
import re
import subprocess
import sys
import tempfile
from datetime import datetime, timezone
from pathlib import Path

MD_LINK = re.compile(r"(!?)\[((?:[^\[\]]|\[[^\[\]]*\])*)\]\(\s*<?([^)\s>]+)>?(?:\s+\"[^\"]*\")?\s*\)")


def glob_re(glob: str) -> re.Pattern:
    out, i = [], 0
    while i < len(glob):
        c = glob[i]
        if glob.startswith("**/", i):
            out.append("(?:.*/)?"); i += 3; continue
        if glob.startswith("**", i):
            out.append(".*"); i += 2; continue
        out.append({"*": "[^/]*", "?": "[^/]"}.get(c, re.escape(c))); i += 1
    return re.compile("".join(out) + r"\Z")


class Rules:
    def __init__(self, site: dict):
        self.exclude = [(glob_re(e["glob"]), e["glob"], e["reason"]) for e in site.get("exclude", [])]
        for _rx, g, why in self.exclude:
            if not why or len(why.strip()) < 10:
                raise SystemExit(f"site rules: exclusion {g!r} needs a reason")
        self.replace = [(r["id"], re.compile(r["regex"]), r["to"]) for r in site.get("replace", [])]

    def excluded(self, path: str) -> str | None:
        for rx, g, why in self.exclude:
            if rx.match(path):
                return g
        return None

    def reason(self, glob: str) -> str:
        return next(why for _rx, g, why in self.exclude if g == glob)

    def excluded_target(self, path: str) -> bool:
        """A link target (file or directory) that will not exist in the snapshot because of an exclusion."""
        path = path.rstrip("/")
        return bool(self.excluded(path) or self.excluded(path + "/x"))


def git(repo: str, *args: str, input: bytes | None = None, env: dict | None = None) -> bytes:
    r = subprocess.run(["git", "-C", repo, *args], input=input, capture_output=True, env=env)
    if r.returncode:
        raise SystemExit(f"git {' '.join(args[:2])} failed: {r.stderr.decode(errors='replace').strip()}")
    return r.stdout


def read_tree(repo: str, rev: str):
    """Yield (path, mode, data) for every entry of REV, read from the object database."""
    entries = []
    for rec in git(repo, "ls-tree", "-r", "-z", "--full-tree", rev).split(b"\0"):
        if not rec:
            continue
        meta, path = rec.split(b"\t", 1)
        mode, typ, sha = meta.decode().split()
        entries.append((path.decode("utf-8", "surrogateescape"), mode, typ, sha))
    proc = subprocess.Popen(["git", "-C", repo, "cat-file", "--batch"], stdin=subprocess.PIPE, stdout=subprocess.PIPE)
    try:
        for path, mode, typ, sha in entries:
            if typ != "blob":            # 160000 commit = submodule: never part of a snapshot
                yield path, mode, None
                continue
            proc.stdin.write(sha.encode() + b"\n"); proc.stdin.flush()
            header = proc.stdout.readline().split()
            size = int(header[2])
            data = proc.stdout.read(size); proc.stdout.read(1)
            yield path, mode, data
    finally:
        proc.stdin.close(); proc.wait()


def is_text(data: bytes) -> bool:
    if b"\0" in data[:65536]:
        return False
    try:
        data.decode("utf-8")
        return True
    except UnicodeDecodeError:
        return False


def rewrite_links(path: str, text: str, rules: Rules) -> tuple[str, int]:
    """Markdown links whose relative target is excluded become plain text (the label stays)."""
    n = 0
    base = posixpath.dirname(path)

    def sub(m: re.Match) -> str:
        nonlocal n
        target = m.group(3)
        if re.match(r"^[a-zA-Z][a-zA-Z0-9+.-]*:|^#|^/", target):
            return m.group(0)
        t = posixpath.normpath(posixpath.join(base, target.split("#", 1)[0]))
        if t.startswith("..") or not rules.excluded_target(t):
            return m.group(0)
        n += 1
        return m.group(2)
    return MD_LINK.sub(sub, text), n


SPAN = re.compile(r"`([^`\n]+)`(\s*\((?:not published|not in repo|removed)\))?")


def mark_spans(text: str, rules: Rules) -> tuple[str, int]:
    """A code span that names an excluded repo path keeps its text and gets the marker ` (not published)` — the marker
    tools/docs/check_paths.py accepts for paths that do not exist on purpose."""
    n = 0

    def sub(m: re.Match) -> str:
        nonlocal n
        p = re.split(r"[\s:#]", m.group(1).strip(), maxsplit=1)[0].removeprefix("./")
        if m.group(2) or "/" not in p or not rules.excluded_target(p.rstrip("/")):
            return m.group(0)
        n += 1
        return m.group(0) + " (not published)"
    return SPAN.sub(sub, text), n


def export(repo: str, rev: str, rules: Rules, dest: Path, keep: dict[str, Path]) -> dict:
    if dest.exists() and any(dest.iterdir()):
        raise SystemExit(f"refusing: {dest} is not empty")
    dest.mkdir(parents=True, exist_ok=True)
    man = {"source_rev": git(repo, "rev-parse", rev).decode().strip(), "excluded": [], "replacements": {},
           "links_unlinked": {}, "spans_marked": {}, "kept": sorted(keep), "files": 0, "bytes": 0, "errors": []}
    for path, mode, data in read_tree(repo, rev):
        g = rules.excluded(path)
        if g:
            man["excluded"].append({"path": path, "rule": g, "reason": rules.reason(g)})
            continue
        if data is None or mode not in ("100644", "100755", "120000"):
            man["errors"].append(f"{path}: unsupported entry mode {mode} (submodule?)")
            continue
        if mode == "120000":
            man["errors"].append(f"{path}: symbolic link (not allowed in a snapshot)")
            continue
        if path in keep:
            continue
        if is_text(data):
            text = data.decode("utf-8")
            for rid, rx, to in rules.replace:
                text, k = rx.subn(to, text)
                if k:
                    man["replacements"].setdefault(rid, {})[path] = k
            if path.endswith(".md"):
                text, k = rewrite_links(path, text, rules)
                if k:
                    man["links_unlinked"][path] = k
                text, k = mark_spans(text, rules)
                if k:
                    man["spans_marked"][path] = k
            data = text.encode("utf-8")
        out = dest / path
        out.parent.mkdir(parents=True, exist_ok=True)
        out.write_bytes(data)
        os.chmod(out, 0o755 if mode == "100755" else 0o644)
    for path, src in keep.items():
        out = dest / path
        out.parent.mkdir(parents=True, exist_ok=True)
        out.write_bytes(Path(src).read_bytes())
        os.chmod(out, 0o644)
    for p in dest.rglob("*"):
        if p.is_file():
            man["files"] += 1
            man["bytes"] += p.stat().st_size
    return man


def commit(src: Path, pub: str, parent: str, message: str, name: str, email: str, date: str | None) -> str:
    files = sorted(p for p in src.rglob("*") if p.is_file() and not p.is_symlink())
    if any(".git" in p.relative_to(src).parts for p in files):
        raise SystemExit("refusing: the snapshot directory contains a .git entry")
    with tempfile.TemporaryDirectory() as td:
        env = dict(os.environ, GIT_INDEX_FILE=str(Path(td) / "index"))
        git(pub, "read-tree", "--empty", env=env)
        shas = git(pub, "hash-object", "-w", "--no-filters", "--stdin-paths",
                   input="".join(f"{p}\n" for p in files).encode()).decode().split()
        if len(shas) != len(files):
            raise SystemExit("hash-object returned a wrong number of ids")
        info = b"".join(f"{'100755' if os.access(p, os.X_OK) else '100644'} {s}\t".encode()
                        + p.relative_to(src).as_posix().encode() + b"\0" for p, s in zip(files, shas))
        git(pub, "update-index", "-z", "--add", "--index-info", input=info, env=env)
        tree = git(pub, "write-tree", env=env).decode().strip()
    parent_sha = git(pub, "rev-parse", "--verify", parent + "^{commit}").decode().strip()
    when = date or datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S+0000")
    env = dict(os.environ, GIT_AUTHOR_NAME=name, GIT_AUTHOR_EMAIL=email, GIT_AUTHOR_DATE=when,
               GIT_COMMITTER_NAME=name, GIT_COMMITTER_EMAIL=email, GIT_COMMITTER_DATE=when)
    return git(pub, "commit-tree", "--no-gpg-sign", tree, "-p", parent_sha, input=message.encode(),
               env=env).decode().strip()


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    sub = ap.add_subparsers(dest="cmd", required=True)
    e = sub.add_parser("export")
    e.add_argument("--repo", required=True)
    e.add_argument("--rev", default="HEAD")
    e.add_argument("--site", required=True)
    e.add_argument("--dest", required=True)
    e.add_argument("--keep", action="append", default=[], help="PATH=FILE: put FILE at PATH byte for byte")
    e.add_argument("--manifest")
    c = sub.add_parser("commit")
    c.add_argument("--dir", required=True)
    c.add_argument("--into", required=True)
    c.add_argument("--parent", required=True)
    c.add_argument("--message", required=True)
    c.add_argument("--name", required=True)
    c.add_argument("--email", required=True)
    c.add_argument("--date")
    a = ap.parse_args(argv)
    if a.cmd == "export":
        rules = Rules(json.loads(Path(a.site).read_text(encoding="utf-8")))
        keep = dict(k.split("=", 1) for k in a.keep)
        man = export(a.repo, a.rev, rules, Path(a.dest), {k: Path(v) for k, v in keep.items()})
        if a.manifest:
            Path(a.manifest).write_text(json.dumps(man, indent=1, ensure_ascii=False) + "\n", encoding="utf-8")
        print(f"exported {man['source_rev'][:12]}: {man['files']} files, {man['bytes']} bytes, "
              f"{len(man['excluded'])} excluded, {sum(sum(v.values()) for v in man['replacements'].values())} "
              f"replacements, {sum(man['links_unlinked'].values())} links unlinked, "
              f"{sum(man['spans_marked'].values())} code spans marked (not published)")
        for err in man["errors"]:
            print("ERROR", err)
        return 1 if man["errors"] else 0
    print(commit(Path(a.dir), a.into, a.parent, a.message, a.name, a.email, a.date))
    return 0


if __name__ == "__main__":
    sys.exit(main())
