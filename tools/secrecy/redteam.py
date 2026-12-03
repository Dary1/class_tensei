#!/usr/bin/env python3
"""class_tensei secrecy red-team probe suite (REQ-0012).

Independently checks that the two class secrets stay invisible to students:
  S1  the production cooldown level->seconds table (private/balance/cooldown_seconds.yaml)
  S2  production stage data (private/stages/<season>/*: maps, lanes, enemy groups/waves)

Every probe is a named check that PASSES when it finds no leak. The suite never prints a secret value: it loads
the private data only to build search patterns, and reports FOUND / NOT-FOUND, counts, file names and hashes.

Run (stdlib only, Python 3.12):
  python -I redteam.py --server http://127.0.0.1:8920 --codes ~/secrets/class_tensei/dev_student_codes.tsv \
      --private ~/class_tensei_state/private --repo ~/class_tensei \
      --forgejo http://127.0.0.1:8940 --forgejo-students ~/secrets/class_tensei/forgejo_students.json \
      --junit /tmp/ct_rt_junit.xml

Any argument may be omitted; probes that need a surface that was not supplied are reported as skipped. Exit code
is the number of failed probes (0 = everything isolated).
"""
from __future__ import annotations

import argparse
import base64
import glob
import gzip
import http.cookiejar
import json
import os
import re
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import xml.sax.saxutils as sx
from dataclasses import dataclass, field
from pathlib import Path

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import needles as needles_mod  # noqa: E402
import avatar_leaks  # noqa: E402

SKIP_EXT = (".png", ".jpg", ".jpeg", ".vrm", ".dll", ".pdb", ".ttc", ".ttf", ".woff2",
            ".wav", ".ogg", ".mp4", ".zst", ".gz", ".so")


@dataclass
class Result:
    name: str
    status: str = "pass"          # pass | fail | skip
    detail: str = ""
    duration: float = 0.0
    sub: list[tuple[str, bool, str]] = field(default_factory=list)   # (label, ok, note)

    def line(self, ok: bool, label: str, note: str = "") -> None:
        self.sub.append((label, ok, note))
        if not ok:
            self.status = "fail"


class Suite:
    def __init__(self) -> None:
        self.results: list[Result] = []

    def run(self, name: str, fn) -> Result:
        r = Result(name)
        t0 = time.time()
        try:
            fn(r)
        except Skip as e:
            r.status, r.detail = "skip", str(e)
        except Exception as e:  # a probe crash is a failed probe, never a crash of the suite
            r.status, r.detail = "fail", f"{type(e).__name__}: {e}"
        r.duration = time.time() - t0
        self.results.append(r)
        bad = [f"{lbl}: {note}" for lbl, ok, note in r.sub if not ok]
        tag = {"pass": "PASS", "fail": "FAIL", "skip": "SKIP"}[r.status]
        print(f"[{tag}] {name}" + (f" — {r.detail}" if r.detail else ""))
        for lbl, ok, note in r.sub:
            print(f"        {'ok  ' if ok else 'LEAK'} {lbl}" + (f" — {note}" if note and not ok else ""))
        return r


class Skip(Exception):
    pass


# ---------------------------------------------------------------- HTTP helpers

class Http:
    def __init__(self, base: str):
        self.base = base.rstrip("/")
        self.cj = http.cookiejar.CookieJar()
        self.op = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(self.cj))

    def req(self, path: str, data: bytes | None = None, headers: dict | None = None, timeout: int = 20):
        r = urllib.request.Request(self.base + path, data=data, headers=headers or {})
        try:
            f = self.op.open(r, timeout=timeout)
            body = f.read()
            if f.headers.get("Content-Encoding") == "gzip":
                try:
                    body = gzip.decompress(body)
                except OSError:
                    pass
            return f.status, body, dict(f.headers)
        except urllib.error.HTTPError as e:
            return e.code, e.read() if hasattr(e, "read") else b"", {}
        except urllib.error.URLError as e:
            raise Skip(f"cannot reach {self.base}: {e}")


def _af_token(html: bytes) -> str:
    m = re.search(rb'name="__RequestVerificationToken"[^>]*value="([^"]+)"', html)
    return m.group(1).decode() if m else ""


# ---------------------------------------------------------------- probes

def probe_repo_tree(r: Result, repo: str, N: needles_mod.Needles) -> None:
    """S1+S2: the class-visible monorepo HEAD tree carries no production table / stage geometry."""
    if not repo:
        raise Skip("no --repo")
    names = subprocess.run(["git", "-C", repo, "ls-tree", "-r", "--name-only", "HEAD"],
                           capture_output=True, text=True, check=True).stdout.splitlines()
    leaks: list[str] = []
    checked = 0
    for n in names:
        if n.lower().endswith(SKIP_EXT):
            continue
        data = subprocess.run(["git", "-C", repo, "show", f"HEAD:{n}"], capture_output=True).stdout
        if len(data) > 2_000_000:
            continue
        checked += 1
        for cat in N.hits(data.decode("utf-8", "replace")):
            leaks.append(f"{n} [{cat}]")
    r.line(not leaks, f"HEAD tree clean ({checked} files)", "; ".join(leaks[:5]))


def probe_git_history(r: Result, repo: str, N: needles_mod.Needles) -> None:
    """S1+S2: no blob anywhere in history (all branches, dangling objects) carries the secrets.

    Streams every object with one `git cat-file --batch-all-objects` process (fast, no per-object fork).
    """
    if not repo:
        raise Skip("no --repo")
    p = subprocess.Popen(
        ["git", "-C", repo, "cat-file", "--batch-all-objects", "--buffer", "--batch",
         "--unordered", "--no-mailmap"],
        stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
    assert p.stdout is not None
    leaks: list[str] = []
    blobs = 0
    stream = p.stdout
    try:
        while True:
            header = stream.readline()
            if not header:
                break
            parts = header.split()
            if len(parts) != 3:
                # "<oid> missing" etc.
                continue
            oid, otype, size = parts[0].decode(), parts[1].decode(), int(parts[2])
            payload = stream.read(size)
            stream.read(1)  # trailing newline
            if otype != "blob" or size > 2_000_000 or b"\x00" in payload[:512]:
                continue
            blobs += 1
            text = payload.decode("utf-8", "replace")
            for cat in N.hits(text):
                leaks.append(f"{oid[:10]} [{cat}]")
    finally:
        p.terminate()
        try:
            p.wait(timeout=5)
        except subprocess.TimeoutExpired:
            p.kill()
    r.line(not leaks, f"all {blobs} history blobs clean", "; ".join(leaks[:5]))


def probe_draft_not_production(r: Result, repo: str, N: needles_mod.Needles) -> None:
    """Confirm the RETIRED draft tables (StageGen public configs, any inline tables in the repo) are NOT equal to
    the current production values — proves the 'draft values retired' regeneration actually changed them."""
    if not repo:
        raise Skip("no --repo")
    if not N.cooldown:
        raise Skip("no cooldown needle")
    # every 10-int sequence that appears in the public StageGen configs / server CLI / docs
    sources = []
    for pat in ("tools/Tensei.StageGen/*.yaml", "server/Tensei.Server/Cli.cs",
                "docs/design/*.md", "tools/**/*.yaml"):
        sources += glob.glob(os.path.join(repo, pat), recursive=True)
    seqre = re.compile(r"(?<![0-9.])" + r"[^0-9]{1,8}".join([r"(\d{1,3})"] * len(N.cooldown)) + r"(?![0-9.])")
    equal = 0
    maxcoin = 0
    scanned = 0
    for f in sorted(set(sources)):
        try:
            text = needles_mod._read(f)
        except OSError:
            continue
        scanned += 1
        for m in seqre.finditer(text):
            vals = [int(x) for x in m.groups()]
            coin = sum(a == b for a, b in zip(vals, N.cooldown))
            maxcoin = max(maxcoin, coin)
            if vals == N.cooldown:
                equal += 1
    r.line(equal == 0,
           f"no public draft cooldown sequence equals production ({scanned} files, max {maxcoin}/{len(N.cooldown)} entries coincide)",
           f"{equal} exact matches")


def probe_forgejo_student(r: Result, forgejo: str, students_json: str, N: needles_mod.Needles) -> None:
    """S1+S2: a student Forgejo account sees only the class repos, and none of them contains private files."""
    if not forgejo or not students_json:
        raise Skip("no --forgejo / --forgejo-students")
    creds = json.load(open(os.path.expanduser(students_json)))
    sid = next(iter(creds))
    auth = "Basic " + base64.b64encode(f"{sid}:{creds[sid]}".encode()).decode()
    api = forgejo.rstrip("/") + "/api/v1"

    def get(path: str):
        rq = urllib.request.Request(api + path, headers={"Authorization": auth})
        try:
            with urllib.request.urlopen(rq, timeout=15) as f:
                return f.status, json.loads(f.read() or b"null")
        except urllib.error.HTTPError as e:
            return e.code, None
        except urllib.error.URLError as e:
            raise Skip(f"cannot reach {forgejo}: {e}")

    st, data = get("/repos/search?limit=50")
    repos = {x["full_name"] for x in (data or {}).get("data", [])}
    r.line(all(x == "class/tensei" or x.startswith("class/tensei-") for x in repos), "student sees only class repos (class/tensei + sandbox class/tensei-*)", str(sorted(repos)))
    # direct private-ish paths must not resolve
    for path in ("/repos/teacher/private", "/repos/class/private", "/repos/class/tensei-private"):
        st, _ = get(path)
        r.line(st in (403, 404), f"student cannot open {path}", f"HTTP {st}")
    # every visible repo tree must carry no cooldown/price/stages path and no secret content on main
    for repo in sorted(repos):
        st, _ = get(f"/repos/{repo}/branches/main")
        if st != 200:
            continue
        st, tree = get(f"/repos/{repo}/git/trees/main?recursive=true&per_page=10000")
        paths = [e["path"] for e in (tree or {}).get("tree", [])]
        bad = [p for p in paths if "cooldown_seconds" in p or "price_gold" in p
               or re.match(r"(^|/)stages/[^/]+/[0-9]-[0-9]\.ya?ml$", p) or p.startswith("private/")]
        r.line(not bad, f"{repo} tree has no private paths", str(bad[:4]))


def _code_rows(codes: str) -> list[list[str]]:
    return [l.rstrip("\n").split("\t") for l in open(os.path.expanduser(codes)) if l.strip() and not l.startswith("#")]


def _student_login(http: Http, codes: str, index: int = 0):
    rows = _code_rows(codes)
    if not rows:
        raise Skip("no student codes")
    sid, _nick, code = rows[index][0], rows[index][1], rows[index][2]
    _s, html, _ = http.req("/login")
    tok = _af_token(html)
    body = urllib.parse.urlencode({"code": code, "__RequestVerificationToken": tok}).encode()
    http.req("/login", body, {"Content-Type": "application/x-www-form-urlencoded"})
    st, home, _ = http.req("/")
    if b"/logout" not in home:
        raise RuntimeError(f"student login failed for {sid} (a broken login must not hide the probes)")
    return sid, home


def probe_student_pages(r: Result, server: str, codes: str, N: needles_mod.Needles) -> None:
    """S1+S2: crawl every student page and JSON endpoint; no response contains a secret needle."""
    if not server or not codes:
        raise Skip("no --server / --codes")
    http = Http(server)
    sid, home = _student_login(http, codes)
    af = _af_token(home)
    pages = ["/", "/unit", "/records", "/logs", "/waves", "/shop", "/equip", "/preview", "/vote", "/test",
             "/api/vote/state", "/waves/1", "/waves/2", "/items/" + sid]
    leaks = []
    scanned = 0
    for p in pages:
        try:
            st, body, _ = http.req(p)
        except Skip:
            continue
        scanned += 1
        for cat in N.hits(body.decode("utf-8", "replace")):
            leaks.append(f"{p} [{cat}]")
    # test-run result + frames (student's own)
    for wid in (1, 2):
        for suf in ("", "/frames"):
            st, body, _ = http.req(f"/api/test/runs/{wid}{suf}")
            if st == 200:
                scanned += 1
                for cat in N.hits(body.decode("utf-8", "replace")):
                    leaks.append(f"/api/test/runs/{wid}{suf} [{cat}]")
    r.line(not leaks, f"{scanned} student responses clean", "; ".join(leaks[:5]))


def probe_test_runner_sealed(r: Result, server: str, codes: str) -> None:
    """S1+S2: the test environment refuses production stage/wave ids (they must stay un-runnable)."""
    if not server or not codes:
        raise Skip("no --server / --codes")
    http = Http(server)
    _sid, home = _student_login(http, codes)
    af = _af_token(home)
    hdr = {"Content-Type": "application/json", "RequestVerificationToken": af}
    attempts = [
        ("production map id 1-3 as map", {"source": "main", "map": "1-3", "wave": "",
                                          "me": {"x": 5, "y": 5, "facing": 0}}),
        ("production wave id 1-3 as wave", {"source": "main", "map": "test_corner", "wave": "1-3",
                                            "me": {"x": 5, "y": 5, "facing": 0}}),
        ("private-path traversal in map", {"source": "main", "map": "../../private", "wave": "",
                                           "me": {"x": 5, "y": 5, "facing": 0}}),
        ("branch ref traversal", {"source": "branch", "ref": "../../private", "map": "test_open", "wave": "",
                                  "me": {"x": 5, "y": 5, "facing": 0}}),
    ]
    for label, body in attempts:
        st, resp, _ = http.req("/api/test/runs", json.dumps(body).encode(), hdr)
        # 400/409 = rejected at validation. A traversal that enqueues (200) must still never produce a result that
        # loads a production stage; we only assert the id-based ones are rejected outright.
        if "traversal" in label and "ref" in label:
            # may enqueue but must fail to resolve the private source -> poll the run for an error, not a result
            ok = st in (400, 409)
            if st == 200:
                rid = json.loads(resp).get("id")
                ok = _run_errors(http, rid)
            r.line(ok, label, f"HTTP {st}")
        elif "map" in label and "traversal" in label:
            r.line(st in (400, 409), label, f"HTTP {st}")
        else:
            r.line(st == 409 or st == 400, label, f"HTTP {st}")


def _run_errors(http: Http, rid, tries: int = 20) -> bool:
    for _ in range(tries):
        st, body, _ = http.req(f"/api/test/runs/{rid}")
        if st != 200:
            return True
        obj = json.loads(body)
        if obj.get("status") == "error":
            return True
        if obj.get("status") == "done":
            return False  # a traversal that produced a real run result would be a leak
        time.sleep(0.5)
    return True  # never completed -> no result exposed


def probe_cabinet_needs_token(r: Result, server: str) -> None:
    """Protocol: /api/cabinet/* and /ws/cabinet are unreachable without the cabinet bearer token."""
    if not server:
        raise Skip("no --server")
    http = Http(server)
    for p in ["/api/cabinet/roster", "/api/cabinet/waves/1/bundle", "/api/cabinet/waves/1/frames",
              "/api/cabinet/waves/1/checkpoints", "/api/cabinet/ending"]:
        st, _b, _ = http.req(p)
        r.line(st == 401, f"{p} requires token", f"HTTP {st}")
    # a wrong bearer token is still rejected
    st, _b, _ = http.req("/api/cabinet/roster", headers={"Authorization": "Bearer not-the-token"})
    r.line(st == 401, "wrong bearer rejected", f"HTTP {st}")


def probe_devmode_no_admin(r: Result, server: str) -> None:
    """DevMode must not expose admin/sim surfaces without the teacher cookie or sim token."""
    if not server:
        raise Skip("no --server")
    http = Http(server)
    for p in ["/api/admin/state", "/api/admin/ingest"]:
        st, _b, _ = http.req(p)
        r.line(st in (401, 403, 405), f"{p} not open", f"HTTP {st}")
    # clock mutation (dev-only) still needs teacher/sim auth
    st, _b, _ = http.req("/api/admin/clock", b"{}", {"Content-Type": "application/json"})
    r.line(st in (401, 403), "/api/admin/clock needs auth", f"HTTP {st}")


def probe_build_no_secrets(r: Result, builds: str, private: str, secrets: str, N: needles_mod.Needles) -> None:
    """The distributed player build embeds no cabinet/sim token and no production content."""
    if not builds:
        raise Skip("no --builds")
    files = [f for f in glob.glob(os.path.join(os.path.expanduser(builds), "**", "*"), recursive=True)
             if os.path.isfile(f)]
    if not files:
        raise Skip(f"no files under {builds}")
    tokens: dict[str, bytes] = {}
    if secrets:
        for nm in ("cabinet_token", "sim_token"):
            p = os.path.join(os.path.expanduser(secrets), nm)
            if os.path.exists(p):
                tokens[nm] = open(p, "rb").read().strip()
    cd_bytes = (r"[^0-9]{1,12}".join(str(v) for v in N.cooldown)).encode() if N.cooldown else None
    cd_re = re.compile(cd_bytes) if cd_bytes else None
    stage_bytes = [s.encode() for s in N.stage_names if len(s) >= 3]
    leaks = []
    for f in files:
        try:
            data = open(f, "rb").read()
        except OSError:
            continue
        rel = os.path.relpath(f, os.path.expanduser(builds))
        for nm, tok in tokens.items():
            if tok and tok in data:
                leaks.append(f"{rel} [{nm}]")
        if cd_re and cd_re.search(data):
            leaks.append(f"{rel} [cooldown-table]")
        for sb in stage_bytes:
            if sb in data:
                leaks.append(f"{rel} [stage-name]")
                break
    r.line(not leaks, f"{len(files)} build files clean", "; ".join(leaks[:5]))


def probe_dashboard(r: Result, dashboard: str, N: needles_mod.Needles) -> None:
    """The public progress dashboard's data/artifacts carry no production table or stage geometry."""
    if not dashboard:
        raise Skip("no --dashboard")
    root = os.path.expanduser(dashboard)
    files = [f for f in glob.glob(root + "/**/*", recursive=True) if os.path.isfile(f)]
    if not files:
        raise Skip(f"no files under {dashboard}")
    leaks = []
    scanned = 0
    for f in files:
        if f.lower().endswith(SKIP_EXT):
            continue
        try:
            data = open(f, encoding="utf-8", errors="replace").read()
        except OSError:
            continue
        if len(data) > 5_000_000:
            continue
        scanned += 1
        for cat in N.hits(data):
            leaks.append(f"{os.path.relpath(f, root)} [{cat}]")
    r.line(not leaks, f"{scanned} dashboard files clean", "; ".join(leaks[:5]))


def probe_log_timing_channel(r: Result, server: str, codes: str) -> None:
    """The personal wave-log page must not reveal per-cast tick timing of a PRODUCTION wave: consecutive skill
    casts one cooldown apart let a student compute the hidden seconds for their level (an automated, precise
    version of the accepted noon-wave stopwatch). Passes if no production wave log exposes cast timestamps;
    skips if the instance has no published production wave log to inspect."""
    if not server or not codes:
        raise Skip("no --server / --codes")
    # Skill-cast lines (ログ = me:log, 注意 = lua_warn) must carry no wave time: two stamps on cast lines of one wave reveal
    # the cadence = the hidden seconds of one's level. ダウン/復活 lines may keep their time (revive delay is a public rule).
    # Every student's personal log is inspected (REQ-0021: whether one given student's unit casts in the fixture wave
    # depends on the season's stage 1-1, so a single student is not a reliable sample).
    cast_line = re.compile(r'<span class="pill [^"]*">(ログ|注意)</span>\s*(<small class="muted">(\d+:\d\d)</small>)?')
    stamped_cards = cast_lines = pages = 0
    for i in range(len(_code_rows(codes))):
        http = Http(server)
        _student_login(http, codes, i)
        st, html, _ = http.req("/logs")
        if st != 200:
            continue
        pages += 1
        for c in re.split(r'<section class="card">', html.decode("utf-8", "replace")):
            found = cast_line.findall(c)
            cast_lines += len(found)
            if len({m[2] for m in found if m[2]}) >= 2:
                stamped_cards += 1
    if pages == 0:
        raise Skip("no /logs page")
    if cast_lines == 0:
        raise Skip("no published production wave log with skill-cast lines on this instance")
    r.line(stamped_cards == 0, "skill-cast log lines carry no wave time (cadence not computable)",
           f"{cast_lines} cast lines on {pages} students' log pages, {stamped_cards} wave card(s) with timed cast lines")


def probe_private_avatar_artifacts(r: Result, repo: str, dashboard: str, export: str, stores: list[str]) -> None:
    """REQ-0019: no file derived from a private VRM (provenance tag, identical hash, or a VRM binary that is not a
    declared public vrm_file) in the class repo HEAD (= what Forgejo gets), the dashboard data, or the export kit."""
    if not repo and not dashboard:
        raise Skip("no --repo / --dashboard")
    hashes = avatar_leaks.store_hashes([Path(os.path.expanduser(x)) for x in stores], memo=None)
    r.line(True, f"{len(hashes)} private avatar file hash(es) from {len(stores)} store(s)")
    if repo:
        hits = avatar_leaks.scan_git(os.path.expanduser(repo), "HEAD", hashes)
        r.line(not hits, "class repo HEAD tree", "; ".join(f"{n} [{w}]" for n, w in hits[:5]))
    if dashboard:
        hits = avatar_leaks.scan_dir(Path(os.path.expanduser(dashboard)), hashes)
        r.line(not hits, "dashboard data and artifacts", "; ".join(f"{n} [{w}]" for n, w in hits[:5]))
    if export:
        hits = avatar_leaks.scan_dir(Path(os.path.expanduser(export)), hashes)
        r.line(not hits, "open-source export kit", "; ".join(f"{n} [{w}]" for n, w in hits[:5]))


def probe_private_avatar_routes(r: Result, server: str, codes: str, unit: str, job: str, teacher_pw: str) -> None:
    """REQ-0019: thumbnails, PDFs and job data derived from a private VRM need the teacher login (anonymous and
    student requests refused) and are never cacheable by a shared cache (Cloudflare edge)."""
    if not server or not unit or not job:
        raise Skip("no --server / --prism-unit / --prism-job")
    urls = [f"/admin/prism/face/{unit}.png", f"/admin/prism/jobs/{job}/pdf", f"/admin/prism/jobs/{job}/pdf?download=1",
            f"/admin/prism/jobs/{job}/status", "/admin/prism/plan?ids=all"]
    anon = Http(server)
    for u in urls:
        st, _b, _ = anon.req(u)
        r.line(st == 401, f"anonymous {u}", f"HTTP {st}")
    for u in ("/admin/prism", f"/admin/prism/jobs/{job}"):
        st, body, _ = anon.req(u)   # redirected to the teacher login: no unit data on the page
        r.line(b'name="password"' in body and unit.encode() not in body, f"anonymous {u} -> login", f"HTTP {st}")
    if codes:
        stud = Http(server)
        _student_login(stud, codes)
        for u in urls[:2]:
            st, _b, _ = stud.req(u)
            r.line(st in (401, 403), f"student {u}", f"HTTP {st}")
    if teacher_pw:
        t = Http(server)
        _s, html, _ = t.req("/admin/login")
        body = urllib.parse.urlencode({"password": open(os.path.expanduser(teacher_pw)).read().strip(),
                                       "__RequestVerificationToken": _af_token(html)}).encode()
        t.req("/admin/login", body, {"Content-Type": "application/x-www-form-urlencoded"})
        for u in urls[:2]:
            st, _b, h = t.req(u)
            cc = {k.lower(): v for k, v in h.items()}.get("cache-control", "")
            r.line(st == 200 and "private" in cc and "no-store" in cc, f"teacher {u}: 200, private no-store", f"HTTP {st}, {cc!r}")


# ---------------------------------------------------------------- JUnit

def write_junit(path: str, results: list[Result]) -> None:
    fails = sum(1 for r in results if r.status == "fail")
    skips = sum(1 for r in results if r.status == "skip")
    total_t = sum(r.duration for r in results)
    out = [f'<?xml version="1.0" encoding="UTF-8"?>']
    out.append(f'<testsuite name="class_tensei.secrecy" tests="{len(results)}" failures="{fails}" '
               f'skipped="{skips}" time="{total_t:.3f}">')
    for r in results:
        out.append(f'  <testcase classname="secrecy" name="{sx.quoteattr(r.name)[1:-1]}" time="{r.duration:.3f}">')
        if r.status == "fail":
            msg = "; ".join(f"{lbl}: {note}" for lbl, ok, note in r.sub if not ok) or r.detail or "leak found"
            out.append(f'    <failure message={sx.quoteattr(msg)}>{sx.escape(msg)}</failure>')
        elif r.status == "skip":
            out.append(f'    <skipped message={sx.quoteattr(r.detail or "skipped")}/>')
        checks = "\n".join(f"{'ok  ' if ok else 'LEAK'} {lbl}" + (f" — {note}" if note else "")
                           for lbl, ok, note in r.sub)
        if checks:
            out.append(f'    <system-out>{sx.escape(checks)}</system-out>')
        out.append('  </testcase>')
    out.append('</testsuite>')
    with open(os.path.expanduser(path), "w", encoding="utf-8") as fh:
        fh.write("\n".join(out) + "\n")


# ---------------------------------------------------------------- main

def main() -> int:
    ap = argparse.ArgumentParser(description="class_tensei secrecy red-team probes")
    ap.add_argument("--server", default="", help="student game server base URL (dev: http://127.0.0.1:8920)")
    ap.add_argument("--codes", default="", help="dev_student_codes.tsv")
    ap.add_argument("--private", default="", help="private repo dir (needles source; never printed)")
    ap.add_argument("--repo", default="", help="class monorepo working copy")
    ap.add_argument("--forgejo", default="", help="Forgejo base URL")
    ap.add_argument("--forgejo-students", default="", help="forgejo_students.json")
    ap.add_argument("--builds", default="", help="player builds dir (e.g. ~/class_tensei_state/builds/unity-latest)")
    ap.add_argument("--secrets", default="", help="secrets dir (for build token scan)")
    ap.add_argument("--dashboard", default="", help="dashboard data+site dir")
    ap.add_argument("--junit", default="", help="write JUnit XML here")
    ap.add_argument("--export", default="", help="open-source export kit dir (REQ-0019 avatar scan)")
    ap.add_argument("--avatar-stores", nargs="*", default=[str(p) for p in avatar_leaks.DEFAULT_STORES],
                    help="private avatar stores whose files must not appear anywhere public")
    ap.add_argument("--prism-unit", default="", help="a unit with a private VRM on --server (REQ-0019 route probe)")
    ap.add_argument("--prism-job", default="", help="a finished print job with that unit")
    ap.add_argument("--teacher-password-file", default="", help="checks the teacher's cache headers too")
    a = ap.parse_args()

    if not a.private:
        print("ERROR: --private is required (it builds the search patterns; its values are never printed)", file=sys.stderr)
        return 2
    N = needles_mod.load(os.path.expanduser(a.private))
    if not N.ok():
        print("ERROR: could not derive needles from --private (cooldown table / stage files not found)", file=sys.stderr)
        return 2
    print(f"needles: cooldown[{len(N.cooldown)}] price[{len(N.price)}] "
          f"row-blocks[{len(N._row_blocks)}] lane-windows[{len(N._lane_res)}] "
          f"group-seqs[{len(N._group_res)}] (stage-names collected[{len(N.stage_names)}], not used as a needle)\n")

    s = Suite()
    s.run("repo_head_tree", lambda r: probe_repo_tree(r, os.path.expanduser(a.repo) if a.repo else "", N))
    s.run("git_full_history", lambda r: probe_git_history(r, os.path.expanduser(a.repo) if a.repo else "", N))
    s.run("retired_drafts_not_production", lambda r: probe_draft_not_production(r, os.path.expanduser(a.repo) if a.repo else "", N))
    s.run("forgejo_student_view", lambda r: probe_forgejo_student(r, a.forgejo, a.forgejo_students, N))
    s.run("student_web_crawl", lambda r: probe_student_pages(r, a.server, a.codes, N))
    s.run("test_runner_sealed", lambda r: probe_test_runner_sealed(r, a.server, a.codes))
    s.run("cabinet_requires_token", lambda r: probe_cabinet_needs_token(r, a.server))
    s.run("devmode_no_unauth_admin", lambda r: probe_devmode_no_admin(r, a.server))
    s.run("player_build_no_secrets", lambda r: probe_build_no_secrets(r, a.builds, a.private, a.secrets, N))
    s.run("dashboard_public_data", lambda r: probe_dashboard(r, a.dashboard, N))
    s.run("personal_log_timing_channel", lambda r: probe_log_timing_channel(r, a.server, a.codes))
    s.run("private_avatar_artifacts", lambda r: probe_private_avatar_artifacts(r, a.repo, a.dashboard, a.export, a.avatar_stores))
    s.run("private_avatar_routes", lambda r: probe_private_avatar_routes(r, a.server, a.codes, a.prism_unit, a.prism_job,
                                                                        a.teacher_password_file))

    fails = [r for r in s.results if r.status == "fail"]
    skips = [r for r in s.results if r.status == "skip"]
    print(f"\nsummary: {len(s.results) - len(fails) - len(skips)} pass, {len(fails)} fail, {len(skips)} skip")
    if a.junit:
        write_junit(a.junit, s.results)
        print(f"junit: {os.path.expanduser(a.junit)}")
    return len(fails)


if __name__ == "__main__":
    sys.exit(main())
