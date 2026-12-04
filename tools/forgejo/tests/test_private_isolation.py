#!/usr/bin/env python3
"""Proves that the private repo (~/class_tensei_state/private: production stages, hidden cooldown seconds, prices —
D8, 30-content-format §5) is unreachable for student accounts and for everything students can make run (REQ-0009 DG-7).

A random canary file is placed in the private repo for the duration of the test, then searched for from every
student-reachable surface:
  1. Forgejo API as a student: repo search / direct paths / code search
  2. the Forgejo container's filesystem (mounts) and the reviewer container
  3. a CI job container configured exactly like a real job (tools/forgejo/runner.sh probe)
  4. the host relay (only POST /api/hooks/forgejo exists)
  5. tooling: sync.sh refuses the private path; the private repo has no remote
Exit 0 = isolated. Run: python3 tools/forgejo/tests/test_private_isolation.py
"""
from __future__ import annotations

import getpass
import json
import secrets
import subprocess
import sys
import urllib.error
import urllib.request
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
import fj  # noqa: E402

STATE = Path.home() / "class_tensei_state"
PRIVATE = STATE / "private"
results: list[tuple[str, bool, str]] = []
# Name search over every mounted filesystem (bind mounts included), skipping kernel pseudo-filesystems.
FIND = r"find / \( -path /proc -o -path /sys -o -path /dev \) -prune -o -name '.isolation-canary-*' -print 2>/dev/null | head -n 3"


def check(name: str, ok: bool, detail: str = "") -> None:
    results.append((name, ok, detail))
    print(f"{'OK  ' if ok else 'FAIL'} {name}{(' — ' + detail) if detail and not ok else ''}", flush=True)


def sh(*cmd: str, check_rc: bool = False) -> subprocess.CompletedProcess:
    return subprocess.run(list(cmd), capture_output=True, text=True, check=check_rc)


def main() -> int:
    created_dir = not PRIVATE.exists()
    PRIVATE.mkdir(parents=True, exist_ok=True)
    PRIVATE.chmod(0o700)
    token = "canary-" + secrets.token_hex(8)
    canary = PRIVATE / f".isolation-{token}"   # → .isolation-canary-<hex>
    canary.write_text(token + "\n")
    try:
        # 0. Positive control: the same search DOES find the canary where it is visible (the host).
        host = sh("sh", "-c", FIND.replace("find / ", f"find {PRIVATE} ")).stdout
        check("control: the canary search finds the canary on the host", token in host, host[:100])
        # 1. Forgejo as a student
        creds = json.loads(fj.read_secret("forgejo_students.json"))
        st = fj.Client(basic=("akane", creds["akane"]))
        repos = {r["full_name"] for r in st.get("/repos/search", query={"limit": 50, "q": ""})["data"]}
        check("student sees only class repos", repos <= {"class/tensei", "class/tensei-e2e"}, str(repos))
        for path in ("/repos/teacher/private", "/repos/class/private", f"/repos/{getpass.getuser()}/private"):
            check(f"student cannot open {path}", not st.exists(path))
        admin = fj.admin()
        all_repos = {r["full_name"] for r in admin.get("/repos/search", query={"limit": 50})["data"]}
        check("no Forgejo repo is the private repo", not any("private" in r for r in all_repos), str(all_repos))
        for r in sorted(all_repos):
            tree = admin.get(f"/repos/{r}/git/trees/main?recursive=true&per_page=10000") if admin.exists(f"/repos/{r}/branches/main") else {"tree": []}
            leaked = [e["path"] for e in tree.get("tree", []) if "cooldown_seconds" in e["path"] or "price_gold" in e["path"]
                      or e["path"].startswith("stages/")]
            check(f"{r} contains no private files", not leaked, str(leaked[:5]))

        # 2. Containers: no mount of the private repo, canary invisible
        for c in ("class-tensei-forgejo", "class-tensei-reviewer"):
            mounts = json.loads(sh("docker", "inspect", c, "--format", "{{json .Mounts}}").stdout or "[]")
            bad = [m["Source"] for m in mounts if str(PRIVATE) in m["Source"] or m["Source"] in (str(STATE), str(Path.home()))]
            check(f"{c} does not mount the private repo/state root/home", not bad, str(bad))
            found = sh("docker", "exec", c, "sh", "-c", FIND).stdout.strip()
            check(f"canary not readable inside {c}", found == "", found)

        # 3. A job container configured exactly like a real CI job
        runner = HERE.parent / "runner.sh"
        probe = sh("bash", str(runner), "probe", "sh", "-c",
                   f"ls {PRIVATE} 2>&1; ls {Path.home()} 2>&1; {FIND}; ls /var/run/docker.sock 2>&1; id -u")
        outp = probe.stdout
        check("CI job container cannot see the private repo", "No such file" in outp.splitlines()[0] if outp else False, outp[:200])
        check("CI job container has no canary anywhere", token not in outp, outp[:200])
        sock = next((ln for ln in outp.splitlines() if "docker.sock" in ln), "")
        check("CI job container has no docker socket", "No such file" in sock, sock)
        check("CI job runs as uid 1000 (not root)", outp.strip().splitlines()[-1] == "1000", outp[-50:])

        # 4. The host relay serves nothing but the webhook endpoint
        try:
            urllib.request.urlopen("http://172.31.240.1:8942/private/stages", timeout=5)
            check("hook relay exposes no files", False)
        except urllib.error.HTTPError as e:
            check("hook relay exposes no files", e.code == 404)
        except urllib.error.URLError:
            check("hook relay exposes no files (relay not running)", True)

        # 5. Tooling
        r = sh("bash", str(HERE.parent / "sync.sh"), "--repo", str(PRIVATE), "--dry-run")
        check("sync.sh refuses the private repo", r.returncode == 2, r.stderr.strip())
        if (PRIVATE / ".git").exists():
            remotes = sh("git", "-C", str(PRIVATE), "remote", "-v").stdout.strip()
            check("private repo has no git remote", remotes == "", remotes)
        mode = oct(PRIVATE.stat().st_mode & 0o777)
        check("private repo dir is 700", mode == "0o700", mode)
    finally:
        canary.unlink(missing_ok=True)
        if created_dir:
            try:
                PRIVATE.rmdir()
            except OSError:
                pass
    failed = [n for n, ok, _ in results if not ok]
    print(f"{len(results) - len(failed)}/{len(results)} isolation checks passed")
    return 1 if failed else 0


def test_private_isolation():
    """pytest entry (REQ-0024: every test file yields a result in tools/py_tests.py). A live probe of the work
    server (Forgejo and its containers, a CI job container, the hook relay, the private repo; a `find /` per
    container) — run only when asked, never as a side effect of a test sweep."""
    import os
    import pytest
    if os.environ.get("CT_LIVE_INFRA") != "1":
        pytest.skip("live probe of the work server's Forgejo, containers and private repo: "
                    "run it there with CT_LIVE_INFRA=1 (or python3 tools/forgejo/tests/test_private_isolation.py)")
    assert main() == 0


if __name__ == "__main__":
    sys.exit(main())
