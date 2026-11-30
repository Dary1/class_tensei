"""HTTP clients for the semester simulation (REQ-0012): student web, teacher admin, sim-token admin API, cabinet REST.
Stdlib only. Every action goes through the same pages/endpoints a real student or teacher uses."""
from __future__ import annotations

import html
import http.cookiejar
import json
import re
import time
import urllib.error
import urllib.parse
import urllib.request

AF_RE = re.compile(r'name="__RequestVerificationToken"[^>]*value="([^"]+)"')


class HttpError(Exception):
    def __init__(self, status: int, url: str, body: str):
        super().__init__(f"HTTP {status} {url}: {body[:300]}")
        self.status, self.url, self.body = status, url, body


class Http:
    def __init__(self, base: str, bearer: str | None = None):
        self.base = base.rstrip("/")
        self.bearer = bearer
        self.jar = http.cookiejar.CookieJar()
        self.op = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(self.jar), _NoRedirect())
        self.af: str | None = None

    def req(self, method: str, path: str, data: bytes | None = None, headers: dict | None = None,
            timeout: float = 90, ok=(200,)) -> tuple[int, str, dict]:
        url = path if path.startswith("http") else self.base + path
        h = dict(headers or {})
        if self.bearer:
            h["Authorization"] = "Bearer " + self.bearer
        r = urllib.request.Request(url, data=data, method=method, headers=h)
        try:
            with self.op.open(r, timeout=timeout) as resp:
                body = resp.read().decode("utf-8", "replace")
                st, hdr = resp.status, dict(resp.headers)
        except urllib.error.HTTPError as e:
            body = e.read().decode("utf-8", "replace")
            st, hdr = e.code, dict(e.headers or {})
        if ok is not None and st not in ok:
            raise HttpError(st, url, body)
        return st, body, hdr

    def get(self, path: str, ok=(200,)) -> str:
        return self.req("GET", path, ok=ok)[1]

    def page_af(self, path: str) -> str:
        """GET a page and remember its antiforgery token (forms + the JSON APIs' header)."""
        body = self.get(path)
        m = AF_RE.search(body)
        if m:
            self.af = html.unescape(m.group(1))
        return body

    def post_form(self, path: str, fields: dict | list, page: str | None = None, ok=(200, 302)) -> tuple[int, str, dict]:
        if page is not None or self.af is None:
            self.page_af(page or path.split("?")[0])
        items = list(fields.items()) if isinstance(fields, dict) else list(fields)
        items.append(("__RequestVerificationToken", self.af or ""))
        data = urllib.parse.urlencode(items).encode()
        return self.req("POST", path, data, {"Content-Type": "application/x-www-form-urlencoded"}, ok=ok)

    def post_json(self, path: str, obj, ok=(200,), af: bool = False, timeout: float = 90) -> tuple[int, dict]:
        h = {"Content-Type": "application/json"}
        if af:
            h["RequestVerificationToken"] = self.af or ""
        st, body, _ = self.req("POST", path, json.dumps(obj).encode(), h, ok=ok, timeout=timeout)
        try:
            return st, json.loads(body) if body else {}
        except json.JSONDecodeError:
            return st, {"_raw": body[:500]}

    def get_json(self, path: str, ok=(200,)):
        return json.loads(self.get(path, ok=ok))


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *a, **k):
        return None


class Student(Http):
    def __init__(self, base: str, sid: str, code: str):
        super().__init__(base)
        self.sid, self.code = sid, code

    def login(self) -> None:
        st, body, hdr = self.post_form("/login", {"code": self.code}, page="/login")
        if st != 302:
            raise RuntimeError(f"login failed for {self.sid}: {st}")
        self.page_af("/vote")

    def buy(self, item_author: str) -> tuple[bool, str]:
        st, body, hdr = self.post_form(f"/shop?handler=Buy&itemId={urllib.parse.quote(item_author)}", {}, page="/shop", ok=(200, 302))
        return st in (200, 302), _flash(body)

    def equip(self, slot: int, item_author: str | None) -> tuple[bool, str]:
        st, body, _ = self.post_form("/equip?handler=Set", {"slot": slot, "itemId": item_author or ""}, page="/equip", ok=(200, 302))
        return st in (200, 302), _flash(body)

    def vote_state(self) -> dict:
        return self.get_json("/api/vote/state")

    def vote(self, item_id: int, level: int = 0, approve: bool | None = None) -> tuple[int, dict]:
        body = {"level": level}
        if approve is not None:
            body["approve"] = approve
        return self.post_json(f"/api/vote/{item_id}", body, ok=(200, 409), af=True)

    def calibrate(self, session_id: int, measure: str, anchor: str, level: int) -> tuple[int, dict]:
        return self.post_json("/api/vote/calibration", {"session_id": session_id, "measure": measure, "anchor": anchor,
                                                        "level": level}, ok=(200, 409), af=True)


def _flash(body: str) -> str:
    m = re.search(r'class="(?:flash|msg|alert)[^"]*"[^>]*>(.*?)<', body, re.S)
    return html.unescape(m.group(1)).strip() if m else ""


class Teacher(Http):
    """Teacher: browser forms with the admin cookie, plus the dev-only sim bearer token for the JSON admin API."""

    def __init__(self, base: str, password: str, sim_token: str):
        super().__init__(base)
        self.api = Http(base, bearer=sim_token)
        self.password = password

    def login(self) -> None:
        if self.req("GET", "/admin/login", ok=None)[0] == 302:
            return                                   # the teacher cookie is still valid (e.g. after a server restart)
        st, _, _ = self.post_form("/admin/login", {"password": self.password}, page="/admin/login")
        if st != 302:
            raise RuntimeError(f"teacher login failed: {st}")

    def save_student(self, s: dict, seat: tuple[str, float, float]) -> None:
        f = [("id", s["id"]), ("nickname", s["nickname"]), ("reading", s.get("kana", "")), ("markerId", s["marker"]),
             ("seatLabel", seat[0]), ("seatX", seat[1]), ("seatY", seat[2])]
        if s.get("name_public", True):
            f.append(("namePublic", "true"))
        if s.get("avatar_ok", True):
            f.append(("avatarConsent", "true"))
        st, body, _ = self.post_form("/admin/students?handler=Save", f, page="/admin/students")
        if st not in (200, 302):
            raise RuntimeError(f"student save failed {s['id']}: {st}")

    def regen_all_codes(self) -> dict[str, str]:
        st, body, hdr = self.post_form("/admin/students?handler=RegenAll", {}, page="/admin/students")
        loc = hdr.get("Location") or hdr.get("location")
        page = self.get(loc)
        codes = {}
        for m in re.finditer(r'<small class="muted">\(([a-z][a-z0-9_]*)\)</small></div>\s*<div class="code">([^<]+)</div>', page):
            codes[m.group(1)] = html.unescape(m.group(2)).strip()
        return codes

    def schedule(self, holidays: list[str]) -> None:
        f = [("scanTime", "12:00:00"), ("catchupUntil", "15:00:00"), ("scanDurationS", "5"), ("retryIntervalS", "60"),
             ("retryWindowMin", "15"), ("weeklyAnnounceWeekday", "5"), ("holidays", "\n".join(holidays)),
             ("previewEnabled", "true"), ("previewCooldownS", "120"), ("previewBlackoutMin", "15")]
        f += [("schoolDays", str(i)) for i in range(1, 6)]
        self.post_form("/admin/schedule", f, page="/admin/schedule")

    # --- JSON admin API (sim token, dev only) ---
    def call(self, method: str, path: str, body=None, ok=(200,), timeout: float = 120):
        if method == "GET":
            return self.api.get_json(path, ok=ok)
        return self.api.post_json(path, body if body is not None else {}, ok=ok, timeout=timeout)[1]

    def clock(self, **kw) -> str:
        return self.call("POST", "/api/admin/clock", kw)["now"]

    def game(self, action: str, ok=(200,)) -> str:
        return self.call("POST", f"/api/admin/game/{action}", ok=ok, timeout=300).get("message", "")

    def state(self) -> dict:
        return self.call("GET", "/api/admin/state")

    def ingest(self) -> dict:
        return self.call("POST", "/api/admin/ingest", timeout=600)

    def capture(self, name: str) -> dict | None:
        try:
            return self.api.post_json("/api/admin/cabinet/autotest", {"type": "autotest_capture", "data": {"name": name}},
                                      ok=(200,), timeout=60)[1]
        except (HttpError, OSError):
            return None

    def autostate(self) -> dict:
        try:
            return self.api.post_json("/api/admin/cabinet/autotest", {"type": "autotest_state", "data": {}}, ok=(200,), timeout=40)[1]
        except (HttpError, OSError):
            return {}


def wait_until(pred, timeout: float, every: float = 1.0, what: str = "condition"):
    t0 = time.time()
    while time.time() - t0 < timeout:
        v = pred()
        if v:
            return v
        time.sleep(every)
    raise TimeoutError(f"timeout waiting for {what}")
