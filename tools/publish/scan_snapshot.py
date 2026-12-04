#!/usr/bin/env python3
"""Every pre-publication scanner over a public snapshot (REQ-0020; docs/guides/publishing-ja.md §5).

Input: a directory (`--dir`) or one commit of a repository (`--git REPO --rev REV`; the blobs are read from the object
database, so nothing a checkout or an archive would hide is missed). Scanners (each finding names the file, the line
when there is one, and a key — NEVER the matched value):

  exclusions      no path that the site rules exclude
  needles         the site's static needles (host names, user, domain, …) and the dynamic needles of this host
                  (--host-needles: user, home, host name, every interface address, e-mail addresses of the private
                  history, other projects on the host, Cloudflare ids from the tunnel token; --pc-needles: Windows
                  user/computer/profile, git e-mail, SSH config host names), case-insensitive, in file names, in
                  contents (UTF-8 and UTF-16LE), in decompressed PDF streams / PDF text / PNG text chunks and in the
                  commit's author/committer/message; with either flag also the NAME needles (REQ-0024): the real name
                  as this machine knows it (git user.name, account full name — getent GECOS / Windows — e-mail local
                  part, account and profile name, author names of the history) in its variants (see name_forms);
                  too short or generic ones are printed as "SKIPPED needle …", the public identity is never a needle
  secret-values   the exact value of every secret file in --secrets-dir (whole value, lines, tokens, JSON/TSV fields,
                  SSH key lines, Cloudflare tunnel-token fields) and its base64 / URL / hex encodings
  secret-patterns key blocks, provider token formats, bearer tokens, credential assignments (check_export.py)
  gitleaks        `gitleaks dir` with --redact (when installed; required by --profile server)
  emails          any e-mail address except reserved example domains, `noreply` and GitHub noreply addresses
  avatar          private-avatar artefacts (tools/secrecy/avatar_leaks.py: provenance tag, identical hashes of the
                  avatar stores given by --avatar-stores, undeclared VRM/glTF binaries)
  private-data    class-hidden game data from --private (the cooldown and price tables as sequences, the master
                  seed, production map rows and lanes — tools/gates/check_private_leak.py — and identical files)
  binary-meta     PDF author/XMP, PNG text/EXIF chunks, JPEG EXIF/comments, SVG editor metadata, audio files,
                  3D models, archives
  licence         every binary file and every vendored third-party file is covered by licence_inventory.tsv
  github          files > 50 MB (> 10 MB listed), total size, .github/workflows, case-colliding paths, links to the
                  private Forgejo, relative markdown links that point nowhere
  commit          (--git) identity of author/committer (also every needle in them), one parent = --base, message,
                  extra headers
  objects         (--git with --base) every object reachable from REV and not from BASE belongs to REV's tree

  scan_snapshot.py (--dir D | --git R --rev REV [--base REF]) --site SITE.json [--allowlist TSV] [--profile server|pc]
      [--secrets-dir DIR ...] [--avatar-stores DIR ...] [--private DIR] [--host-needles] [--history-repo R ...]
      [--pc-needles] [--identity "Name <email>"] [--report OUT.json]

Exit 1 when a finding is not covered by the allowlist (tab-separated: scanner, path glob, key or *, reason — a reason
is required), or when a scanner the profile requires could not run. Python 3.12; PyYAML only for private-data.
"""
from __future__ import annotations

import argparse
import base64
import getpass
import hashlib
import json
import os
import re
import shutil
import socket
import subprocess
import sys
import tempfile
import urllib.parse
import zlib
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(HERE.parent / "secrecy"))
from snapshot import Rules, glob_re, read_tree, is_text  # noqa: E402

MAX_FILE = 50 * 1024 * 1024
LARGE_FILE = 10 * 1024 * 1024
MAX_TOTAL = 1024 * 1024 * 1024
EMAIL = re.compile(rb"(?<![A-Za-z0-9._%+-])[A-Za-z0-9._%+-]{1,64}@[A-Za-z0-9-]{1,63}(?:\.[A-Za-z0-9-]{1,63}){0,8}"
                   rb"\.[A-Za-z]{2,24}\b")
RESERVED = re.compile(r"(?:^|\.)(?:invalid|test|example|localhost|example\.(?:com|net|org)|users\.noreply\.github\.com)$",
                      re.I)
NOBODY = re.compile(r"^(?:noreply|no-reply)$", re.I)
SECRET_PATTERNS = [
    ("private-key-block", rb"-----BEGIN [A-Z ]*PRIVATE KEY-----"),
    ("anthropic-key", rb"sk-ant-[A-Za-z0-9_-]{20,}"),
    ("openai-style-key", rb"\bsk-[A-Za-z0-9]{32,}\b"),
    ("github-token", rb"\bgh[pousr]_[A-Za-z0-9]{30,}\b"),
    ("aws-access-key", rb"\bAKIA[0-9A-Z]{16}\b"),
    ("slack-token", rb"\bxox[abprs]-[A-Za-z0-9-]{10,}\b"),
    ("cloudflare-tunnel-token", rb"\beyJhIjoi[A-Za-z0-9_=-]{40,}"),
    ("bearer-token", rb"Bearer\s+[A-Za-z0-9._~+/-]{24,}"),
    ("credential-assignment",
     rb"""(?i)\b(?:password|passwd|secret|token|api[_-]?key)\b["']?\s*[:=]\s*["'][^"'\s$<>{}]{8,}["']"""),
]
AUDIO_EXT = {".wav", ".ogg", ".mp3", ".flac", ".m4a", ".aac", ".opus", ".aif", ".aiff", ".wma"}
MODEL_EXT = {".vrm", ".glb", ".gltf", ".fbx", ".blend", ".obj", ".dae", ".3ds", ".max", ".ma", ".mb", ".usdz"}
ARCHIVE_MAGIC = [(b"PK\x03\x04", "zip"), (b"\x1f\x8b", "gzip"), (b"7z\xbc\xaf\x27\x1c", "7z"), (b"Rar!", "rar"),
                 (b"\xfd7zXZ", "xz"), (b"BZh", "bzip2")]
UNIT_STOP = {"service", "timer", "tunnel", "daemon", "server", "worker", "online", "state", "backup", "preview", "host",
             "agent", "session", "remote", "runner", "prune", "local", "manager", "socket", "default", "target",
             "testserver", "devboard", "bot", "web", "api", "cms", "dev", "glue", "fleet", "idle", "free", "test",
             "desktop", "note", "update", "tools", "llm", "scan", "apply", "watch", "fetch", "poll"}


class Finding:
    def __init__(self, scanner: str, path: str, key: str, msg: str, line: int | None = None):
        self.scanner, self.path, self.key, self.msg, self.line = scanner, path, key, msg, line
        self.allowed_by: str | None = None

    def __str__(self):
        loc = f"{self.path}:{self.line}" if self.line else self.path
        return f"{self.scanner:15s} {loc} [{self.key}] {self.msg}"


def nid(kind: str, value: str) -> str:
    """Stable id of a needle that does not reveal it."""
    return f"{kind}:{hashlib.sha256(value.lower().encode()).hexdigest()[:10]}"


# ----------------------------------------------------------------------------------------------- input
def materialise(a, td: Path) -> Path:
    if a.dir:
        return Path(a.dir).resolve()
    root = td / "tree"
    root.mkdir()
    for path, mode, data in read_tree(a.git, a.rev):
        if data is None:
            (root / ".UNSUPPORTED").write_text(path)       # reported by the github scanner
            continue
        p = root / path
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_bytes(data)
        if mode == "120000":
            (root / ".SYMLINKS").open("a").write(path + "\n")
    return root


def iter_files(root: Path):
    for d, dirs, files in os.walk(root):
        dirs[:] = sorted(x for x in dirs if x != ".git")
        for f in sorted(files):
            p = Path(d) / f
            rel = p.relative_to(root).as_posix()
            if rel in (".UNSUPPORTED", ".SYMLINKS"):
                continue
            yield rel, p


_PDF_TEXT: dict[str, bytes] = {}


def have_pdf_text() -> bool:
    try:
        import pypdf  # noqa: F401
        return True
    except ImportError:
        return False


def pdf_text(data: bytes) -> bytes:
    """The text a reader sees in a PDF (glyphs mapped back through ToUnicode) — PDF renderers re-encode glyphs, so the
    raw and decompressed bytes do not show it (a CC BY footer was only visible this way). Needs pypdf; cached."""
    key = hashlib.sha256(data).hexdigest()
    if key not in _PDF_TEXT:
        out = b""
        try:
            import io
            import pypdf
            r = pypdf.PdfReader(io.BytesIO(data))
            parts = [p.extract_text() or "" for p in r.pages]
            parts += [str(v) for v in (r.metadata or {}).values()]
            out = "\n".join(parts).encode("utf-8", "replace")
        except Exception:     # noqa: BLE001 — missing pypdf or a PDF it cannot parse: the other views still apply
            out = b""
        _PDF_TEXT[key] = out
    return _PDF_TEXT[key]


def views(rel: str, data: bytes):
    """(label, bytes) views of a file in which needles are searched: the raw bytes, decompressed PDF streams, PNG
    compressed text chunks."""
    yield "raw", data
    if data[:5] == b"%PDF-":
        for m in re.finditer(rb"stream\r?\n", data):
            start = m.end()
            end = data.find(b"endstream", start)
            if end < 0:
                break
            try:
                yield "pdf-stream", zlib.decompressobj().decompress(data[start:end], 50 * 1024 * 1024)
            except zlib.error:
                pass
        text = pdf_text(data)
        if text:
            yield "pdf-text", text
    elif data[:8] == b"\x89PNG\r\n\x1a\n":
        for typ, body in png_chunks(data):
            if typ in (b"zTXt", b"iTXt"):
                try:
                    k, rest = body.split(b"\0", 1)
                    yield "png-text", k + b" " + zlib.decompress(rest[1:] if typ == b"zTXt" else rest.split(b"\0", 3)[-1])
                except (ValueError, zlib.error):
                    pass


def png_chunks(data: bytes):
    i = 8
    while i + 8 <= len(data):
        n = int.from_bytes(data[i:i + 4], "big")
        typ = data[i + 4:i + 8]
        yield typ, data[i + 8:i + 8 + n]
        i += 12 + n
        if typ == b"IEND":
            break


def line_of(data: bytes, off: int) -> int:
    return data.count(b"\n", 0, off) + 1


# ----------------------------------------------------------------------------------------------- needles
class Needle:
    def __init__(self, nid_: str, literal: str | None = None, regex: str | None = None, boundary: bool = False,
                 binary_too: bool = True, case: bool = False):
        self.id = nid_
        self.literal = literal
        if literal is not None:
            body = re.escape(literal.lower().encode() if not case else literal.encode())
            if boundary:
                body = rb"(?<![A-Za-z0-9])" + body + rb"(?![A-Za-z0-9])"
            self.rx = re.compile(body)
        else:
            self.rx = re.compile(regex.encode(), 0 if case else re.I)
        self.lower = literal is not None and not case
        self.utf16 = (literal.encode("utf-16-le") if literal is not None else None) if binary_too else None
        self.case = case


def static_needles(site: dict) -> list[Needle]:
    out = []
    for n in site.get("needles", []):
        if "literal" in n:
            out.append(Needle(f"site:{n['id']}", literal=n["literal"], boundary=n.get("boundary", False)))
        else:
            out.append(Needle(f"site:{n['id']}", regex=n["regex"]))
    return out


def _cmd(*args) -> str:
    try:
        return subprocess.run(args, capture_output=True, text=True, timeout=30).stdout
    except (OSError, subprocess.TimeoutExpired):
        return ""


def _name_variants(name: str) -> set[str]:
    return {name, name.replace("_", "-"), name.replace("_", ""), name.replace("-", "_"), name.replace("-", "")}


# ------------------------------------------------------------------------------------------- name needles (REQ-0024)
# The maintainer's real name is derived at run time from what the machine knows (git identity, account full name,
# e-mail local part, account/profile name) and is never written anywhere. Every name becomes the needles: the name as
# given, its words joined with "", " ", ".", "_", "-" in both word orders (multi-word names), and each word alone.
# Skip rule (each skipped needle is printed as "SKIPPED needle …: <reason>", never dropped silently):
#   - a single word shorter than NAME_MIN_WORD, a joined form shorter than NAME_MIN_JOINED ("too short"; a non-ASCII
#     character such as a kanji counts as two — it carries about as much as two Latin letters),
#   - a word of only digits ("digits only"), a generic account word ("generic word": NAME_GENERIC),
#   - the public identity of the snapshot or the GitHub owner ("public identity": published by design).
NAME_MIN_WORD = 4
NAME_MIN_JOINED = 6
NAME_GENERIC = {"user", "users", "admin", "administrator", "owner", "root", "guest", "default", "public", "test",
                "tester", "local", "home", "desktop", "laptop", "windows", "microsoft", "account", "github", "gitlab",
                "claude", "noreply", "runner", "build", "server", "student", "teacher", "class", "tensei", "dev"}
NAME_SPLIT = re.compile(r"[\s　._+\-]+")


def _name_weight(s: str) -> int:
    return sum(1 if ord(c) < 128 else 2 for c in s)


def name_forms(value: str) -> tuple[list[tuple[str, bool]], list[tuple[str, str]]]:
    """([(needle literal, word-boundary)], [(literal, skip reason)]) of one name. Joined forms of a multi-word name
    match anywhere (a name glued into an identifier is still the name); single words only as whole words."""
    words = [w for w in NAME_SPLIT.split(value.strip()) if w]
    keep: list[tuple[str, bool]] = []
    skip: list[tuple[str, str]] = []
    if len(words) >= 2:
        if _name_weight("".join(words)) >= NAME_MIN_JOINED:
            keep.append((value.strip(), False))                  # exactly as given (mixed separators)
        for order in (words, words[::-1]):
            for sep in ("", " ", ".", "_", "-"):
                j = sep.join(order)
                if _name_weight("".join(order)) >= NAME_MIN_JOINED:
                    keep.append((j, False))
                else:
                    skip.append((j, f"too short (joined form under {NAME_MIN_JOINED} characters)"))
    for w in words:
        if w.isdigit():
            skip.append((w, "digits only"))
        elif w.lower() in NAME_GENERIC:
            skip.append((w, "generic word"))
        elif _name_weight(w) < NAME_MIN_WORD:
            skip.append((w, f"too short (under {NAME_MIN_WORD} characters)"))
        else:
            keep.append((w, True))
    return keep, skip


def name_needles(sources: list[tuple[str, str]], public: set[str]) \
        -> tuple[list[tuple[str, str, bool, str]], list[dict]]:
    """sources: (kind, name) as read now. Returns raw needles (kind, literal, word-boundary, id) and the skipped ones
    (id, kind, length, reason — never the value). Ids are `name:<kind>:<n>`, numbered in the order of the sources —
    never a hash of the name."""
    raw, skipped, seen, num = [], [], set(), {}

    def next_id(kind):
        num[kind] = num.get(kind, 0) + 1
        return f"name:{kind}:{num[kind]}"
    pub = {p.lower() for p in public if p}
    for kind, name in sources:
        if not name or not name.strip():
            continue
        keep, skip = name_forms(name)
        for lit, boundary in keep:
            if lit.lower() in pub:
                skip.append((lit, "public identity (the snapshot's author / the GitHub owner)"))
            elif lit.lower() not in seen:
                seen.add(lit.lower())
                raw.append((kind, lit, boundary, next_id(kind)))
        for lit, why in skip:
            if lit.lower() not in seen:
                seen.add(lit.lower())
                skipped.append({"id": next_id(kind), "kind": kind, "length": _name_weight(lit), "reason": why})
    return raw, skipped


def _git_name(repo: str | None = None) -> str:
    """user.name as git resolves it: in REPO (repo-local, else global), or the global one."""
    return (_cmd("git", "-C", repo, "config", "user.name") if repo else
            _cmd("git", "config", "--global", "user.name")).strip()


def _gecos_name(user: str) -> str:
    """The full-name field of the account (`getent passwd`), e.g. 'Taro Example,,,' → 'Taro Example'."""
    line = _cmd("getent", "passwd", user).strip()
    parts = line.split(":")
    return parts[4].split(",")[0].strip() if len(parts) >= 7 else ""


def _windows_full_name(user: str) -> str:
    """The Windows account's full name (NetUserGetInfo level 10; for a Microsoft account the display name)."""
    if os.name != "nt" or not user:
        return ""
    try:
        import ctypes
        from ctypes import wintypes

        class UserInfo10(ctypes.Structure):
            _fields_ = [("name", wintypes.LPWSTR), ("comment", wintypes.LPWSTR), ("usr_comment", wintypes.LPWSTR),
                        ("full_name", wintypes.LPWSTR)]
        net = ctypes.WinDLL("netapi32")
        buf = ctypes.POINTER(UserInfo10)()
        if net.NetUserGetInfo(None, user, 10, ctypes.byref(buf)) != 0:
            return ""
        try:
            return (buf.contents.full_name or "").strip()
        finally:
            net.NetApiBufferFree(buf)
    except (OSError, AttributeError, ValueError):
        return ""


def _email_local_name(email: str) -> str:
    local = email.split("@")[0] if "@" in email else ""
    return "" if not local or NOBODY.match(local) else local


def host_needles(history_repos: list[str], secrets_dirs: list[Path], public: set[str] = frozenset()) \
        -> tuple[list[Needle], dict, dict]:
    """Needles of THIS host, derived now and never stored. Returns (needles, counts per kind, name info)."""
    raw: list[tuple[str, str, bool]] = []          # (kind, value, word-boundary)
    name_src: list[tuple[str, str]] = []           # (kind, real-name source) → name_needles()
    user = getpass.getuser()
    name_src.append(("host-gecos-name", _gecos_name(user)))
    name_src.append(("host-git-name", _git_name()))
    home = str(Path.home())
    raw += [("host-user", user, True), ("host-home", home, False)]
    for h in {socket.gethostname(), socket.getfqdn()}:
        if h and h not in ("localhost", "localhost.localdomain"):
            raw.append(("host-name", h, True))
    for line in _cmd("ip", "-o", "addr", "show").splitlines():
        m = re.search(r"\binet6?\s+([0-9a-f.:]+)/", line)
        if not m:
            continue
        ip = m.group(1)
        if ip.startswith(("127.", "::1", "fe80:")) or ip == "::":
            continue
        raw.append(("host-ip", ip, True))
    hm = Path.home()
    try:
        entries = sorted(x.name for x in hm.iterdir())
    except OSError:
        entries = []
    names = set(entries)
    for e in entries:
        if e.startswith("class_tensei") or e.startswith("."):
            continue
        if f"{e}_state" in names or f"{e}_worktrees" in names:
            for v in _name_variants(e):
                if len(v) >= 4:
                    raw.append(("host-project", v, True))
    unit_dir = hm / ".config" / "systemd" / "user"
    if unit_dir.is_dir():
        for u in sorted(unit_dir.iterdir()):
            base = re.sub(r"\.(service|timer|socket|target|path|mount)$", "", u.name)
            if base.startswith("class-tensei") or not u.is_file() and not u.is_symlink():
                continue
            if base.endswith(".wants") or base == u.name:
                continue
            first = re.split(r"[-_@.]", base)[0]     # the project prefix of the unit, e.g. <project>-web
            for t in (base, first):
                if len(t) >= 4 and t.lower() not in UNIT_STOP and not t.isdigit():
                    for v in _name_variants(t):
                        raw.append(("host-unit", v, True))
    emails = set()
    for r in history_repos:
        emails |= set(_cmd("git", "-C", r, "log", "--all", "--format=%ae%n%ce").split())
        emails.add(_cmd("git", "-C", r, "config", "user.email").strip())
        name_src.append(("host-git-name", _git_name(r)))
        names_ = set(_cmd("git", "-C", r, "log", "--all", "--format=%an%n%cn").splitlines())
        for n in sorted(names_):          # every author/committer name (the name rules apply: name_forms)
            if n and n.lower() not in ("claude", "github"):
                name_src.append(("history-name", n))
    for e in sorted(emails):
        if not e or "@" not in e:
            continue
        local, dom = e.rsplit("@", 1)
        if RESERVED.search(dom) or NOBODY.match(local) or dom == "anthropic.com":
            continue
        raw.append(("history-email", e, False))
        if len(local) >= 5:
            raw.append(("history-email-local", local, True))
        name_src.append(("history-email-name", _email_local_name(e)))
    for d in secrets_dirs:
        tok = d / "tunnel_token"
        if tok.is_file():
            for v in tunnel_token_fields(tok.read_text(errors="replace").strip()):
                raw.append(("cloudflare-id", v, False))
    return _with_names(raw, name_src, public)


def _with_names(raw, names, public) -> tuple[list[Needle], dict, dict]:
    nraw, skipped = name_needles(names, public)
    needles, counts = _mk(raw + nraw)
    # distinct name literals searched (one that equals an earlier needle, e.g. the account name, is searched once)
    info = {"sources": {}, "skipped": skipped, "needles": len({r[1].lower() for r in nraw})}
    for kind, v in names:
        info["sources"][kind] = info["sources"].get(kind, 0) + (1 if v and v.strip() else 0)
    return needles, counts, info


def pc_needles(public: set[str] = frozenset()) -> tuple[list[Needle], dict, dict]:
    raw = []
    names: list[tuple[str, str]] = [("pc-git-name", _git_name()), ("pc-git-name", _git_name("."))]
    for var, kind in (("USERNAME", "pc-user"), ("COMPUTERNAME", "pc-computer"), ("USER", "pc-user")):
        v = os.environ.get(var, "")
        if len(v) >= 3:
            raw.append((kind, v, True))
    account = os.environ.get("USERNAME") or os.environ.get("USER") or ""
    names.append(("pc-account-name", account))
    names.append(("pc-account-full-name", _windows_full_name(account)))
    prof = os.environ.get("USERPROFILE") or str(Path.home())
    if prof:
        names.append(("pc-account-name", re.split(r"[\\/]", prof.rstrip("\\/"))[-1]))
        raw.append(("pc-profile", prof, False))
        raw.append(("pc-profile", prof.replace("\\", "/"), False))
        m = re.match(r"^([A-Za-z]):[\\/](.*)$", prof)
        if m:
            raw.append(("pc-profile", f"/{m.group(1).lower()}/{m.group(2)}".replace("\\", "/"), False))
            raw.append(("pc-profile", prof.replace("\\", "\\\\"), False))
    em = _cmd("git", "config", "--global", "user.email").strip()
    if em:
        raw.append(("pc-git-email", em, False))
        local = em.split("@")[0]
        if len(local) >= 5:
            raw.append(("pc-git-email-local", local, True))
        names.append(("pc-email-name", _email_local_name(em)))
    sshdir = Path.home() / ".ssh"
    for cfg in sorted(sshdir.glob("*config*")) if sshdir.is_dir() else []:
        try:
            text = cfg.read_text(errors="replace")
        except OSError:
            continue
        for line in text.splitlines():
            m = re.match(r"^\s*(Host|HostName|User|ProxyCommand|IdentityFile)\s+(.+?)\s*$", line, re.I)
            if not m:
                continue
            key = m.group(1).lower()
            for v in m.group(2).split():
                if key == "hostname" and len(v) >= 4:
                    raw.append(("pc-ssh-host", v, True))
                elif key == "host" and len(v) >= 4 and v not in ("*", "github.com") and "*" not in v:
                    raw.append(("pc-ssh-alias", v, True))
                elif key == "identityfile":
                    raw.append(("pc-ssh-key", Path(v).name, True))
                elif key == "proxycommand":
                    for w in re.findall(r"[A-Za-z0-9.-]+\.[a-z]{2,}", v):
                        raw.append(("pc-ssh-proxy-host", w, True))
    return _with_names(raw, names, public)


def _mk(raw) -> tuple[list[Needle], dict]:
    """raw: (kind, value, word-boundary[, id]) — an explicit id replaces the hash id (name needles: a hash of a
    person's name could be reversed with a list of names, so they are numbered instead)."""
    seen, out, counts = set(), [], {}
    for kind, v, b, *given in raw:
        if not v or (len(v) < 3 and not given) or v.lower() in seen:   # one needle per value: the first kind names it
            continue
        seen.add(v.lower())
        out.append(Needle(given[0] if given else nid(kind, v), literal=v, boundary=b))
        counts[kind] = counts.get(kind, 0) + 1
    return out, counts


def tunnel_token_fields(tok: str) -> list[str]:
    try:
        obj = json.loads(base64.b64decode(tok + "=" * (-len(tok) % 4)))
    except (ValueError, json.JSONDecodeError):
        return []
    return [str(v) for v in obj.values() if isinstance(v, str) and len(v) >= 8] if isinstance(obj, dict) else []


def scan_needles(root: Path, needles: list[Needle], findings: list, scanner="needles"):
    if not needles:
        return
    for rel, p in iter_files(root):
        low_name = rel.lower().encode()
        for n in needles:
            if n.rx.search(low_name if n.lower else rel.encode()):
                findings.append(Finding(scanner, rel, n.id, "in the file name"))
        data = p.read_bytes()
        text = is_text(data)
        for label, v in views(rel, data):
            low = v.lower()
            for n in needles:
                m = n.rx.search(low if n.lower else v)
                if m:
                    findings.append(Finding(scanner, rel, n.id, f"in the content ({label})",
                                            line_of(v, m.start()) if label == "raw" and text else None))
                elif not text and n.utf16 and label == "raw":
                    hay = v if n.case else v.lower()
                    if (n.utf16 if n.case else n.utf16.lower()) in hay:
                        findings.append(Finding(scanner, rel, n.id, "in the content (UTF-16)"))


# ----------------------------------------------------------------------------------------------- secret values
TOKEN_SPLIT = re.compile(r"[\s\"'=,;:<>()\[\]{}|\\]+")


def secret_values(dirs: list[Path]) -> list[tuple[str, bytes, bool]]:
    """(source id, value, text-only) — every value that must never appear; read into memory only."""
    vals: list[tuple[str, str]] = []
    for d in dirs:
        for p in sorted(d.rglob("*")) if d.is_dir() else []:
            if not p.is_file():
                continue
            try:
                text = p.read_text(encoding="utf-8").strip()
            except (UnicodeDecodeError, OSError):
                continue
            src = nid("secret-file", p.name)
            cand = [text] + [ln.strip() for ln in text.splitlines()]
            if p.suffix == ".json":
                try:
                    cand += [str(x) for x in _json_leaves(json.loads(text))]
                except json.JSONDecodeError:
                    pass
            if p.suffix == ".tsv":       # id <TAB> nickname <TAB> value…: the fixture's id/nickname are public
                cand += [c.strip() for ln in text.splitlines() if not ln.startswith("#") for c in ln.split("\t")[2:]]
            if "PRIVATE KEY" in text or p.name.endswith(".pub"):
                cand += [w for ln in text.splitlines() for w in ln.split() if len(w) >= 16 or "@" in w]
            cand = [c for c in cand if not re.match(r"^-----(BEGIN|END) [A-Z ]+-----$", c)]
            for t in TOKEN_SPLIT.split(text):
                for part in re.split(r"/+", t):
                    if (len(part) >= 10 and re.search(r"\d", part) and re.search(r"[A-Za-z]", part)) or \
                            re.fullmatch(r"[0-9a-f]{24,}", part):
                        cand.append(part)
            m = re.search(r"Bearer\s+(\S+)", text)
            if m:
                cand.append(m.group(1).strip("'\""))
            cand += [m.group(1) for m in re.finditer(r"/(?:accounts|zones|tunnels)/([0-9a-f]{32})", text)]
            if p.name == "tunnel_token":
                cand += tunnel_token_fields(text)
            for c in cand:
                if len(c) >= 6 and not c.startswith("#"):
                    vals.append((src, c))
    out, seen = [], set()
    for src, v in vals:
        if v in seen:
            continue
        seen.add(v)
        for enc in encodings(v):
            out.append((src, enc, len(v) < 8))
    return out


def _json_leaves(o):
    if isinstance(o, dict):
        for k, v in o.items():
            yield from _json_leaves(v)
    elif isinstance(o, list):
        for v in o:
            yield from _json_leaves(v)
    elif isinstance(o, str) and len(o) >= 6:
        yield o


def encodings(v: str) -> list[bytes]:
    b = v.encode()
    out = {b}
    if len(b) >= 8:
        for i in range(3):
            part = b[i:]
            k = len(part) // 3 * 4
            if k >= 12:
                out.add(base64.b64encode(part)[:k])
                out.add(base64.urlsafe_b64encode(part)[:k])
        q = urllib.parse.quote(v, safe="").encode()
        out.add(q)
        out.add(urllib.parse.quote_plus(v).encode())
        if len(b) >= 8:
            out.add(b.hex().encode())
        out.add(v.encode("utf-16-le"))
        out.add(json.dumps(v)[1:-1].encode())
    return sorted(out)


def scan_secret_values(root: Path, values, findings: list):
    for rel, p in iter_files(root):
        data = p.read_bytes()
        text = is_text(data)
        all_views = list(views(rel, data))
        for src, v, short in values:
            if short and not text:
                continue
            if v in rel.encode():
                findings.append(Finding("secret-values", rel, src, "a secret value in the file name"))
            for label, view in all_views:
                if short:
                    hit = re.search(rb"(?<![A-Za-z0-9])" + re.escape(v) + rb"(?![A-Za-z0-9])", view)
                    off = hit.start() if hit else -1
                else:
                    off = view.find(v)
                    if off < 0 and re.fullmatch(rb"[0-9a-f]+", v):
                        off = view.find(v.upper())
                if off >= 0:
                    findings.append(Finding("secret-values", rel, src, f"contains a secret value ({label})",
                                            line_of(view, off) if text and label == "raw" else None))
                    break


# ----------------------------------------------------------------------------------------------- simple scanners
def scan_patterns(root: Path, findings: list):
    rxs = [(k, re.compile(rx)) for k, rx in SECRET_PATTERNS]
    for rel, p in iter_files(root):
        data = p.read_bytes()
        for label, v in views(rel, data):
            for k, rx in rxs:
                m = rx.search(v)
                if m:
                    findings.append(Finding("secret-patterns", rel, k, f"secret-like string ({label})",
                                            line_of(v, m.start()) if label == "raw" else None))


def email_ok(addr: str) -> bool:
    local, _, dom = addr.rpartition("@")
    return bool(RESERVED.search(dom)) or bool(NOBODY.match(local))


def scan_emails(root: Path, findings: list):
    for rel, p in iter_files(root):
        data = p.read_bytes()
        for label, v in views(rel, data):
            if b"@" not in v:
                continue
            for m in EMAIL.finditer(v):
                a = m.group(0).decode("ascii", "replace")
                if not email_ok(a):
                    findings.append(Finding("emails", rel, nid("email", a), f"e-mail address ({label})",
                                            line_of(v, m.start()) if label == "raw" else None))


def scan_gitleaks(root: Path, findings: list, exe: str) -> None:
    with tempfile.TemporaryDirectory() as td:
        rep = Path(td) / "gl.json"
        r = subprocess.run([exe, "dir", str(root), "--no-banner", "--redact", "--report-format", "json",
                            "--report-path", str(rep), "--exit-code", "0", "--max-target-megabytes", "60",
                            "--log-level", "error"], capture_output=True, text=True, timeout=900)
        if r.returncode != 0 or not rep.is_file():
            raise RuntimeError(f"gitleaks failed (exit {r.returncode})")
        for f in json.loads(rep.read_text() or "[]"):
            path = Path(f.get("File", "")).resolve()
            try:
                rel = path.relative_to(root).as_posix()
            except ValueError:
                rel = str(f.get("File"))
            findings.append(Finding("gitleaks", rel, f.get("RuleID", "?"), "gitleaks finding (redacted)",
                                    f.get("StartLine")))


def scan_binary_meta(root: Path, findings: list, report: dict):
    report["pdf_metadata"] = {}
    for rel, p in iter_files(root):
        data = p.read_bytes()
        ext = Path(rel).suffix.lower()
        if data[:5] == b"%PDF-":
            keys = {}
            for label, v in views(rel, data):
                for m in re.finditer(rb"/(Author|Creator|Producer|Title|Subject|Keywords)\s*(\((?:\\.|[^\\)])*\)|<[0-9A-Fa-f]*>)", v):
                    keys.setdefault(m.group(1).decode(), m.group(2)[1:-1].decode("latin1"))
                if b"<x:xmpmeta" in v or b"<?xpacket" in v:
                    findings.append(Finding("binary-meta", rel, "pdf-xmp", "PDF carries XMP metadata"))
            report["pdf_metadata"][rel] = sorted(keys)
            if keys.get("Author", "") not in ("", "class_tensei"):
                findings.append(Finding("binary-meta", rel, "pdf-author", "PDF /Author is not empty or class_tensei"))
        elif data[:8] == b"\x89PNG\r\n\x1a\n":
            for typ, body in png_chunks(data):
                if typ in (b"tEXt", b"zTXt", b"iTXt", b"eXIf"):
                    key = body.split(b"\0", 1)[0][:40].decode("latin1") if typ != b"eXIf" else "exif"
                    findings.append(Finding("binary-meta", rel, f"png-{typ.decode()}", f"PNG metadata chunk {key!r}"))
        elif data[:3] == b"\xff\xd8\xff":
            i = 2
            while i + 4 <= len(data) and data[i] == 0xFF:
                marker = data[i + 1]
                if marker in (0xD9, 0xDA):
                    break
                seg = int.from_bytes(data[i + 2:i + 4], "big")
                if marker == 0xE1 or marker == 0xFE or 0xE2 <= marker <= 0xEF and marker != 0xE0:
                    findings.append(Finding("binary-meta", rel, f"jpeg-app{marker - 0xE0:x}" if marker != 0xFE else
                                            "jpeg-comment", "JPEG metadata segment"))
                i += 2 + seg
        if ext == ".svg" and re.search(rb"inkscape:|sodipodi:|export-filename|xmlns:dc=|<metadata", data):
            findings.append(Finding("binary-meta", rel, "svg-metadata", "SVG editor metadata"))
        if ext in AUDIO_EXT or data[:4] in (b"OggS", b"fLaC") or data[:3] == b"ID3" or \
                (data[:4] == b"RIFF" and data[8:12] == b"WAVE"):
            findings.append(Finding("binary-meta", rel, "audio",
                                    "audio file (the generated voice is not redistributable: REQ-0020 D6)"))
        if ext in MODEL_EXT or data[:4] == b"glTF" or data[:18] == b"Kaydara FBX Binary" or data[:7] == b"BLENDER":
            findings.append(Finding("binary-meta", rel, "3d-model", "3D model / avatar file"))
        for magic, kind in ARCHIVE_MAGIC:
            if data.startswith(magic):
                findings.append(Finding("binary-meta", rel, f"archive-{kind}", "archive (contents not inspected)"))


def scan_licence(root: Path, findings: list, inventory: Path):
    rows = []
    for ln in inventory.read_text(encoding="utf-8").splitlines():
        if not ln.strip() or ln.startswith("#"):
            continue
        parts = ln.split("\t")
        if len(parts) < 3 or not parts[1].strip():
            findings.append(Finding("licence", inventory.name, "bad-row", f"inventory row needs glob, licence, source"))
            continue
        rows.append((glob_re(parts[0].strip()), parts[0].strip(), parts[1].strip(), parts[3].strip() if len(parts) > 3 else ""))
    vendored = [glob_re(g) for g in ("unity/Assets/TextMesh Pro/**", "core/Plugins/**", "core/MoonSharp~/**", "**/ThirdParty/**",
                                     "**/third_party/**", "**/vendor/**", "LICENSES/**")]
    for rel, p in iter_files(root):
        binary = b"\0" in p.read_bytes()[:8000]
        if not binary and not any(v.match(rel) for v in vendored):
            continue
        hit = next((r for r in rows if r[0].match(rel)), None)
        if hit is None:
            findings.append(Finding("licence", rel, "uncovered",
                                    "binary or vendored file not in tools/publish/licence_inventory.tsv"))
        elif hit[2].lower() in ("exclude", "unknown", "unclear"):
            findings.append(Finding("licence", rel, hit[1], f"licence {hit[2]} — must not be published"))
    if not (root / "docs" / "THIRD_PARTY.md").is_file():
        findings.append(Finding("licence", "docs/THIRD_PARTY.md", "missing", "licence inventory document missing"))


def scan_github(root: Path, findings: list, report: dict):
    total, large, lower = 0, [], {}
    for rel, p in iter_files(root):
        n = p.stat().st_size
        total += n
        if n > LARGE_FILE:
            large.append((rel, n))
        if n > MAX_FILE:
            findings.append(Finding("github", rel, "file-over-50MB", f"{n} bytes"))
        if rel.lower() in lower:
            findings.append(Finding("github", rel, "case-collision", f"differs only in case from {lower[rel.lower()]}"))
        lower[rel.lower()] = rel
        if rel.startswith(".github/workflows/"):
            findings.append(Finding("github", rel, "github-workflow", "would run on GitHub's runners"))
        if rel.endswith(".md") or rel.endswith(".html"):
            text = p.read_text(encoding="utf-8", errors="replace")
            # code (fenced blocks, inline spans) is not linked by GitHub: blank it, keep the line numbers
            text = re.sub(r"```.*?```", lambda m: re.sub(r"[^\n]", " ", m.group(0)), text, flags=re.S)
            text = re.sub(r"`[^`\n]*`", lambda m: " " * len(m.group(0)), text)
            for m in re.finditer(r"https?://(?:127\.0\.0\.1|localhost|\[::1\]):894[01]\b", text):
                findings.append(Finding("github", rel, "private-forgejo-link", "absolute link to the private Forgejo",
                                        text.count("\n", 0, m.start()) + 1))
        if rel.endswith(".md"):
            text = p.read_text(encoding="utf-8", errors="replace")
            base = Path(rel).parent
            for m in re.finditer(r"(?<!!)\[[^\]]*\]\(\s*<?([^)\s>]+)>?", text):
                t = m.group(1)
                if re.match(r"^[a-zA-Z][a-zA-Z0-9+.-]*:|^#|^/", t):
                    continue
                target = os.path.normpath(base / urllib.parse.unquote(t.split("#", 1)[0])).replace("\\", "/")
                if target.startswith("..") or not (root / target).exists():
                    findings.append(Finding("github", rel, "dangling-link", "relative link to a missing path",
                                            text.count("\n", 0, m.start()) + 1))
    for marker, key in ((".UNSUPPORTED", "submodule"), (".SYMLINKS", "symlink")):
        if (root / marker).exists():
            findings.append(Finding("github", (root / marker).read_text().split()[0], key, "not allowed in a snapshot"))
    if total > MAX_TOTAL:
        findings.append(Finding("github", ".", "total-size", f"{total} bytes"))
    report["total_bytes"] = total
    report["large_files"] = sorted(large, key=lambda x: -x[1])


def scan_exclusions(root: Path, rules: Rules, findings: list):
    for rel, _p in iter_files(root):
        g = rules.excluded(rel)
        if g:
            findings.append(Finding("exclusions", rel, g, "path is excluded by the site rules"))


def scan_avatar(root: Path, stores: list[Path], findings: list) -> int:
    import avatar_leaks
    hashes = avatar_leaks.store_hashes(stores, memo=None)
    for rel, why in avatar_leaks.scan_dir(root, hashes):
        findings.append(Finding("avatar", Path(rel).as_posix(), "private-avatar", why))
    # every file (any type, ≥ 256 bytes) under the stores: renders, reports and PDFs made before the provenance tag
    # existed are private too — an identical copy in the snapshot is a leak
    every = set()
    for s in stores:
        for d, _dirs, files in os.walk(s) if s.is_dir() else ():
            for f in files:
                p = Path(d) / f
                try:
                    if p.is_file() and 256 <= p.stat().st_size <= 200 * 1024 * 1024:
                        every.add(hashlib.sha256(p.read_bytes()).hexdigest())
                except OSError:
                    pass
    for rel, p in iter_files(root):
        if p.stat().st_size >= 256 and hashlib.sha256(p.read_bytes()).hexdigest() in every:
            findings.append(Finding("avatar", rel, "identical-private-file", "identical to a file in a private store"))
    return len(hashes | every)


def scan_private(root: Path, private: Path, findings: list) -> dict:
    sys.path.insert(0, str(HERE.parent / "gates"))
    import yaml
    import check_private_leak as cpl
    seq, rows_needles, lane_needles = cpl.needles(private)
    extra = []          # (the price table is not hidden: students see every price in the shop)
    cfg = private / "pipeline" / "config.yaml"
    if cfg.is_file():
        seed = yaml.safe_load(cfg.read_text()).get("master_seed")
        if seed is not None and len(str(seed)) >= 5:
            extra.append(("production master seed", re.compile(rf"(?<![0-9]){seed}(?![0-9])")))
    hashes = set()
    for p in private.rglob("*"):
        if p.is_file() and ".git" not in p.parts and p.stat().st_size >= 64:
            hashes.add(hashlib.sha256(p.read_bytes()).hexdigest())
    for rel, p in iter_files(root):
        data = p.read_bytes()
        if hashlib.sha256(data).hexdigest() in hashes:
            findings.append(Finding("private-data", rel, "identical-file", "identical to a file of the private repo"))
        if not is_text(data) or len(data) > 2_000_000:
            continue
        text = data.decode("utf-8")
        if seq.search(text):
            findings.append(Finding("private-data", rel, "cooldown-table", "hidden cooldown table"))
        if any(cpl.block_in(text, b) for b in rows_needles):
            findings.append(Finding("private-data", rel, "map-rows", "production map rows"))
        if any(rx.search(text) for rx in lane_needles):
            findings.append(Finding("private-data", rel, "lane-cells", "production lane cells"))
        for what, rx in extra:
            if rx.search(text):
                findings.append(Finding("private-data", rel, what.replace(" ", "-"), what))
    return {"row_blocks": len(rows_needles), "lanes": len(lane_needles), "extra": len(extra), "files": len(hashes)}


# ----------------------------------------------------------------------------------------------- commit + objects
def git_out(repo: str, *args: str) -> str:
    r = subprocess.run(["git", "-C", repo, *args], capture_output=True, text=True)
    if r.returncode:
        raise RuntimeError(f"git {' '.join(args[:2])}: {r.stderr.strip()}")
    return r.stdout


def scan_commit(repo: str, rev: str, base: str | None, identity: str | None, needles, values, findings: list,
                report: dict):
    raw = git_out(repo, "cat-file", "commit", rev)
    head, _, msg = raw.partition("\n\n")
    hdr = [ln.split(" ", 1) for ln in head.splitlines()]
    keys = [k for k, _ in hdr]
    parents = [v for k, v in hdr if k == "parent"]
    report["commit"] = {"sha": git_out(repo, "rev-parse", rev).strip(), "parents": parents,
                        "headers": sorted(set(keys))}
    for k in set(keys) - {"tree", "parent", "author", "committer"}:
        findings.append(Finding("commit", "<commit>", f"header-{k}", "unexpected commit header"))
    for who in ("author", "committer"):
        v = next((v for k, v in hdr if k == who), "")
        ident = re.sub(r"\s+\d+\s+[+-]\d{4}$", "", v)
        if identity and ident != identity:
            findings.append(Finding("commit", "<commit>", f"{who}-identity", f"{who} is not the publication identity"))
        for m in EMAIL.finditer(v.encode()):
            if not email_ok(m.group(0).decode()):
                findings.append(Finding("commit", "<commit>", f"{who}-email", "private e-mail address"))
        b = ident.encode()
        for n in needles:              # a name, user or host in the identity itself (REQ-0024)
            if n.rx.search(b.lower() if n.lower else b):
                findings.append(Finding("commit", "<commit>", f"{who}:{n.id}", f"needle in the {who} field"))
    if base:
        base_sha = git_out(repo, "rev-parse", base + "^{commit}").strip()
        if parents != [base_sha]:
            findings.append(Finding("commit", "<commit>", "parent", "the only parent must be the base (GitHub main)"))
    b = msg.encode()
    low = b.lower()
    for n in needles:
        if n.rx.search(low if n.lower else b):
            findings.append(Finding("commit", "<commit message>", n.id, "needle in the commit message"))
    for src, v, _short in values:
        if v in b:
            findings.append(Finding("commit", "<commit message>", src, "secret value in the commit message"))
    for m in EMAIL.finditer(b):
        if not email_ok(m.group(0).decode()):
            findings.append(Finding("commit", "<commit message>", "email", "e-mail address in the commit message"))


def scan_objects(repo: str, rev: str, base: str, findings: list, report: dict):
    new = git_out(repo, "rev-list", "--objects", rev, "--not", base).split("\n")
    new_ids = {ln.split(" ", 1)[0] for ln in new if ln.strip()}
    commit = git_out(repo, "rev-parse", rev).strip()
    tree = git_out(repo, "rev-parse", rev + "^{tree}").strip()
    tree_ids = {tree} | {ln.split()[2] for ln in git_out(repo, "ls-tree", "-r", "-t", rev).splitlines() if ln}
    stray = new_ids - tree_ids - {commit}
    n_commits = int(git_out(repo, "rev-list", "--count", f"{base}..{rev}").strip())
    report["objects"] = {"new": len(new_ids), "tree_objects": len(tree_ids), "stray": len(stray),
                         "commits_ahead_of_base": n_commits}
    if stray:
        findings.append(Finding("objects", "<objects>", "stray", f"{len(stray)} object(s) outside the snapshot tree"))
    if n_commits != 1:
        findings.append(Finding("objects", "<objects>", "commit-count", f"{n_commits} commits ahead of base (want 1)"))


# ----------------------------------------------------------------------------------------------- allowlist + main
def load_allowlist(path: Path | None, findings_out: list) -> list:
    rows = []
    if not path or not path.is_file():
        return rows
    for i, ln in enumerate(path.read_text(encoding="utf-8").splitlines(), 1):
        if not ln.strip() or ln.startswith("#"):
            continue
        parts = ln.split("\t")
        if len(parts) != 4 or len(parts[3].strip()) < 10:
            findings_out.append(Finding("allowlist", f"{path.name}", f"row-{i}",
                                        "allowlist row needs 4 tab-separated fields and a reason"))
            continue
        rows.append({"scanner": parts[0].strip(), "glob": parts[1].strip(), "rx": glob_re(parts[1].strip()),
                     "key": parts[2].strip(), "reason": parts[3].strip(), "row": i, "used": 0})
    return rows


def apply_allowlist(findings: list, rows: list):
    for f in findings:
        for r in rows:
            if r["scanner"] == f.scanner and r["rx"].match(f.path) and r["key"] in ("*", f.key):
                f.allowed_by = f"row {r['row']}"
                r["used"] += 1
                break


PROFILES = {
    "server": {"gitleaks", "secret-values", "host-needles", "name-needles", "avatar", "private-data", "pdf-text"},
    "pc": {"secret-values", "pc-needles", "name-needles", "avatar"},
    "test": set(),
}


def public_identity(site: dict) -> set[str]:
    """Names that are public by design: the snapshot's author name and the GitHub owner (never name needles)."""
    out = {str(site.get("identity", {}).get("name", ""))}
    m = re.match(r"https://github\.com/([^/]+)/", str(site.get("github", {}).get("https", "")))
    if m:
        out.add(m.group(1))
    return {x for x in out if x}


def main(argv=None) -> int:
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--dir")
    ap.add_argument("--git")
    ap.add_argument("--rev", default="HEAD")
    ap.add_argument("--base")
    ap.add_argument("--site", required=True)
    ap.add_argument("--allowlist")
    ap.add_argument("--inventory", default=str(HERE / "licence_inventory.tsv"))
    ap.add_argument("--profile", choices=sorted(PROFILES), default="test")
    ap.add_argument("--secrets-dir", action="append", default=[])
    ap.add_argument("--avatar-stores", nargs="*", default=None)
    ap.add_argument("--private")
    ap.add_argument("--host-needles", action="store_true")
    ap.add_argument("--history-repo", action="append", default=[])
    ap.add_argument("--pc-needles", action="store_true")
    ap.add_argument("--gitleaks", default="auto", help="path, 'auto' (PATH lookup) or 'off'")
    ap.add_argument("--identity")
    ap.add_argument("--report")
    a = ap.parse_args(argv)
    if bool(a.dir) == bool(a.git):
        ap.error("give exactly one of --dir and --git")
    site = json.loads(Path(a.site).read_text(encoding="utf-8"))
    rules = Rules(site)
    findings: list[Finding] = []
    report: dict = {"input": a.dir or f"{a.git}@{a.rev}", "profile": a.profile, "scanners": {}}
    ran, skipped = set(), {}
    allow = load_allowlist(Path(a.allowlist) if a.allowlist else None, findings)
    secrets_dirs = [Path(d).expanduser() for d in a.secrets_dir]
    with tempfile.TemporaryDirectory(prefix="ct_scan_") as td:
        root = materialise(a, Path(td))
        report["files"] = sum(1 for _ in iter_files(root))

        def run(name, fn, *args):
            before = len(findings)
            fn(*args)
            ran.add(name)
            report["scanners"].setdefault(name, {})["findings"] = len(findings) - before

        run("exclusions", scan_exclusions, root, rules, findings)
        needles = static_needles(site)
        counts = {"site": len(needles)}
        public = public_identity(site)
        name_info = {"sources": {}, "skipped": [], "needles": 0}
        for flag, fn, label in ((a.host_needles, lambda: host_needles(a.history_repo, secrets_dirs, public),
                                 "host-needles"), (a.pc_needles, lambda: pc_needles(public), "pc-needles")):
            if not flag:
                continue
            dn, c, ni = fn()
            needles += dn
            counts.update(c)
            ran.add(label)
            for k, n in ni["sources"].items():
                name_info["sources"][k] = name_info["sources"].get(k, 0) + n
            name_info["skipped"] += ni["skipped"]
            name_info["needles"] += ni["needles"]
        if a.host_needles or a.pc_needles:
            if name_info["needles"]:
                ran.add("name-needles")
            else:
                skipped["name-needles"] = "no real-name source on this host gave a usable name"
            for s in name_info["skipped"]:
                print(f"SKIPPED needle {s['id']} ({s['length']} characters): {s['reason']}")
            for k, n in sorted(name_info["sources"].items()):
                if not n:
                    print(f"NOTE    name source {k}: empty on this host")
        if have_pdf_text():
            ran.add("pdf-text")           # PDF text as a reader sees it is one more view for every content scanner
        else:
            skipped["pdf-text"] = "pypdf not installed (PDF text view unavailable)"
        run("needles", scan_needles, root, needles, findings)
        report["scanners"]["needles"]["needles_by_kind"] = counts
        report["scanners"]["needles"]["names"] = name_info       # ids, kinds, lengths and reasons only
        values = secret_values(secrets_dirs) if secrets_dirs else []
        if values:
            run("secret-values", scan_secret_values, root, values, findings)
            report["scanners"]["secret-values"]["encoded_values"] = len(values)
        else:
            skipped["secret-values"] = "no --secrets-dir (or empty)"
        run("secret-patterns", scan_patterns, root, findings)
        exe = None if a.gitleaks == "off" else (shutil.which("gitleaks") if a.gitleaks == "auto" else a.gitleaks)
        if exe:
            try:
                run("gitleaks", scan_gitleaks, root, findings, exe)
            except (RuntimeError, OSError, subprocess.TimeoutExpired) as e:
                skipped["gitleaks"] = str(e)
        else:
            skipped["gitleaks"] = "not installed / off"
        run("emails", scan_emails, root, findings)
        if a.avatar_stores is not None:
            stores = [Path(s).expanduser() for s in a.avatar_stores]
            n = [0]
            run("avatar", lambda: n.__setitem__(0, scan_avatar(root, stores, findings)))
            report["scanners"]["avatar"]["store_hashes"] = n[0]
            report["scanners"]["avatar"]["stores_present"] = sum(1 for s in stores if s.is_dir())
        else:
            skipped["avatar"] = "no --avatar-stores"
        if a.private and (Path(a.private) / "balance").is_dir():
            info = {}
            run("private-data", lambda: info.update(scan_private(root, Path(a.private), findings)))
            report["scanners"]["private-data"].update(info)
        else:
            skipped["private-data"] = "no private repo"
        run("binary-meta", scan_binary_meta, root, findings, report)
        run("licence", scan_licence, root, findings, Path(a.inventory))
        run("github", scan_github, root, findings, report)
        if a.git:
            run("commit", scan_commit, a.git, a.rev, a.base, a.identity, needles, values, findings, report)
            if a.base:
                run("objects", scan_objects, a.git, a.rev, a.base, findings, report)
    apply_allowlist(findings, allow)
    missing = sorted(PROFILES[a.profile] - ran)
    bad = [f for f in findings if not f.allowed_by]
    for f in findings:
        print(("ALLOWED " if f.allowed_by else "FAIL    ") + str(f) + (f" ({f.allowed_by})" if f.allowed_by else ""))
    for k, why in sorted(skipped.items()):
        print(f"SKIPPED {k}: {why}")
    for m in missing:
        print(f"FAIL    profile {a.profile} requires scanner {m}, which did not run")
    report.update({"findings": [vars(f) | {"allowed_by": f.allowed_by} for f in findings], "skipped": skipped,
                   "missing_required": missing, "allowlist_unused": [r["row"] for r in allow if not r["used"]],
                   "ok": not bad and not missing})
    for r in allow:
        if not r["used"]:
            print(f"NOTE    allowlist row {r['row']} matched nothing")
    if a.report:
        Path(a.report).write_text(json.dumps(report, indent=1, ensure_ascii=False, default=str) + "\n", encoding="utf-8")
    print(f"{'ok' if report['ok'] else 'NOT READY'}: {report['files']} files, {len(bad)} finding(s), "
          f"{len(findings) - len(bad)} allowlisted, scanners run: {', '.join(sorted(ran))}")
    return 0 if report["ok"] else 1


if __name__ == "__main__":
    sys.exit(main())
