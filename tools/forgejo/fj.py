"""Tiny Forgejo API client (stdlib only) shared by provision.py, the e2e driver and tests.

Secrets are read from files and never printed. All calls go to the localhost-only instance (D11).
"""
from __future__ import annotations

import base64
import json
import os
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

FORGEJO_URL = os.environ.get("FORGEJO_URL", "http://127.0.0.1:8940")
SECRETS = Path(os.environ.get("CT_SECRETS", str(Path.home() / "secrets" / "class_tensei")))


class ApiError(RuntimeError):
    def __init__(self, status: int, method: str, path: str, body: str):
        super().__init__(f"{method} {path} -> HTTP {status}: {body[:300]}")
        self.status = status
        self.body = body


def read_secret(name: str) -> str | None:
    p = SECRETS / name
    if not p.is_file():
        return None
    return p.read_text(encoding="utf-8").strip()


def write_secret(name: str, value: str) -> None:
    SECRETS.mkdir(mode=0o700, parents=True, exist_ok=True)
    p = SECRETS / name
    tmp = p.with_suffix(p.suffix + ".tmp")
    fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, "w", encoding="utf-8") as f:
        f.write(value + "\n")
    os.replace(tmp, p)


class Client:
    def __init__(self, token: str | None = None, basic: tuple[str, str] | None = None, sudo: str | None = None,
                 url: str = FORGEJO_URL):
        self.url = url.rstrip("/")
        self.token = token
        self.basic = basic
        self.sudo = sudo

    def as_user(self, login: str) -> "Client":
        """Admin impersonation (Sudo header) — used only by tests/e2e for fictional students."""
        return Client(token=self.token, sudo=login, url=self.url)

    def _headers(self) -> dict:
        h = {"Accept": "application/json"}
        if self.token:
            h["Authorization"] = f"token {self.token}"
        elif self.basic:
            raw = f"{self.basic[0]}:{self.basic[1]}".encode()
            h["Authorization"] = "Basic " + base64.b64encode(raw).decode()
        if self.sudo:
            h["Sudo"] = self.sudo
        return h

    def call(self, method: str, path: str, body=None, query: dict | None = None, raw: bool = False,
             ok=(200, 201, 202, 204)):
        url = f"{self.url}/api/v1{path}"
        if query:
            url += "?" + urllib.parse.urlencode(query)
        data = None
        headers = self._headers()
        if body is not None:
            data = json.dumps(body).encode()
            headers["Content-Type"] = "application/json"
        req = urllib.request.Request(url, data=data, method=method, headers=headers)
        try:
            with urllib.request.urlopen(req, timeout=60) as r:
                payload = r.read()
                status = r.status
        except urllib.error.HTTPError as e:
            payload = e.read()
            status = e.code
        if status not in ok:
            raise ApiError(status, method, path, payload.decode("utf-8", "replace"))
        if raw:
            return payload.decode("utf-8", "replace")
        if not payload:
            return None
        try:
            return json.loads(payload)
        except json.JSONDecodeError:
            return payload.decode("utf-8", "replace")

    def get(self, path, **kw):
        return self.call("GET", path, **kw)

    def post(self, path, body=None, **kw):
        return self.call("POST", path, body=body, **kw)

    def patch(self, path, body=None, **kw):
        return self.call("PATCH", path, body=body, **kw)

    def put(self, path, body=None, **kw):
        return self.call("PUT", path, body=body, **kw)

    def delete(self, path, **kw):
        return self.call("DELETE", path, **kw)

    def exists(self, path: str) -> bool:
        try:
            self.get(path)
            return True
        except ApiError as e:
            if e.status == 404:
                return False
            raise


def admin() -> Client:
    tok = read_secret("forgejo_admin_token")
    if not tok:
        raise SystemExit("forgejo_admin_token missing: run tools/forgejo/provision.py first")
    return Client(token=tok)
