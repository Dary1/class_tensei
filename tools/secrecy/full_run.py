#!/usr/bin/env python3
"""Secrecy red-team against EVERY surface, with a throwaway simulation instance (REQ-0017, audit finding 4).

`tools/test_all.sh` used to hand `redteam.py` only the repo, so 8 of 11 probes were skipped while the step said PASS.
This wrapper brings up a private, throwaway instance that has PRODUCTION-style waves, runs all 11 probes against it
and tears everything down again (also on Ctrl-C / SIGTERM / its own crash):

  * game server published from THIS checkout (own port, own state dir, dev mode, production season 2027a from the
    private repo) — content ingested from a throwaway bare repo whose `main` is this checkout's HEAD;
  * fake vision (auto-placing every expected piece) and fake cabinet (finishes each wave at once);
  * the 25-student fixture: students and login codes created through the teacher pages, a presentation session voted
    by the whole fictional class (provisional levels), game started, ONE production wave run and published;
  * the real Forgejo student view, the player build `unity-latest`, the secrets dir and the dashboard data on this host.

  full_run.py --out DIR [--junit FILE] [--keep]   (exit code = redteam's: failed probes; 90+ = fixture failure)

Skipped probes stay visible: the summary line and the JUnit `skipped` count are printed and `--max-skips 0` (default)
turns any skip into a failure of this step, so a skip can never be reported as a pass.
"""
from __future__ import annotations

import argparse
import datetime as dt
import json
import os
import shutil
import signal
import socket
import sqlite3
import subprocess
import sys
import time
import xml.etree.ElementTree as ET
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parent.parent
sys.path.insert(0, str(REPO / "tools" / "semester"))
sys.path.insert(0, str(REPO / "tools" / "proc"))
import supervise  # noqa: E402

STATE = Path(os.environ.get("CLASS_TENSEI_STATE", str(Path.home() / "class_tensei_state")))
SECRETS = Path.home() / "secrets" / "class_tensei"
DOTNET = str(STATE / "toolchains" / "dotnet" / "dotnet")
SEASON = os.environ.get("REDTEAM_SEASON", "2027a")
WAVE_DAY = "2027-04-12"           # a Monday of the fictional semester (fake clock)
PROCS: list[subprocess.Popen] = []


def log(msg: str) -> None:
    print(f"[redteam-instance {time.strftime('%H:%M:%S')}] {msg}", flush=True)


def free_port() -> int:
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def wait_http(url: str, timeout: float, proc: subprocess.Popen) -> None:
    import urllib.request
    t0 = time.time()
    while time.time() - t0 < timeout:
        if proc.poll() is not None:
            raise RuntimeError(f"process for {url} exited with {proc.returncode}")
        try:
            with urllib.request.urlopen(url, timeout=2):
                return
        except Exception:
            time.sleep(0.5)
    raise RuntimeError(f"{url} did not come up in {timeout:.0f} s")


def spawn(cmd: list[str], logf: Path, env: dict | None = None, cwd: str | None = None) -> subprocess.Popen:
    fh = open(logf, "ab")
    p = subprocess.Popen(cmd, stdout=fh, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL, cwd=cwd,
                         env={**os.environ, **(env or {})}, start_new_session=True)
    PROCS.append(p)
    return p


def teardown() -> None:
    for p in reversed(PROCS):
        if p.poll() is None:
            try:
                os.killpg(p.pid, signal.SIGTERM)
            except ProcessLookupError:
                pass
    t0 = time.time()
    for p in PROCS:
        try:
            p.wait(timeout=max(0.1, 10 - (time.time() - t0)))
        except subprocess.TimeoutExpired:
            try:
                os.killpg(p.pid, signal.SIGKILL)
            except ProcessLookupError:
                pass
    PROCS.clear()


def run(cmd: list[str], logf: Path, cwd: str | None = None, env: dict | None = None, stdin: bytes | None = None) -> None:
    with open(logf, "ab") as fh:
        r = subprocess.run(cmd, stdout=fh, stderr=subprocess.STDOUT, cwd=cwd, env={**os.environ, **(env or {})},
                           input=stdin, stdin=None if stdin is not None else subprocess.DEVNULL)
    if r.returncode != 0:
        raise RuntimeError(f"{' '.join(cmd[:3])} … failed ({r.returncode}); see {logf}")


def token() -> str:
    return os.urandom(30).hex()


def bring_up(out: Path) -> dict:
    logs = out / "logs"; logs.mkdir(parents=True, exist_ok=True)
    sec = out / "secrets"; sec.mkdir(mode=0o700, exist_ok=True)
    for f in ("cabinet_token", "sim_token", "teacher_password"):
        p = sec / f
        fd = os.open(p, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
        os.write(fd, token().encode()); os.close(fd)
    # 1. binaries from this checkout
    log("publishing server, fake vision, fake cabinet from this checkout")
    for proj, dst in (("server/Tensei.Server/Tensei.Server.csproj", "app"),
                      ("tools/Tensei.FakeVision/Tensei.FakeVision.csproj", "fakevision"),
                      ("tools/Tensei.FakeCabinet/Tensei.FakeCabinet.csproj", "fakecabinet")):
        run([DOTNET, "publish", str(REPO / proj), "-c", "Release", "-o", str(out / dst), "-v", "q", "--nologo"], logs / "publish.log")
    # 2. content: a throwaway bare repo whose main = this checkout's HEAD (what the class repo would hold)
    content = out / "content.git"
    run(["git", "init", "-q", "--bare", str(content)], logs / "setup.log")
    run(["git", "-C", str(REPO), "push", "-q", str(content), "HEAD:refs/heads/main"], logs / "setup.log")
    sport, vport = free_port(), free_port()
    base = f"http://127.0.0.1:{sport}"
    env = {
        "Tensei__StateDir": str(out / "state"), "Tensei__PrivateRepoPath": str(STATE / "private"), "Tensei__Season": SEASON,
        "Tensei__DevMode": "true", "Tensei__DevWaveSpeed": "8", "Tensei__ContentRepoUrl": str(content),
        "Tensei__VisionUrl": f"http://127.0.0.1:{vport}", "Tensei__PublicBaseUrl": base,
        "Tensei__CabinetTokenFile": str(sec / "cabinet_token"), "Tensei__SimTokenFile": str(sec / "sim_token"),
        "Tensei__Engine": "core", "ASPNETCORE_ENVIRONMENT": "Production", "DOTNET_gcServer": "0",
        "Tensei__LoginPerIpPerMinute": "500", "Tensei__LoginGlobalPerMinute": "1000",
        "Kestrel__Endpoints__Http__Url": base,
        # REQ-0019: print jobs with the placeholder renderer (no GPU) and this checkout's CLI
        "Tensei__PrismTool": str(REPO / "tools" / "prism" / "prism.sh"), "Tensei__PrismRenderer": "placeholder",
        "Tensei__PrismUseSystemdScope": "false", "Tensei__PrismCacheDir": str(out / "prismcache"),
    }
    (out / "state").mkdir(exist_ok=True)
    run([DOTNET, "Tensei.Server.dll", "migrate"], logs / "setup.log", cwd=str(out / "app"), env=env)
    run([DOTNET, "Tensei.Server.dll", "admin", "set-password"], logs / "setup.log", cwd=str(out / "app"), env=env,
        stdin=(sec / "teacher_password").read_bytes())
    # 3. services
    log(f"starting fake vision :{vport} and server :{sport}")
    v = spawn([DOTNET, "Tensei.FakeVision.dll", "--urls", f"http://127.0.0.1:{vport}"], logs / "fakevision.log", cwd=str(out / "fakevision"))
    wait_http(f"http://127.0.0.1:{vport}/health", 60, v)
    s = spawn([DOTNET, "Tensei.Server.dll"], logs / "server.log", env=env, cwd=str(out / "app"))
    wait_http(base + "/healthz", 90, s)
    spawn([DOTNET, "Tensei.FakeCabinet.dll", "--server", base, "--token-file", str(sec / "cabinet_token")],
          logs / "fakecabinet.log", cwd=str(out / "fakecabinet"))
    return {"base": base, "env": env}


def seed_and_wave(out: Path, base: str) -> Path:
    import yaml
    from client import Student, Teacher
    sec = out / "secrets"
    roster = yaml.safe_load((REPO / "tests/fixtures/class25/roster.yaml").read_text(encoding="utf-8"))["students"]
    t = Teacher(base, (sec / "teacher_password").read_text().strip(), (sec / "sim_token").read_text().strip())
    t.login()
    t.clock(set=f"{WAVE_DAY}T09:00:00+09:00")
    log("creating the 25 fixture students and their login codes (teacher pages)")
    for i, s in enumerate(roster):
        t.save_student(s, (f"{'ABCDE'[i // 5]}-{i % 5 + 1}", 1.0 + (i % 5) * 1.2, 1.0 + (i // 5) * 1.0))
    codes = t.regen_all_codes()
    if len(codes) != 25:
        raise RuntimeError(f"expected 25 login codes, got {len(codes)}")
    cf = sec / "student_codes.tsv"
    fd = os.open(cf, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, "w", encoding="utf-8") as fh:
        fh.write("# throwaway red-team instance: id<TAB>nickname<TAB>login code\n")
        for s in roster:
            fh.write(f"{s['id']}\t{s['nickname']}\t{codes[s['id']]}\n")
    ing = t.ingest()
    log(f"ingest: added {ing.get('Added') or ing.get('added')}, invalid {ing.get('Invalid') or ing.get('invalid')}")
    log("presentation session voted by the fictional class (provisional levels)")
    sess = t.call("POST", "/api/admin/sessions", {"kind": "presentation"})["id"]
    items = [x["item"] for x in t.call("GET", f"/api/admin/sessions/{sess}")["items"]]
    st = {s["id"]: Student(base, s["id"], codes[s["id"]]) for s in roster}
    for s in st.values():
        s.login()
    cal_done = False
    for it in items:
        t.call("POST", f"/api/admin/sessions/{sess}/items/{it['id']}/open")
        if not cal_done:
            state = next(iter(st.values())).vote_state()
            for cal in state.get("calibration") or []:
                for s in st.values():
                    for a, lv in zip(("low", "mid", "high"), (2, 5, 8)):
                        s.calibrate(state["session"]["id"], cal["measure"], a, lv)
            cal_done = True
        subj = it.get("subjectId") or it.get("subject_id")
        for sid, s in st.items():
            if sid != subj:
                s.vote(it["id"], 4 + (sum(map(ord, sid + str(subj))) % 3), True)
        t.call("POST", f"/api/admin/sessions/{sess}/items/{it['id']}/close")
    t.call("POST", f"/api/admin/sessions/{sess}/apply")
    log("game start: " + t.game("start"))
    t.clock(set=f"{WAVE_DAY}T10:40:00+09:00")
    log("teacher: run the wave now: " + t.game("wave"))
    db = out / "state" / "tensei.db"
    t0, last = time.time(), None
    while time.time() - t0 < 600:
        c = sqlite3.connect(f"file:{db}?mode=ro", uri=True, timeout=10)
        row = c.execute("SELECT status, error_code FROM days WHERE date=?", (WAVE_DAY,)).fetchone()
        c.close()
        status = row[0] if row else None
        if status != last:
            log(f"day {WAVE_DAY}: {status}" + (f" ({row[1]})" if row and row[1] else ""))
            last = status
        if status == "published":
            break
        if status in ("needs_teacher", "skipped"):
            raise RuntimeError(f"production wave did not run: {status} {row[1] if row else ''}")
        t.clock(advance_s=5 if status == "playing" else 1)
        time.sleep(0.3)
    else:
        raise RuntimeError("production wave not published within 600 s")
    c = sqlite3.connect(f"file:{db}?mode=ro", uri=True, timeout=10)
    n = c.execute("SELECT COUNT(*) FROM waves WHERE published_at IS NOT NULL").fetchone()[0]
    c.close()
    log(f"{n} published production wave(s) (season {SEASON})")
    return cf


SAMPLE_VRM = STATE / "avatars-samples" / "Seed-san.vrm"   # VRM Consortium sample — stands in for a private VRM


def private_piece(out: Path, base: str, env: dict) -> tuple[str, str]:
    """REQ-0019: an extra piece with a (sample) VRM in the instance's private store and one finished print job with
    it — the targets of the private_avatar_routes probe. Returns (unit id, job id)."""
    from client import Teacher
    sec = out / "secrets"
    if not SAMPLE_VRM.is_file():
        raise RuntimeError(f"sample VRM missing: {SAMPLE_VRM}")
    run([DOTNET, "Tensei.Server.dll", "prism-unit", "add", "rt_private", "45", "非公開テスト", str(SAMPLE_VRM)],
        out / "logs" / "setup.log", cwd=str(out / "app"), env=env)
    t = Teacher(base, (sec / "teacher_password").read_text().strip(), (sec / "sim_token").read_text().strip())
    t.login()
    st, _body, hdr = t.post_form("/admin/prism?handler=Start", {"ids": "45,0", "margin": "5", "gap": "3", "paper": "auto",
                                                                 "guide": "on", "share": "on"}, page="/admin/prism")
    loc = {k.lower(): v for k, v in hdr.items()}.get("location", "")
    if st != 302 or "/admin/prism/jobs/" not in loc:
        raise RuntimeError(f"print job not started (HTTP {st})")
    job = loc.rsplit("/", 1)[-1]
    t0 = time.time()
    while time.time() - t0 < 300:
        s = t.get_json(f"/admin/prism/jobs/{job}/status")
        if s.get("status") == "done":
            log(f"private piece rt_private printed in job {job}")
            return "rt_private", job
        if s.get("status") == "failed":
            raise RuntimeError(f"print job failed: {s.get('errors')}")
        time.sleep(1)
    raise RuntimeError("print job did not finish")


def verdict(rc: int, tests: int, fails: int, skips: int, max_skips: int, expected: int = 13) -> tuple[int, str]:
    """Exit code of this step: a skipped or missing probe is never a pass."""
    if fails or rc:
        return max(rc, fails, 1), f"{fails} probe(s) found a leak or crashed"
    if skips > max_skips:
        return 1, f"{skips} probe(s) skipped (> --max-skips {max_skips}); a skipped probe is not a pass"
    if tests < expected:
        return 1, f"only {tests} of {expected} probes ran"
    return 0, ""


def junit_counts(path: Path) -> tuple[int, int, int]:
    r = ET.parse(path).getroot()
    return int(r.get("tests", 0)), int(r.get("failures", 0)), int(r.get("skipped", 0))


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", required=True)
    ap.add_argument("--junit", default="")
    ap.add_argument("--max-skips", type=int, default=0)
    ap.add_argument("--keep", action="store_true", help="leave the instance dir (state, logs) after teardown")
    a = ap.parse_args()
    # REQ-0025: the throwaway instance dies with this run even when it is killed with SIGKILL (teardown() covers the rest)
    supervise.ensure_supervised("redteam-" + Path(a.out).name)
    out = Path(a.out).resolve()
    if out.exists():
        shutil.rmtree(out)
    out.mkdir(parents=True, mode=0o700)

    def on_signal(signum, _frame):
        raise KeyboardInterrupt(f"signal {signum}")
    signal.signal(signal.SIGTERM, on_signal)
    signal.signal(signal.SIGHUP, on_signal)
    t0 = time.time()
    try:
        try:
            info = bring_up(out)
            codes = seed_and_wave(out, info["base"])
            unit, job = private_piece(out, info["base"], info["env"])
        except Exception as e:  # noqa: BLE001
            log(f"FIXTURE FAILED: {type(e).__name__}: {e}")
            return 90
        junit = Path(a.junit) if a.junit else out / "secrecy.xml"
        builds = STATE / "builds" / "unity-latest"
        cmd = [sys.executable, "-I", str(HERE / "redteam.py"), "--server", info["base"], "--codes", str(codes),
               "--private", str(STATE / "private"), "--repo", str(REPO),
               "--forgejo", "http://127.0.0.1:8940", "--forgejo-students", str(SECRETS / "forgejo_students.json"),
               "--builds", str(builds), "--secrets", str(SECRETS), "--dashboard", str(STATE / "dashboard"),
               "--junit", str(junit), "--prism-unit", unit, "--prism-job", job,
               "--teacher-password-file", str(out / "secrets" / "teacher_password"),
               "--avatar-stores", *[str(x) for x in (out / "state" / "avatars", out / "state" / "prism", out / "prismcache")],
               *[str(x) for x in (STATE / "server" / "avatars", STATE / "avatars-private", STATE / "cache" / "prism",
                                  STATE / "server" / "prism", STATE / "printables" / "prism")]]
        log("running all red-team probes against the instance")
        rc = subprocess.run(cmd, stdin=subprocess.DEVNULL).returncode
        tests, fails, skips = junit_counts(junit)
        log(f"red-team: {tests} probes, {fails} failed, {skips} skipped ({time.time() - t0:.0f} s incl. fixture)")
        code, why = verdict(rc, tests, fails, skips, a.max_skips)
        if why:
            log("FAIL: " + why)
        return code
    except KeyboardInterrupt as e:
        log(f"interrupted ({e})")
        return 130
    finally:
        teardown()
        if not a.keep:
            shutil.rmtree(out, ignore_errors=True)
        log("instance torn down")


if __name__ == "__main__":
    sys.exit(main())
