#!/usr/bin/env python3
"""class_tensei dashboard server: serves the generated static site on 127.0.0.1 and regenerates it.

Every --interval seconds it runs tools/dash/gen.py (the copy in --repo, i.e. the `main` checkout)
as a subprocess, so merged generator changes go live without restarting this process.
Stdlib only. Adds noindex and basic security headers; no directory listings, no dotfiles.
GET /healthz -> {"ok": bool, "last_gen_ok": bool, "last_gen_age_s": n}
"""
import argparse
import json
import os
import subprocess
import sys
import threading
import time
from functools import partial
from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer

STATE = {"last_ok": None, "last_run": 0.0, "last_ok_time": 0.0}

CSP = ("default-src 'self'; img-src 'self' data:; media-src 'self'; style-src 'self' 'unsafe-inline'; "
       "script-src 'self'; object-src 'none'; frame-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'")


class Handler(SimpleHTTPRequestHandler):
    server_version = "dashboard"
    sys_version = ""

    def end_headers(self):
        self.send_header("X-Robots-Tag", "noindex, nofollow, noarchive")
        self.send_header("X-Content-Type-Options", "nosniff")
        self.send_header("Referrer-Policy", "no-referrer")
        p = self.path.split("?", 1)[0]
        if p == "/" or p.endswith(".html"):  # not on artifacts: a CSP would break the browser's PDF viewer
            self.send_header("Content-Security-Policy", CSP)
        if p.startswith("/artifacts/"):
            self.send_header("Cache-Control", "public, max-age=300")
        else:
            self.send_header("Cache-Control", "no-cache")
        super().end_headers()

    def guess_type(self, path):
        t = super().guess_type(path)
        if t.startswith("text/") or t in ("application/javascript", "application/json"):
            t += "; charset=utf-8"
        return t

    def list_directory(self, path):
        self.send_error(404)
        return None

    def _blocked(self):
        p = self.path.split("?", 1)[0]
        return any(seg.startswith(".") for seg in p.split("/") if seg) or p.endswith(".tmp")

    def do_GET(self):
        if self.path.split("?", 1)[0] == "/healthz":
            age = time.time() - STATE["last_ok_time"] if STATE["last_ok_time"] else None
            ok = bool(STATE["last_ok"]) and age is not None and age < 300
            body = json.dumps({"ok": ok, "last_gen_ok": STATE["last_ok"],
                               "last_gen_age_s": None if age is None else round(age)}).encode()
            self.send_response(200 if ok else 503)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
            return
        if self._blocked():
            self.send_error(404)
            return
        super().do_GET()

    def do_HEAD(self):
        if self._blocked():
            self.send_error(404)
            return
        super().do_HEAD()

    def log_message(self, fmt, *args):  # quiet: only errors go to the journal
        pass

    def log_error(self, fmt, *args):
        sys.stderr.write("http: " + (fmt % args) + "\n")


def regen_loop(args):
    gen = os.path.join(args.repo, "tools", "dash", "gen.py")
    while True:
        t0 = time.time()
        try:
            r = subprocess.run([sys.executable, gen, "--repo", args.repo, "--data", args.data, "--site", args.site],
                               capture_output=True, text=True, timeout=120)
            ok = r.returncode == 0
            if r.stderr.strip():
                sys.stderr.write("gen: " + r.stderr.strip()[-2000:] + "\n")
        except Exception as exc:  # noqa: BLE001
            ok = False
            sys.stderr.write("gen: %s\n" % exc)
        STATE["last_ok"], STATE["last_run"] = ok, t0
        if ok:
            STATE["last_ok_time"] = time.time()
        time.sleep(max(1.0, args.interval - (time.time() - t0)))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--port", type=int, default=8910)
    ap.add_argument("--interval", type=float, default=30.0)
    ap.add_argument("--repo", default=os.path.expanduser("~/class_tensei"))
    ap.add_argument("--data", default=os.path.expanduser("~/class_tensei_state/dashboard/data"))
    ap.add_argument("--site", default=os.path.expanduser("~/class_tensei_state/dashboard/site"))
    args = ap.parse_args()
    os.makedirs(args.site, exist_ok=True)
    threading.Thread(target=regen_loop, args=(args,), daemon=True).start()
    httpd = ThreadingHTTPServer((args.host, args.port), partial(Handler, directory=args.site))
    httpd.daemon_threads = True
    sys.stderr.write("dashboard: serving %s on http://%s:%d\n" % (args.site, args.host, args.port))
    httpd.serve_forever()


if __name__ == "__main__":
    main()
