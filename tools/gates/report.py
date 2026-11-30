#!/usr/bin/env python3
"""CI step after the gates (REQ-0009, DG-6): sets one commit status per gate (gate/ownership, gate/build,
gate/ai-review, gate/card, gate/tests), asks the AI reviewer service for gate 2, and posts/updates ONE Japanese
summary comment per head sha. Uses the job's automatic token (env GATES_TOKEN) — this step never runs PR code.

Usage (CI): report.py --out gate-out --repo class/tensei --pr 12 --sha <head> [--reviewer http://reviewer:8950]
            report.py ... --pending   (mark every gate pending at job start)
"""
from __future__ import annotations

import argparse
import json
import os
import sys
import urllib.error
import urllib.request
from pathlib import Path

GATES = ["ownership", "build", "ai-review", "card", "tests"]
TITLES = {
    "ownership": "ゲート0 所有権", "build": "ゲート1 ビルドチェック", "ai-review": "ゲート2 AIによる一次レビュー",
    "card": "ゲート3 説明文と設計データの一致", "tests": "ゲート4 効果のテスト",
}
SERVER = os.environ.get("GITHUB_SERVER_URL", "http://forgejo:3000").rstrip("/")


def api(method: str, path: str, body=None):
    req = urllib.request.Request(f"{SERVER}/api/v1{path}", method=method,
                                 data=json.dumps(body).encode() if body is not None else None,
                                 headers={"Authorization": f"token {os.environ['GATES_TOKEN']}",
                                          "Content-Type": "application/json", "Accept": "application/json"})
    with urllib.request.urlopen(req, timeout=30) as r:
        data = r.read()
    return json.loads(data) if data else None


def status(repo: str, sha: str, gate: str, state: str, desc: str, url: str | None) -> None:
    body = {"state": state, "context": f"gate/{gate}", "description": desc[:120]}
    if url:
        body["target_url"] = url
    api("POST", f"/repos/{repo}/statuses/{sha}", body)


def ask_reviewer(base: str, repo: str, pr: int, sha: str, reports: dict) -> dict | None:
    body = json.dumps({"repo": repo, "pr": pr, "head_sha": sha, "gate_reports": reports}).encode()
    req = urllib.request.Request(base.rstrip("/") + "/review", data=body, method="POST",
                                 headers={"Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(req, timeout=180) as r:
            return json.loads(r.read())
    except (urllib.error.URLError, TimeoutError, json.JSONDecodeError) as e:
        print(f"reviewer unavailable: {type(e).__name__}", file=sys.stderr)
        return None


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", required=True)
    ap.add_argument("--repo", required=True)
    ap.add_argument("--pr", type=int, required=True)
    ap.add_argument("--sha", required=True)
    ap.add_argument("--reviewer", default="http://reviewer:8950")
    ap.add_argument("--run-url", default=None)
    ap.add_argument("--pending", action="store_true")
    ap.add_argument("--trusted-labels", default=None, metavar="FILE",
                    help="write the PR labels that the teacher added (comma-separated) to FILE and exit")
    a = ap.parse_args()
    if a.trusted_labels:
        # Students have write access and could add `library-run` themselves: only labels added by the teacher count.
        events = api("GET", f"/repos/{a.repo}/issues/{a.pr}/timeline") or []
        current = {lb["name"] for lb in (api("GET", f"/repos/{a.repo}/issues/{a.pr}/labels") or [])}
        by_teacher = {e["label"]["name"] for e in events
                      if e.get("type") == "label" and e.get("label") and (e.get("user") or {}).get("login") == "teacher"}
        Path(a.trusted_labels).write_text(",".join(sorted(current & by_teacher)), encoding="utf-8")
        return 0
    if a.pending:
        for g in GATES:
            status(a.repo, a.sha, g, "pending", "実行中…", a.run_url)
        return 0

    out = Path(a.out)
    reports = {}
    for g in GATES:
        f = out / f"gate-{g}.json"
        if f.exists():
            reports[g] = json.loads(f.read_text(encoding="utf-8"))
    sections = []
    for g in ["ownership", "build", "card", "tests"]:
        r = reports.get(g)
        if r is None:
            status(a.repo, a.sha, g, "error", "実行されませんでした（CIのログを確認）", a.run_url)
            sections.append(f"### {TITLES[g]} — ⚠️ 実行されませんでした\n")
            continue
        if r.get("skipped"):
            status(a.repo, a.sha, g, "pending", "講師の確認待ち（library-run ラベル）", a.run_url)
        else:
            n = len(r.get("errors", []))
            status(a.repo, a.sha, g, "success" if r["ok"] else "failure",
                   "合格" if r["ok"] else f"直すところ {n} 件", a.run_url)
        md = out / f"gate-{g}.md"
        sections.append(md.read_text(encoding="utf-8") if md.exists() else "")

    # Gate 2: never blocks. Ownership failures skip the AI (nothing of the student's to review, saves cost).
    if reports.get("ownership", {}).get("ok"):
        rv = ask_reviewer(a.reviewer, a.repo, a.pr, a.sha,
                          {g: {"ok": r.get("ok"), "errors": r.get("errors", [])[:10]} for g, r in reports.items()})
        if rv is None or "error" in rv:
            status(a.repo, a.sha, "ai-review", "success", "スキップ（AIレビューに接続できません）", a.run_url)
            ai = "### ゲート2 AIによる一次レビュー — ⏭️ スキップ\n- AIレビューに接続できませんでした（ゲートは止めません）。\n"
        else:
            ai = (f"### ゲート2 AIによる一次レビュー — {'✅ コメントしました' if rv.get('mode') == 'live' else '⏭️ スキップ（未設定）'}\n"
                  "- AIの指摘と質問は、このPRのレビューコメントにあります。\n")
    else:
        status(a.repo, a.sha, "ai-review", "success", "スキップ（ゲート0が不合格）", a.run_url)
        ai = "### ゲート2 AIによる一次レビュー — ⏭️ スキップ\n- ゲート0（所有権）が不合格のため、AIレビューは行いません。\n"
    sections.insert(2, ai)

    failed = [g for g in ["ownership", "build", "card", "tests"] if g in reports and not reports[g]["ok"] and not reports[g].get("skipped")]
    head = ("## ✅ すべてのゲートに合格しました。講師のレビューを待ちましょう。" if not failed else
            "## ❌ 直すところがあります：" + "、".join(TITLES[g] for g in failed))
    marker = f"<!-- tensei-gates:{a.sha} -->"
    body = "\n\n".join([marker, head, *sections,
                        f"<sub>コミット {a.sha[:10]} の結果です。直してプッシュすると、もう一度チェックされます。"
                        + (f" [CIのログ]({a.run_url})" if a.run_url else "") + "</sub>"])
    comments = api("GET", f"/repos/{a.repo}/issues/{a.pr}/comments") or []
    mine = [c for c in comments if marker in (c.get("body") or "")]
    if mine:
        api("PATCH", f"/repos/{a.repo}/issues/comments/{mine[0]['id']}", {"body": body})
    else:
        api("POST", f"/repos/{a.repo}/issues/{a.pr}/comments", {"body": body})
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
