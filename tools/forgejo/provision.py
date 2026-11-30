#!/usr/bin/env python3
"""Provision the class Forgejo (60-pr-gates §1–§2). Idempotent; safe to re-run.

Creates: admin `teacher`, bots `tensei-bot` (read) and `tensei-reviewer` (comments + statuses), org `class`,
repo(s), teams, branch protection (main: teacher-only push/merge + required gate checks; `<id>/**`: owner + teacher),
labels, the push webhook (→ game server via the host relay), the runner registration, and one restricted account
per student of a roster (login = student id, e-mail `<id>@students.invalid`, no real names — spec 1.4).

Secrets go to ~/secrets/class_tensei/ (600) and are never printed:
  forgejo_teacher_password, forgejo_admin_token, forgejo_reviewer_token, forgejo_server_token,
  forgejo_webhook_secret, forgejo_runner_token, forgejo_students.json (fictional fixture accounts only).

Usage: provision.py [--roster tests/fixtures/class25/roster.yaml] [--repo tensei] [--extra-repo tensei-e2e]
"""
from __future__ import annotations

import argparse
import json
import secrets
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import fj  # noqa: E402

CONTAINER = "class-tensei-forgejo"
ORG = "class"
# Statuses set by tools/gates/report.py (and gate/ai-review by the reviewer service) — required to merge main.
GATE_CONTEXTS = ["gate/ownership", "gate/build", "gate/ai-review", "gate/card", "gate/tests"]
HOOK_URL = "http://172.31.240.1:8942/api/hooks/forgejo"   # host relay → game server 127.0.0.1:8920 (hookrelay.py)


def log(msg: str) -> None:
    print(f"[provision] {msg}", flush=True)


def forgejo_cli(*args: str, stdin: str | None = None) -> str:
    """Run the forgejo CLI in the container. Secrets are passed on stdin only; errors never echo argv/stdin."""
    cmd = ["docker", "exec", "-i" if stdin is not None else "-t", "-u", "1000", CONTAINER, "forgejo", *args]
    if stdin is None:
        cmd.remove("-t")
    out = subprocess.run(cmd, capture_output=True, text=True, input=stdin)
    if out.returncode != 0:
        raise SystemExit(f"forgejo {args[0]} {args[1] if len(args) > 1 else ''} failed: {out.stderr.strip()[-400:]}")
    return out.stdout.strip()


def wait_ready() -> None:
    c = fj.Client()
    for _ in range(60):
        try:
            c.call("GET", "/version", ok=(200, 401, 403))
            return
        except Exception:
            time.sleep(2)
    raise SystemExit("Forgejo not reachable on 127.0.0.1:8940")


def ensure_admin() -> fj.Client:
    tok = fj.read_secret("forgejo_admin_token")
    if tok:
        c = fj.Client(token=tok)
        try:
            if c.get("/user")["login"] == "teacher":
                return c
        except fj.ApiError:
            pass
    pw = fj.read_secret("forgejo_teacher_password")
    if not pw:
        pw = secrets.token_urlsafe(18).lower().replace("-", "a").replace("_", "b") + "7"
        fj.write_secret("forgejo_teacher_password", pw)
    users = forgejo_cli("admin", "user", "list", "--admin")
    if "teacher" not in users.split():
        # Password goes through a file inside the container's tmp, not argv of a long-lived process.
        forgejo_cli("admin", "user", "create", "--admin", "--username", "teacher", "--email",
                    "teacher@class.invalid", "--random-password", "--must-change-password=false")
        log("created admin teacher")
    tok = forgejo_cli("admin", "user", "generate-access-token", "--username", "teacher", "--token-name",
                      f"provision-{int(time.time())}", "--scopes", "all", "--raw")
    fj.write_secret("forgejo_admin_token", tok)
    c = fj.Client(token=tok)
    c.patch("/admin/users/teacher", {"login_name": "teacher", "source_id": 0, "password": pw,
                                     "must_change_password": False})
    return c


def ensure_user(c: fj.Client, login: str, *, restricted: bool, full_name: str = "") -> str:
    """Create (or reset) a user; returns its password (only kept for bots/fixture accounts)."""
    pw = secrets.token_urlsafe(14).lower().replace("-", "a").replace("_", "b") + "5"
    if not c.exists(f"/users/{login}"):
        c.post("/admin/users", {"username": login, "email": f"{login}@students.invalid" if restricted
                                else f"{login}@class.invalid", "password": pw, "must_change_password": False,
                                "full_name": full_name, "send_notify": False, "visibility": "private"})
        log(f"created user {login}")
    c.patch(f"/admin/users/{login}", {"login_name": login, "source_id": 0, "password": pw,
                                       "must_change_password": False, "restricted": restricted,
                                       "max_repo_creation": 0, "allow_create_organization": False,
                                       "visibility": "private"})
    return pw


def user_token(login: str, pw: str, name: str, scopes: list[str], secret_name: str | None = None) -> str:
    """Returns a token for `login`; an existing stored token that still works is kept (no rotation on re-runs,
    so services holding it — the reviewer — keep working)."""
    if secret_name and (old := fj.read_secret(secret_name)):
        try:
            if fj.Client(token=old).get("/user")["login"] == login:
                return old
        except fj.ApiError:
            pass
    u = fj.Client(basic=(login, pw))
    for t in u.get(f"/users/{login}/tokens"):
        if t["name"] == name:
            u.delete(f"/users/{login}/tokens/{t['id']}")
    return u.post(f"/users/{login}/tokens", {"name": name, "scopes": scopes})["sha1"]


def ensure_org_and_teams(c: fj.Client) -> dict:
    if not c.exists(f"/orgs/{ORG}"):
        c.post("/orgs", {"username": ORG, "full_name": "クラス転移タワーディフェンス", "visibility": "private",
                         "repo_admin_change_team_access": False})
        log("created org class")
    teams = {t["name"]: t for t in c.get(f"/orgs/{ORG}/teams")}
    want = {
        "students": {"permission": "write", "units": ["repo.code", "repo.pulls", "repo.issues"],
                     "can_create_org_repo": False, "includes_all_repositories": False},
        "bots": {"permission": "write", "units": ["repo.code", "repo.pulls", "repo.issues"],
                 "can_create_org_repo": False, "includes_all_repositories": False},
    }
    for name, spec in want.items():
        body = {"name": name, "description": name, **spec}
        if name in teams:
            c.patch(f"/teams/{teams[name]['id']}", body)
        else:
            teams[name] = c.post(f"/orgs/{ORG}/teams", body)
            log(f"created team {name}")
    return {n: t["id"] for n, t in teams.items()}


def ensure_repo(c: fj.Client, name: str, team_ids: dict) -> None:
    if not c.exists(f"/repos/{ORG}/{name}"):
        c.post(f"/orgs/{ORG}/repos", {"name": name, "private": True, "default_branch": "main",
                                      "description": "class_tensei class repo (60-pr-gates)"})
        log(f"created repo {ORG}/{name}")
    c.patch(f"/repos/{ORG}/{name}", {
        "has_issues": True, "has_wiki": False, "has_projects": False, "has_releases": False, "has_packages": False,
        "has_actions": True, "has_pull_requests": True,
        "allow_merge_commits": False, "allow_squash_merge": False, "allow_rebase_explicit": False,
        "allow_rebase": True, "allow_fast_forward_only_merge": True, "default_merge_style": "rebase",
        "allow_rebase_update": True, "default_delete_branch_after_merge": False,   # student branches are protected
        "ignore_whitespace_conflicts": False,
    })
    for team in ("students", "bots"):
        c.put(f"/teams/{team_ids[team]}/repos/{ORG}/{name}")
    existing = {lb["name"] for lb in c.get(f"/repos/{ORG}/{name}/labels")}
    for lname, color, desc in [("library", "#1d76db", "ライブラリ（C#）の拡張PR"),
                               ("library-run", "#d93f0b", "講師が確認済み：ライブラリPRのテストを実行してよい"),
                               ("content", "#0e8a16", "生徒のユニット・アイテムPR")]:
        if lname not in existing:
            c.post(f"/repos/{ORG}/{name}/labels", {"name": lname, "color": color, "description": desc})


def protect(c: fj.Client, repo: str, students: list[str], contexts: list[str]) -> None:
    rules = {r["rule_name"]: r for r in c.get(f"/repos/{ORG}/{repo}/branch_protections")}
    main = {
        "rule_name": "main", "enable_push": True, "enable_push_whitelist": True,
        "push_whitelist_usernames": ["teacher"], "push_whitelist_deploy_keys": False,
        "enable_merge_whitelist": True, "merge_whitelist_usernames": ["teacher"],
        "enable_status_check": bool(contexts), "status_check_contexts": contexts,
        "required_approvals": 0, "block_on_rejected_reviews": False, "block_on_outdated_branch": False,
        "dismiss_stale_approvals": True, "require_signed_commits": False,
        "enable_approvals_whitelist": False, "apply_to_admins": True,   # the teacher (admin) cannot bypass the gates either
    }
    _upsert_rule(c, repo, rules, main)
    for sid in students:
        _upsert_rule(c, repo, rules, {"rule_name": f"{sid}/**", "enable_push": True, "enable_push_whitelist": True,
                                      "push_whitelist_usernames": [sid, "teacher"], "enable_merge_whitelist": True,
                                      "merge_whitelist_usernames": ["teacher"], "required_approvals": 0})


def _upsert_rule(c, repo, rules, body):
    name = body["rule_name"]
    if name in rules:
        c.patch(f"/repos/{ORG}/{repo}/branch_protections/{name.replace('/', '%2F')}",
                {k: v for k, v in body.items() if k != "rule_name"})
    else:
        c.post(f"/repos/{ORG}/{repo}/branch_protections", body)


def ensure_webhook(c: fj.Client, repo: str) -> None:
    secret = fj.read_secret("forgejo_webhook_secret")
    if not secret:
        secret = secrets.token_hex(32)
        fj.write_secret("forgejo_webhook_secret", secret)
    for h in c.get(f"/repos/{ORG}/{repo}/hooks"):
        if h["config"].get("url") == HOOK_URL:
            c.delete(f"/repos/{ORG}/{repo}/hooks/{h['id']}")
    c.post(f"/repos/{ORG}/{repo}/hooks", {"type": "forgejo", "active": True, "events": ["push"],
                                          "branch_filter": "main",
                                          "config": {"url": HOOK_URL, "content_type": "json", "secret": secret}})


def ensure_runner_secret() -> None:
    """Pre-register the runner with a shared secret (forgejo-cli actions register); idempotent."""
    sec = fj.read_secret("forgejo_runner_token")
    if not sec:
        sec = secrets.token_hex(20)
        fj.write_secret("forgejo_runner_token", sec)
    forgejo_cli("forgejo-cli", "actions", "register", "--name", "class-tensei-runner", "--scope", ORG,
                "--labels", "tensei", "--secret-stdin", "-", stdin=sec)


def load_roster(path: Path) -> list[str]:
    import yaml  # tools venv
    data = yaml.safe_load(path.read_text(encoding="utf-8"))
    return [s["id"] for s in data["students"]]


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--roster", default=None)
    ap.add_argument("--repo", action="append", default=None, help="repo(s) in org class (default: tensei)")
    ap.add_argument("--contexts", choices=["gates", "none"], default="gates",
                    help="required status checks on main")
    ap.add_argument("--fixture-accounts", action="store_true",
                    help="store fictional students' passwords in forgejo_students.json (tests/e2e only)")
    a = ap.parse_args()
    repos = a.repo or ["tensei"]

    wait_ready()
    c = ensure_admin()
    log("admin ok")
    # Bots
    pw = ensure_user(c, "tensei-reviewer", restricted=True, full_name="AIレビュー")
    fj.write_secret("forgejo_reviewer_token", user_token("tensei-reviewer", pw, "reviewer",
                                                         ["write:repository", "write:issue", "read:user"],
                                                         "forgejo_reviewer_token"))
    pw = ensure_user(c, "tensei-bot", restricted=True, full_name="ゲームサーバー")
    fj.write_secret("forgejo_server_token", user_token("tensei-bot", pw, "server", ["read:repository", "read:user"],
                                                       "forgejo_server_token"))
    team_ids = ensure_org_and_teams(c)
    c.put(f"/teams/{team_ids['bots']}/members/tensei-reviewer")
    c.put(f"/teams/{team_ids['bots']}/members/tensei-bot")
    students: list[str] = load_roster(Path(a.roster)) if a.roster else []
    creds = {}
    for sid in students:
        creds[sid] = ensure_user(c, sid, restricted=True)
        c.put(f"/teams/{team_ids['students']}/members/{sid}")
    if a.fixture_accounts and creds:
        fj.write_secret("forgejo_students.json", json.dumps(creds))
    for repo in repos:
        ensure_repo(c, repo, team_ids)
        protect(c, repo, students, GATE_CONTEXTS if a.contexts == "gates" else [])
        ensure_webhook(c, repo)
        log(f"repo {ORG}/{repo} configured")
    ensure_runner_secret()
    log(f"done: {len(students)} students, repos {', '.join(repos)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
