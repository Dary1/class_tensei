#!/usr/bin/env python3
"""Private-avatar leak scanner (REQ-0019 D6). Python 3.12 stdlib only.

A student's VRM is private: it lives only in the server state (`avatars/<id>.vrm`, `avatars/extra/<id>.vrm`) or in
`avatars-private/`; renders, thumbnails, previews and PDFs made from it are teacher material. This scanner fails when
any of them shows up in a public place — the class repo (and so the Forgejo mirror), the open-source export kit, the
dashboard data. It flags
  * the provenance tag that the prism pipeline writes into every file derived from a VRM (PNG text chunk, PDF
    keywords; see vision/tensei_vision/prism/provenance.py),
  * the exact SHA-256 of any VRM/GLB in the avatar stores and of any tagged derived file there,
  * any glTF binary (a VRM) that is not a declared public `vrm_file` (`content/students/<id>/avatar/*.vrm` with
    `public: true` in that student's student.yaml).
Only file names and the kind of hit are printed — never content.

  avatar_leaks.py [--stores DIR ...] (--dir DIR | --git REPO[:REV]) ...      exit 1 = leak found
"""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import subprocess
import sys
from pathlib import Path

_V = "private" + "-avatar"            # assembled so that this source never contains the tags themselves
PNG_NEEDLE = b"tensei" + b"\x00" + _V.encode()
PDF_NEEDLE = b"tensei" + b"-" + _V.encode()
GLTF_MAGIC = b"glTF"
STATE = Path(os.environ.get("CLASS_TENSEI_STATE", str(Path.home() / "class_tensei_state")))
DEFAULT_STORES = [STATE / "server" / "avatars", STATE / "avatars-private", STATE / "cache" / "prism",
                  STATE / "server" / "prism", STATE / "printables" / "prism"]
MEMO = STATE / "cache" / "avatar_leaks_hashes.json"
MAX_BYTES = 200 * 1024 * 1024


def tagged(data: bytes) -> bool:
    return PNG_NEEDLE in data or PDF_NEEDLE in data


def store_hashes(stores: list[Path], memo: Path | None = MEMO) -> set[str]:
    """SHA-256 of every VRM/GLB and every tagged derived file under the stores (memoised by path, size, mtime)."""
    old = {}
    if memo is not None and memo.is_file():
        try:
            old = json.loads(memo.read_text())
        except (OSError, ValueError):
            old = {}
    new, out = {}, set()
    for root in stores:
        root = Path(root).expanduser()
        if not root.is_dir():
            continue
        for d, _dirs, files in os.walk(root):
            vrm_render = False   # a prism render-cache entry made from a VRM (also entries older than the tag)
            if "meta.json" in files:
                try:
                    meta = json.loads((Path(d) / "meta.json").read_text())
                    vrm_render = bool(meta.get("private")) or meta.get("source") == "vrm"
                except (OSError, ValueError):
                    pass
            for f in files:
                p = Path(d) / f
                if p.suffix.lower() not in (".vrm", ".glb", ".png", ".pdf", ".jpg", ".jpeg"):
                    continue
                try:
                    st = p.stat()
                except OSError:
                    continue
                key = f"{p}|{st.st_size}|{int(st.st_mtime)}|{int(vrm_render)}"
                if key in old:
                    h = old[key]
                else:
                    try:
                        data = p.read_bytes() if st.st_size <= MAX_BYTES else b""
                    except OSError:
                        continue
                    private = (vrm_render or p.suffix.lower() in (".vrm", ".glb") or data[:4] == GLTF_MAGIC
                               or tagged(data))
                    h = hashlib.sha256(data).hexdigest() if private else ""
                new[key] = h
                if h:
                    out.add(h)
    if memo is not None:
        try:
            memo.parent.mkdir(parents=True, exist_ok=True)
            tmp = memo.with_suffix(".tmp")
            fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
            with os.fdopen(fd, "w") as fh:
                json.dump(new, fh)
            tmp.replace(memo)
        except OSError:
            pass
    return out


def check(name: str, data: bytes, hashes: set[str], public_vrms: set[str] = frozenset()) -> list[str]:
    hits = []
    if tagged(data):
        hits.append("private-avatar tag")
    if data[:4] == GLTF_MAGIC and name not in public_vrms:
        hits.append("glTF/VRM binary (not a declared public vrm_file)")
    if hashes and hashlib.sha256(data).hexdigest() in hashes:
        hits.append("identical to a private avatar file")
    return hits


def scan_dir(root: Path, hashes: set[str]) -> list[tuple[str, str]]:
    out = []
    root = Path(root).expanduser()
    for d, _dirs, files in os.walk(root):
        for f in files:
            p = Path(d) / f
            if p.is_symlink() or not p.is_file():
                continue
            try:
                if p.stat().st_size > MAX_BYTES:
                    continue
                data = p.read_bytes()
            except OSError:
                continue
            for why in check(str(p.relative_to(root)), data, hashes):
                out.append((str(p.relative_to(root)), why))
    return out


def _public_vrms(repo: str, rev: str, names: list[str]) -> set[str]:
    """content/students/<id>/avatar/*.vrm whose student.yaml declares `public: true` (REQ-0014: vrm_file)."""
    ok = set()
    for n in names:
        m = re.match(r"^content/students/([a-z][a-z0-9_]{1,19})/avatar/[^/]+\.vrm$", n)
        if not m:
            continue
        sy = subprocess.run(["git", "-C", repo, "show", f"{rev}:content/students/{m.group(1)}/student.yaml"],
                            capture_output=True, text=True).stdout
        if re.search(r"^\s*public:\s*true\s*$", sy, re.M) and re.search(r"source:\s*vrm_file", sy):
            ok.add(n)
    return ok


def scan_git(repo: str, rev: str, hashes: set[str]) -> list[tuple[str, str]]:
    ls = subprocess.run(["git", "-C", repo, "ls-tree", "-r", "-l", rev], capture_output=True, text=True, check=True).stdout
    entries = []
    for line in ls.splitlines():
        meta, name = line.split("\t", 1)
        parts = meta.split()
        if parts[1] != "blob" or parts[3] == "-" or int(parts[3]) > MAX_BYTES:
            continue
        entries.append((parts[2], name))
    public = _public_vrms(repo, rev, [n for _, n in entries])
    out = []
    p = subprocess.Popen(["git", "-C", repo, "cat-file", "--batch"], stdin=subprocess.PIPE, stdout=subprocess.PIPE)
    try:
        for sha, name in entries:
            p.stdin.write((sha + "\n").encode())
            p.stdin.flush()
            header = p.stdout.readline().split()
            size = int(header[2])
            data = p.stdout.read(size)
            p.stdout.read(1)
            for why in check(name, data, hashes, public):
                out.append((name, why))
    finally:
        p.stdin.close()
        p.wait()
    return out


def main(argv=None) -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--stores", nargs="*", default=None, help="avatar stores (default: the state dirs)")
    ap.add_argument("--dir", action="append", default=[], help="directory to scan (export kit, dashboard data)")
    ap.add_argument("--git", action="append", default=[], help="REPO[:REV] tree to scan")
    a = ap.parse_args(argv)
    hashes = store_hashes([Path(s) for s in (a.stores if a.stores is not None else DEFAULT_STORES)])
    hits = []
    for d in a.dir:
        hits += [(f"{d}: {n}", w) for n, w in scan_dir(Path(d), hashes)]
    for g in a.git:
        repo, _, rev = g.partition(":")
        hits += [(f"{repo}@{rev or 'HEAD'}: {n}", w) for n, w in scan_git(repo, rev or "HEAD", hashes)]
    for n, w in hits:
        print(f"LEAK private avatar ({w}): {n}")
    print(f"avatar leak scan: {len(hits)} hit(s), {len(hashes)} private file hash(es)")
    return 1 if hits else 0


if __name__ == "__main__":
    sys.exit(main())
