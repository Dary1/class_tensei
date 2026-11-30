#!/usr/bin/env python3
"""Webhook relay: Forgejo (docker network class-tensei-git) → game server (127.0.0.1:8920) on devserver (REQ-0009).

Forgejo runs in a container and cannot reach the host's loopback; the game server binds 127.0.0.1 only. This relay
listens on the docker network's gateway address (172.31.240.1:8942 — not reachable from outside the host) and
forwards only `POST /api/hooks/forgejo`, unchanged (body + Forgejo signature headers), so the server verifies the
HMAC itself (40-server §11). It keeps the last 50 deliveries (headers + body, no secrets) under
~/class_tensei_state/forgejo/hooks/ for the e2e test and for replaying deliveries the server missed.
In production the server is on the cabinet PC and receives the webhook directly over LAN/tunnel (no relay).
"""
from __future__ import annotations

import argparse
import json
import os
import time
import urllib.error
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

SPOOL = Path(os.environ.get("CLASS_TENSEI_STATE", str(Path.home() / "class_tensei_state"))) / "forgejo" / "hooks"
PATH = "/api/hooks/forgejo"
FWD_HEADERS = ("Content-Type", "X-Forgejo-Event", "X-Forgejo-Delivery", "X-Forgejo-Signature",
               "X-Gitea-Event", "X-Gitea-Delivery", "X-Gitea-Signature", "X-Hub-Signature-256")
MAX_BODY = 5 * 1024 * 1024
KEEP = 50


def spool(headers: dict, body: bytes, forwarded: int | None) -> None:
    SPOOL.mkdir(parents=True, exist_ok=True)
    name = f"{time.strftime('%Y%m%dT%H%M%S')}-{headers.get('X-Forgejo-Delivery', 'x')[:36]}.json"
    tmp = SPOOL / (name + ".tmp")
    tmp.write_text(json.dumps({"headers": headers, "forwarded_status": forwarded,
                               "body": body.decode("utf-8", "replace")}, ensure_ascii=False))
    os.replace(tmp, SPOOL / name)
    files = sorted(SPOOL.glob("*.json"))
    for old in files[:-KEEP]:
        old.unlink(missing_ok=True)


class Handler(BaseHTTPRequestHandler):
    target = "http://127.0.0.1:8920"

    def log_message(self, fmt, *args):  # journal, short
        print("hookrelay:", fmt % args, flush=True)

    def do_POST(self):
        if self.path != PATH:
            self.send_error(404)
            return
        n = int(self.headers.get("Content-Length") or 0)
        if n <= 0 or n > MAX_BODY:
            self.send_error(413)
            return
        body = self.rfile.read(n)
        headers = {h: self.headers[h] for h in FWD_HEADERS if self.headers.get(h)}
        status = None
        try:
            req = urllib.request.Request(self.target + PATH, data=body, method="POST", headers=headers)
            with urllib.request.urlopen(req, timeout=10) as r:
                status = r.status
                payload = r.read()
        except urllib.error.HTTPError as e:
            status, payload = e.code, e.read()
        except Exception as e:  # server down: Forgejo records the failed delivery; spool keeps it for replay
            status, payload = None, f"relay: target unreachable ({type(e).__name__})".encode()
        spool(headers, body, status)
        self.send_response(status or 502)
        self.send_header("Content-Type", "text/plain; charset=utf-8")
        self.end_headers()
        self.wfile.write(payload[:2000])

    def do_GET(self):
        if self.path == "/healthz":
            self.send_response(200)
            self.end_headers()
            self.wfile.write(b"ok")
        else:
            self.send_error(404)


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--listen", default="172.31.240.1:8942")
    ap.add_argument("--target", default="http://127.0.0.1:8920")
    a = ap.parse_args()
    host, port = a.listen.rsplit(":", 1)
    Handler.target = a.target.rstrip("/")
    ThreadingHTTPServer((host, int(port)), Handler).serve_forever()


if __name__ == "__main__":
    main()
