"""Scan every file of a Unity player build for paths and names of the machines it was built and run on (REQ-0023).

  python tools/unity/scan_player_paths.py <player dir> [--remote-home H] [--pc-file F] [--needle KIND=VALUE ...]

Needles are taken from the environment of this run and never written into the repository:
  pc-user      USERNAME (Windows)                       pc-profile  USERPROFILE (C:\\…, C:/…, /c/…, C:\\\\… forms)
  host-user    USER / LOGNAME (POSIX: the server user)  host-home   HOME (POSIX: the server home path)
  --remote-home  the server's home path (build_linux.sh reads it over ssh on the PC)
  --pc-file      kind=value lines (pc-user, pc-profile) that build_linux.sh stores in the server's state dir, so the
                 server-side check (tools/test_all.sh --unity) also knows the PC's values
Every file (also binary) is searched case-insensitively as UTF-8 and UTF-16LE; names only as whole words. Directories
Unity does not ship (`*_BackUpThisFolder_ButDontShipItWithYourGame`) are skipped. Findings name the file and the kind
of needle, never the value. Exit 0 = clean, 1 = a finding, 2 = no needles or no files.
"""
from __future__ import annotations

import argparse
import os
import re
import sys
from pathlib import Path

SKIP_DIR = "_BackUpThisFolder_ButDontShipItWithYourGame"


def path_forms(p: str) -> set[str]:
    out = {p, p.replace("\\", "/")}
    m = re.match(r"^([A-Za-z]):[\\/](.*)$", p)
    if m:
        rest = m.group(2).replace("\\", "/")
        out |= {f"/{m.group(1).lower()}/{rest}", p.replace("\\", "\\\\"), p.replace("/", "\\")}
    return {x.rstrip("/\\") for x in out if len(x.rstrip("/\\")) >= 4}


def collect(a) -> list[tuple[str, str, bool]]:
    raw: list[tuple[str, str, bool]] = []          # (kind, value, whole word)
    env = os.environ
    if env.get("USERPROFILE"):
        if env.get("USERNAME"):
            raw.append(("pc-user", env["USERNAME"], True))
        raw += [("pc-profile", v, False) for v in path_forms(env["USERPROFILE"])]
        if env.get("HOME"):                       # Git Bash: /c/Users/<name>
            raw += [("pc-profile", v, False) for v in path_forms(env["HOME"])]
    else:
        for var in ("USER", "LOGNAME"):
            if env.get(var):
                raw.append(("host-user", env[var], True))
        if env.get("HOME"):
            raw += [("host-home", v, False) for v in path_forms(env["HOME"])]
    if a.remote_home:
        raw += [("host-home", v, False) for v in path_forms(a.remote_home)]
    lines = []
    if a.pc_file:
        if not Path(a.pc_file).is_file():
            print(f"--pc-file {a.pc_file} missing: build the player with tools/unity/build_linux.sh first")
            sys.exit(2)
        lines += Path(a.pc_file).read_text(encoding="utf-8").splitlines()
    lines += a.needle or []
    for line in lines:
        if "=" not in line or line.lstrip().startswith("#"):
            continue
        k, v = line.split("=", 1)
        k, v = k.strip(), v.strip()
        if not v:
            continue
        if k.endswith("profile") or k.endswith("home"):
            raw += [(k, x, False) for x in path_forms(v)]
        else:
            raw.append((k, v, True))
    seen, out = set(), []
    for k, v, w in raw:
        if len(v) >= 3 and (k, v.lower()) not in seen:
            seen.add((k, v.lower()))
            out.append((k, v, w))
    return out


def compile_needles(raw):
    res = []
    for kind, v, word in raw:
        for enc in ("utf-8", "utf-16-le"):
            body = re.escape(v.lower().encode(enc))
            if word:
                if enc == "utf-8":
                    body = rb"(?<![a-z0-9])" + body + rb"(?![a-z0-9])"
                else:
                    body = rb"(?<![a-z0-9]\x00)" + body + rb"(?![a-z0-9]\x00)"
            res.append((kind, enc, re.compile(body)))
    return res


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("dir")
    ap.add_argument("--remote-home")
    ap.add_argument("--pc-file")
    ap.add_argument("--needle", action="append", help="KIND=VALUE (e.g. from a variable; never a literal in a file)")
    a = ap.parse_args()
    root = Path(a.dir).resolve()
    raw = collect(a)
    if not raw:
        print("no needles from the environment")
        return 2
    needles = compile_needles(raw)
    kinds = sorted({k for k, _, _ in raw})
    files = findings = 0
    for dp, dns, fns in os.walk(root):
        dns[:] = [d for d in dns if not d.endswith(SKIP_DIR)]
        for fn in fns:
            p = Path(dp) / fn
            rel = p.relative_to(root).as_posix()
            files += 1
            data = p.read_bytes().lower()
            name = rel.lower().encode()
            for kind, enc, rx in needles:
                if rx.search(data) or (enc == "utf-8" and rx.search(name)):
                    findings += 1
                    print(f"FOUND {rel}: {kind} ({enc})")
    if files == 0:
        print(f"no files under {root}")
        return 2
    print(f"scanned {files} files for {len(raw)} needles ({', '.join(kinds)}): {findings} findings")
    return 1 if findings else 0


if __name__ == "__main__":
    sys.exit(main())
