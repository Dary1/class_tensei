#!/usr/bin/env python3
"""AI reviewer service (REQ-0009, 60-pr-gates §4, DG-4). Runs in the class-tensei-reviewer container.

POST /review {"repo": "class/tensei", "pr": 12, "head_sha": "…", "gate_reports": {gate: report}}
  → reviews (pr, head_sha) once (idempotent), posts ONE review of type COMMENT (never approve / request changes)
    and the commit status gate/ai-review = success. Without an API key (or over budget) it posts the
    「AIレビューは未設定です」 notice instead — the gate is skipped with a notice, never failed.
GET /healthz → {"ok": true, "mode": "live"|"notice"}
The Anthropic key and the reviewer's Forgejo token are read from files mounted only into this container.
"""
from __future__ import annotations

import json
import os
import re
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import reviewer as rv

FORGEJO = os.environ.get("FORGEJO_URL", "http://forgejo:3000").rstrip("/")
STATE = Path(os.environ.get("REVIEWER_STATE", "/var/lib/reviewer"))
TEXT_EXT = (".yaml", ".yml", ".lua", ".md", ".cs")
LOCK = threading.Lock()


def token() -> str:
    t = rv.read_key(os.environ.get("REVIEWER_TOKEN_FILE"))
    if not t:
        raise RuntimeError("reviewer token missing")
    return t


def api(method: str, path: str, body=None, raw=False):
    req = urllib.request.Request(f"{FORGEJO}/api/v1{path}", method=method,
                                 data=json.dumps(body).encode() if body is not None else None,
                                 headers={"Authorization": f"token {token()}", "Content-Type": "application/json",
                                          "Accept": "application/json"})
    with urllib.request.urlopen(req, timeout=30) as r:
        data = r.read()
    if raw:
        return data.decode("utf-8", "replace")
    return json.loads(data) if data else None


def month_usage_file() -> Path:
    return STATE / f"usage-{time.strftime('%Y-%m')}.json"


def month_input_tokens() -> int:
    f = month_usage_file()
    return json.loads(f.read_text())["input"] if f.exists() else 0


def add_usage(u: dict) -> None:
    f = month_usage_file()
    cur = json.loads(f.read_text()) if f.exists() else {"input": 0, "output": 0, "reviews": 0}
    cur["input"] += int(u.get("input", 0))
    cur["output"] += int(u.get("output", 0))
    cur["reviews"] += 1
    tmp = f.with_suffix(".tmp")
    tmp.write_text(json.dumps(cur))
    os.replace(tmp, f)


def collect(repo: str, pr: dict, head: str) -> rv.PrInput:
    author = pr["user"]["login"]
    diff = api("GET", f"/repos/{repo}/pulls/{pr['number']}.diff", raw=True)
    tree = api("GET", f"/repos/{repo}/git/trees/{head}?recursive=true&per_page=10000")
    prefixes = (f"content/students/{author}/", f"core/Tensei.Library/Extensions/{author}/",
                f"core/tests~/Tensei.Library.Tests/Extensions/{author}/")
    files: dict[str, str] = {}
    for e in tree.get("tree", []):
        p = e.get("path", "")
        if e.get("type") == "blob" and p.startswith(prefixes) and p.endswith(TEXT_EXT) and e.get("size", 0) <= 65536:
            q = urllib.parse.quote(p)
            files[p] = api("GET", f"/repos/{repo}/raw/{q}?ref={head}", raw=True)
        if len(files) >= 40:
            break
    cat = ""
    try:
        cat = api("GET", f"/repos/{repo}/raw/docs%2Fguides%2Feffects-ja.md?ref={pr['base']['ref']}", raw=True)[:6000]
    except urllib.error.HTTPError:
        pass
    return rv.PrInput(author=author, title=pr.get("title", ""), body=pr.get("body", "") or "", diff=diff,
                      files=files, catalogue=cat)


def do_review(req: dict) -> tuple[int, dict]:
    cfg = rv.load_config()
    repo, num, head = req.get("repo", ""), int(req.get("pr", 0)), req.get("head_sha", "")
    if repo not in cfg.get("repo_allowlist", []) or num <= 0 or not re.fullmatch(r"[0-9a-f]{40}", head):
        return 400, {"error": "bad request"}
    done = STATE / "reviews" / repo.replace("/", "__") / f"{num}-{head}.json"
    with LOCK:
        if done.exists():
            return 200, {**json.loads(done.read_text()), "cached": True}
        pr = api("GET", f"/repos/{repo}/pulls/{num}")
        if pr["head"]["sha"] != head or pr["state"] != "open":
            return 409, {"error": "head sha mismatch or PR not open"}
        key = rv.read_key(os.environ.get("ANTHROPIC_KEY_FILE"))
        over = month_input_tokens() >= int(cfg.get("monthly_input_token_budget", 3_000_000))
        if key and not over:
            inp = collect(repo, pr, head)
            inp.gate_reports = req.get("gate_reports") or {}
            result = rv.review(inp, rv.AnthropicTransport(key, cfg), cfg)
            add_usage(result.get("usage", {}))
            mode = "live"
        else:
            note = rv.NOT_CONFIGURED if not key else "今月のAIレビューの上限に達したため、AIレビューは休みです。講師のレビューを待ってください。"
            result = {"status": "notice", "comment": "### 🤖 AIによる一次レビュー\n\n" + note, "points": [], "dropped": [],
                      "usage": {}, "transport": "none"}
            mode = "notice"
        api("POST", f"/repos/{repo}/pulls/{num}/reviews", {"event": "COMMENT", "body": result["comment"], "commit_id": head})
        desc = {"live": f"指摘・質問 {len(result['points'])} 件", "notice": "スキップ（AIレビュー未設定）"}.get(mode, "スキップ")
        if result["status"] in ("unavailable", "refused"):
            desc = "スキップ（今回は利用不可）"
        api("POST", f"/repos/{repo}/statuses/{head}", {"state": "success", "context": cfg.get("status_context", "gate/ai-review"),
                                                       "description": desc})
        out = {"mode": mode, "status": result["status"], "points": len(result["points"]),
               "dropped": len(result["dropped"]), "usage": result.get("usage", {}), "comment": result["comment"]}
        done.parent.mkdir(parents=True, exist_ok=True)
        done.write_text(json.dumps(out, ensure_ascii=False))
        return 200, out


class Handler(BaseHTTPRequestHandler):
    def log_message(self, fmt, *args):
        print("reviewer:", fmt % args, flush=True)

    def send_json(self, code: int, obj: dict) -> None:
        b = json.dumps(obj, ensure_ascii=False).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(b)))
        self.end_headers()
        self.wfile.write(b)

    def do_GET(self):
        if self.path == "/healthz":
            mode = "live" if rv.read_key(os.environ.get("ANTHROPIC_KEY_FILE")) else "notice"
            self.send_json(200, {"ok": True, "mode": mode})
        else:
            self.send_json(404, {"error": "not found"})

    def do_POST(self):
        if self.path != "/review":
            self.send_json(404, {"error": "not found"})
            return
        n = int(self.headers.get("Content-Length") or 0)
        if n <= 0 or n > 512 * 1024:
            self.send_json(413, {"error": "too large"})
            return
        try:
            code, out = do_review(json.loads(self.rfile.read(n)))
        except urllib.error.HTTPError as e:
            code, out = 502, {"error": f"forgejo {e.code}"}
        except Exception as e:  # never leak secrets: messages only
            code, out = 500, {"error": type(e).__name__}
        self.send_json(code, out)


if __name__ == "__main__":
    STATE.mkdir(parents=True, exist_ok=True)
    ThreadingHTTPServer(("0.0.0.0", 8950), Handler).serve_forever()
