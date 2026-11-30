#!/usr/bin/env python3
"""Forgejo end-to-end demonstration (REQ-0009 `forgejo-e2e`).

Fictional students (accounts from provision.py --fixture-accounts, nicknames only) push branches and open good and
bad PRs on the sandbox repo class/tensei-e2e; the real runner runs the gates; statuses and comments appear on the PR;
students cannot merge or push to main or to someone else's branch; the teacher merges the good PRs (rebase/ff-only);
the push webhook reaches the host relay (HMAC verified) and the merged student folder changes its tree id
(= what the game server ingests as a `submitted` revision, 40-server §11).

Usage: e2e.py --commit <sha with the gate tools> --src <repo dir containing that commit> --out <report dir>
"""
from __future__ import annotations

import argparse
import hashlib
import hmac
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path

import yaml

sys.path.insert(0, str(Path(__file__).resolve().parent))
import fj  # noqa: E402

REPO = "class/tensei-e2e"
URL = f"{fj.FORGEJO_URL}/{REPO}.git"
CONTEXTS = ["gate/ownership", "gate/build", "gate/ai-review", "gate/card", "gate/tests"]
SCENARIOS = ["good-tune-shield", "good-new-item-hook", "bad-foreign-folder", "bad-card-digit", "bad-lua-literal",
             "bad-stat-budget", "bad-tests-no-cast", "bad-touch-workflow"]
HOOKS = Path(os.environ.get("CLASS_TENSEI_STATE", str(Path.home() / "class_tensei_state"))) / "forgejo" / "hooks"


def log(msg: str) -> None:
    print(f"[e2e] {msg}", flush=True)


class GitAs:
    """git with credentials from a file-backed askpass (no secret on argv)."""

    def __init__(self, login: str, password: str, workdir: Path):
        self.dir = workdir
        self.askpass = Path(tempfile.mkdtemp()) / "askpass.sh"
        secret_file = self.askpass.with_name("pw")
        fd = os.open(secret_file, os.O_WRONLY | os.O_CREAT, 0o600)
        os.write(fd, password.encode())
        os.close(fd)
        self.askpass.write_text(f'#!/bin/sh\ncase "$1" in Username*) echo {login};; *) cat {secret_file};; esac\n')
        self.askpass.chmod(0o700)

    def __call__(self, *args: str, check: bool = True) -> subprocess.CompletedProcess:
        env = {**os.environ, "GIT_ASKPASS": str(self.askpass), "GIT_TERMINAL_PROMPT": "0"}
        r = subprocess.run(["git", "-C", str(self.dir), *args], env=env, capture_output=True, text=True)
        if check and r.returncode != 0:
            raise RuntimeError(f"git {args[0]} failed: {r.stderr.strip()[-300:]}")
        return r


def apply_pr(repo: Path, pr: dict) -> None:
    for e in pr.get("edits") or []:
        p = repo / e["file"]
        t = p.read_text(encoding="utf-8")
        assert e["old"] in t, f"edit target missing in {e['file']}"
        p.write_text(t.replace(e["old"], e["new"]), encoding="utf-8")
    for path, text in (pr.get("writes") or {}).items():
        p = repo / path
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(text, encoding="utf-8")
    for path in pr.get("deletes") or []:
        (repo / path).unlink()


def wait_statuses(admin: fj.Client, sha: str, timeout: int = 1500) -> dict:
    t0 = time.time()
    while time.time() - t0 < timeout:
        st = admin.get(f"/repos/{REPO}/commits/{sha}/status")
        by = {s["context"]: s for s in st.get("statuses") or []}
        if all(c in by and by[c]["status"] != "pending" for c in CONTEXTS):
            return {c: {"state": by[c]["status"], "desc": by[c].get("description", "")} for c in CONTEXTS if c in by}
        time.sleep(5)
    raise TimeoutError(f"gates did not finish for {sha[:10]}")


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--commit", required=True)
    ap.add_argument("--src", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--scenarios", default=",".join(SCENARIOS))
    a = ap.parse_args()
    out = Path(a.out)
    out.mkdir(parents=True, exist_ok=True)
    src = Path(a.src).resolve()
    fixtures = src / "tests" / "fixtures" / "gates"
    admin = fj.admin()
    creds = json.loads(fj.read_secret("forgejo_students.json"))
    report: dict = {"repo": REPO, "commit": a.commit, "prs": [], "probes": [], "merges": [], "webhook": {}, "ingest": {}}
    t_start = time.time()

    # 1. Reset the sandbox repo (delete + recreate with the same provisioning as class/tensei), then
    #    main = the commit under test + the gate fixture class as seed students.
    import provision
    if admin.exists(f"/repos/{REPO}"):
        admin.delete(f"/repos/{REPO}")
    team_ids = provision.ensure_org_and_teams(admin)
    provision.ensure_repo(admin, REPO.split("/")[1], team_ids)
    roster = provision.load_roster(src / "tests" / "fixtures" / "class25" / "roster.yaml")
    work = Path(tempfile.mkdtemp(prefix="ct-e2e-"))
    teacher = GitAs("teacher", fj.read_secret("forgejo_admin_token"), work / "teacher")
    subprocess.run(["git", "clone", "-q", "--no-checkout", str(src), str(work / "teacher")], check=True)
    teacher("checkout", "-q", "-B", "main", a.commit)
    teacher("config", "user.name", "teacher")
    teacher("config", "user.email", "teacher@class.invalid")
    seed = fixtures / "base" / "content" / "students"
    for sdir in seed.iterdir():
        dst = work / "teacher" / "content" / "students" / sdir.name
        if not dst.exists():
            shutil.copytree(sdir, dst)
    teacher("add", "-A")
    if teacher("diff", "--cached", "--quiet", check=False).returncode != 0:
        teacher("commit", "-qm", "e2e: seed fixture students (akane, bunta)")
    teacher("push", "-q", URL, "HEAD:refs/heads/main")
    provision.protect(admin, REPO.split("/")[1], roster, provision.GATE_CONTEXTS)
    provision.ensure_webhook(admin, REPO.split("/")[1])
    base_sha = teacher("rev-parse", "HEAD").stdout.strip()
    log(f"sandbox main = {base_sha[:10]}")

    # 2. Students push branches and open PRs.
    opened = []
    for name in a.scenarios.split(","):
        pr = yaml.safe_load((fixtures / "prs" / name / "pr.yaml").read_text(encoding="utf-8"))
        author = pr["author"]
        d = work / name
        subprocess.run(["git", "clone", "-q", str(work / "teacher"), str(d)], check=True)
        g = GitAs(author, creds[author], d)
        g("checkout", "-q", "-b", f"{author}/{name}", base_sha)
        g("config", "user.name", author)
        g("config", "user.email", f"{author}@students.invalid")
        apply_pr(d, pr)
        g("add", "-A")
        g("commit", "-qm", pr["title_ja"])
        g("push", "-q", URL, f"HEAD:refs/heads/{author}/{name}")
        head = g("rev-parse", "HEAD").stdout.strip()
        st = fj.Client(basic=(author, creds[author]))
        for attempt in range(5):   # a freshly recreated repo can answer 404 for a moment
            try:
                p = st.post(f"/repos/{REPO}/pulls", {"head": f"{author}/{name}", "base": "main",
                                                      "title": pr["title_ja"], "body": pr.get("body_ja", "")})
                break
            except fj.ApiError as e:
                if e.status != 404 or attempt == 4:
                    raise
                time.sleep(3)
        opened.append({"name": name, "author": author, "number": p["number"], "head": head,
                       "expect": pr["expect"]["fail"], "dir": str(d)})
        log(f"PR #{p['number']} {name} by {author}")

    # 3. Gates run in the runner; check every status.
    ok_all = True
    for o in opened:
        st = wait_statuses(admin, o["head"])
        exp = o["expect"]
        problems = []
        for g in ["ownership", "build", "card", "tests"]:
            want = "success"
            order = ["ownership", "build", "card", "tests"]
            if exp != "none" and order.index(g) >= order.index(exp):
                want = "failure" if g == exp or exp == "ownership" else None
            got = st.get(f"gate/{g}", {}).get("state")
            if want and got != want:
                problems.append(f"gate/{g}={got} (want {want})")
        if st.get("gate/ai-review", {}).get("state") != "success":
            problems.append("gate/ai-review not success")
        comments = admin.get(f"/repos/{REPO}/issues/{o['number']}/comments")
        summary = [c for c in comments if f"tensei-gates:{o['head']}" in (c.get("body") or "")]
        reviews = admin.get(f"/repos/{REPO}/pulls/{o['number']}/reviews")
        if not summary:
            problems.append("no gate summary comment")
        if exp != "ownership" and not any(r["user"]["login"] == "tensei-reviewer" and r["state"] == "COMMENT" for r in reviews):
            problems.append("no AI review comment (COMMENT) by tensei-reviewer")
        if any(r["state"] in ("APPROVED", "REQUEST_CHANGES") and r["user"]["login"] == "tensei-reviewer" for r in reviews):
            problems.append("reviewer approved/requested changes")
        o.update({"statuses": st, "ok": not problems, "problems": problems})
        ok_all &= not problems
        log(f"#{o['number']} {o['name']}: {'OK' if not problems else problems}")
    report["prs"] = opened

    # 4. Permission probes (students can't merge, push main, or push to someone else's branch).
    akane = fj.Client(basic=("akane", creds["akane"]))
    good = [o for o in opened if o["expect"] == "none"]
    probes = []
    try:
        akane.post(f"/repos/{REPO}/pulls/{good[0]['number']}/merge", {"Do": "fast-forward-only"})
        probes.append(("student cannot merge", False))
    except fj.ApiError as e:
        probes.append(("student cannot merge", e.status in (401, 403, 405, 409)))
    g = GitAs("akane", creds["akane"], Path(good[0]["dir"]))
    probes.append(("student cannot push main", g("push", "-q", URL, "HEAD:refs/heads/main", check=False).returncode != 0))
    probes.append(("student cannot push to another student's branch",
                   g("push", "-q", URL, "HEAD:refs/heads/bunta/hijack", check=False).returncode != 0))
    try:
        akane.post("/user/repos", {"name": "mine", "private": True})
        probes.append(("student cannot create repos", False))
    except fj.ApiError as e:
        # Forgejo answers 500 for "creation limit 0"; what matters is that no repo exists afterwards.
        probes.append(("student cannot create repos", e.status >= 400 and not admin.exists("/repos/akane/mine")))
    visible = {r["full_name"] for r in akane.get("/repos/search", query={"limit": 50})["data"]}
    probes.append(("student sees only the class repos", visible <= {"class/tensei", "class/tensei-e2e"}))
    report["probes"] = [{"probe": p, "ok": ok} for p, ok in probes]
    ok_all &= all(ok for _, ok in probes)
    for p, ok in probes:
        log(f"probe {p}: {'OK' if ok else 'FAILED'}")

    # 5. Teacher merges the good PRs.
    hook_before = {p.name for p in HOOKS.glob("*.json")} if HOOKS.exists() else set()
    main_before = admin.get(f"/repos/{REPO}/branches/main")["commit"]["id"]
    # Students' branches are protected (no force push), so an outdated PR is merged with style "rebase":
    # Forgejo replays the PR commits onto main and fast-forwards — history stays linear (PROJECT.md).
    # After main moves, Forgejo re-checks open PRs asynchronously; merging before that check fails, so retry.
    for o in good:
        for attempt in range(20):
            try:
                admin.post(f"/repos/{REPO}/pulls/{o['number']}/merge", {"Do": "rebase"})
                break
            except fj.ApiError as e:
                if attempt == 19 or e.status not in (405, 409, 500):
                    raise
                time.sleep(3)
        merged = admin.get(f"/repos/{REPO}/pulls/{o['number']}")
        report["merges"].append({"pr": o["number"], "merged": merged["merged"], "sha": merged.get("merge_commit_sha")})
        ok_all &= bool(merged["merged"])
        log(f"teacher merged #{o['number']}: {merged['merged']}")
    main_after = admin.get(f"/repos/{REPO}/branches/main")["commit"]["id"]
    # Linear history: every merge was a fast-forward.
    teacher("fetch", "-q", URL, "main")
    linear = teacher("rev-list", "--merges", f"{main_before}..FETCH_HEAD").stdout.strip() == ""
    report["linear_history"] = linear
    ok_all &= linear

    # 6. Webhook → host relay (HMAC) and ingest view (tree id of the merged student folders changed).
    secret = fj.read_secret("forgejo_webhook_secret").encode()
    deliveries = []
    for _ in range(30):
        new = sorted(p for p in HOOKS.glob("*.json") if p.name not in hook_before) if HOOKS.exists() else []
        if new:
            deliveries = [json.loads(p.read_text()) for p in new]
            if any(json.loads(d["body"]).get("after") == main_after for d in deliveries):
                break
        time.sleep(2)
    verified = []
    for d in deliveries:
        sig = d["headers"].get("X-Forgejo-Signature") or d["headers"].get("X-Gitea-Signature") or ""
        calc = hmac.new(secret, d["body"].encode(), hashlib.sha256).hexdigest()
        body = json.loads(d["body"])
        verified.append({"after": body.get("after"), "ref": body.get("ref"), "hmac_ok": hmac.compare_digest(sig, calc),
                         "forwarded_status": d.get("forwarded_status")})
    hook_ok = any(v["after"] == main_after and v["hmac_ok"] and v["ref"] == "refs/heads/main" for v in verified)
    report["webhook"] = {"deliveries": verified, "ok": hook_ok}
    ok_all &= hook_ok
    log(f"webhook delivered + HMAC ok: {hook_ok}")
    ingest = {}
    for o in good:
        for kind in ("unit", "item"):
            path = f"content/students/{o['author']}/{kind}"
            before = teacher("rev-parse", f"{main_before}:{path}", check=False).stdout.strip()
            after = teacher("rev-parse", f"FETCH_HEAD:{path}", check=False).stdout.strip()
            if before != after:
                ingest[f"{o['author']}/{kind}"] = {"tree_before": before[:12], "tree_after": after[:12],
                                                   "revision": f"{main_after[:7]}:{after[:12]}", "state": "submitted"}
    report["ingest"] = ingest
    want_ingest = {"akane/unit", "bunta/item"} & {f"{o['author']}/{k}" for o in good for k in ("unit", "item")}
    ok_all &= want_ingest <= set(ingest)
    report["ok"] = ok_all
    report["duration_s"] = round(time.time() - t_start, 1)
    (out / "forgejo-e2e.json").write_text(json.dumps(report, ensure_ascii=False, indent=1), encoding="utf-8")
    log(f"done ok={ok_all} in {report['duration_s']} s")
    shutil.rmtree(work, ignore_errors=True)
    return 0 if ok_all else 1


if __name__ == "__main__":
    sys.exit(main())
