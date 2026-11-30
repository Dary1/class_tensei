#!/usr/bin/env python3
"""PR-page screenshots for the dashboard (REQ-0009 forgejo-e2e). Headless Chromium via Playwright, logged in as the
teacher of the localhost-only Forgejo (test instance on 127.0.0.1). Browsers live under ~/class_tensei_state/cache.

Usage: screenshots.py --report /tmp/ct_e2e/forgejo-e2e.json --out DIR
"""
from __future__ import annotations

import argparse
import json
import os
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import fj  # noqa: E402

os.environ.setdefault("PLAYWRIGHT_BROWSERS_PATH",
                      str(Path.home() / "class_tensei_state" / "cache" / "ms-playwright"))
from playwright.sync_api import sync_playwright  # noqa: E402

BASE = fj.FORGEJO_URL


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--report", required=True)
    ap.add_argument("--out", required=True)
    a = ap.parse_args()
    rep = json.loads(Path(a.report).read_text(encoding="utf-8"))
    out = Path(a.out)
    out.mkdir(parents=True, exist_ok=True)
    repo = rep["repo"]
    prs = {p["name"]: p for p in rep["prs"]}
    shots = [("forgejo-pr-list.png", f"/{repo}/pulls?state=all", None)]
    for name, fname in [("bad-card-digit", "forgejo-pr-bad-card.png"), ("bad-foreign-folder", "forgejo-pr-bad-ownership.png"),
                        ("bad-tests-no-cast", "forgejo-pr-bad-tests.png"), ("good-tune-shield", "forgejo-pr-good-merged.png"),
                        ("bad-stat-budget", "forgejo-pr-bad-build.png")]:
        if name in prs:
            shots.append((fname, f"/{repo}/pulls/{prs[name]['number']}", None))
    shots.append(("forgejo-actions.png", f"/{repo}/actions", None))
    pw_file = fj.SECRETS / "forgejo_teacher_password"
    with sync_playwright() as p:
        b = p.chromium.launch(args=["--no-sandbox"])
        ctx = b.new_context(viewport={"width": 1280, "height": 900}, locale="ja-JP", device_scale_factor=1)
        page = ctx.new_page()
        page.goto(f"{BASE}/user/login?lang=ja-JP")
        page.fill("#user_name", "teacher")
        page.fill("#password", pw_file.read_text().strip())
        page.click("form.ui.form button.ui.primary.button")
        page.wait_for_load_state("load"); page.wait_for_timeout(800)
        made = []
        for fname, path, _ in shots:
            page.goto(BASE + path)
            page.wait_for_load_state("load"); page.wait_for_timeout(800)
            page.screenshot(path=str(out / fname), full_page=True)
            made.append(fname)
        b.close()
    print("\n".join(made))
    return 0


if __name__ == "__main__":
    sys.exit(main())
