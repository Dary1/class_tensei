#!/usr/bin/env python3
"""Gate 2 locally (`tools/gates/run.sh ai-review …`): same pipeline as the service, on a local git range.
Live only if ~/secrets/class_tensei/anthropic_api_key exists; otherwise the gate is skipped with a notice (never fails).
Writes gate-ai-review.json/.md like the other gates."""
from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import reviewer as rv  # noqa: E402


def git(repo: str, *args: str) -> str:
    return subprocess.run(["git", "-C", repo, "-c", "core.quotepath=off", *args], check=True,
                          capture_output=True, text=True).stdout


def main() -> int:
    ap = argparse.ArgumentParser()
    for a in ("--repo", "--base", "--head", "--author", "--out"):
        ap.add_argument(a, required=True)
    ap.add_argument("--key-file", default=str(Path.home() / "secrets" / "class_tensei" / "anthropic_api_key"))
    a = ap.parse_args()
    cfg = rv.load_config()
    out = Path(a.out)
    out.mkdir(parents=True, exist_ok=True)
    key = rv.read_key(os.environ.get("ANTHROPIC_KEY_FILE", a.key_file))
    report = {"gate": "ai-review", "ok": True, "skipped": False, "errors": [], "warnings": [], "notes_ja": []}
    if not key:
        report["skipped"] = True
        report["notes_ja"].append(rv.NOT_CONFIGURED)
        md = "### ゲート2 AIによる一次レビュー — ⏭️ スキップ\n- " + rv.NOT_CONFIGURED + "\n"
    else:
        mb = git(a.repo, "merge-base", a.base, a.head).strip()
        prefix = f"content/students/{a.author}/"
        files = {}
        for path in git(a.repo, "ls-tree", "-r", "--name-only", a.head, "--", prefix).splitlines():
            if path.endswith((".yaml", ".lua", ".md")):
                files[path] = git(a.repo, "show", f"{a.head}:{path}")
        gates = {}
        for g in ("ownership", "build", "card", "tests"):
            f = out / f"gate-{g}.json"
            if f.exists():
                gates[g] = json.loads(f.read_text(encoding="utf-8"))
        msg = git(a.repo, "log", "-1", "--format=%s%n%n%b", a.head)
        title, _, body = msg.partition("\n\n")
        pr = rv.PrInput(author=a.author, title=title, body=body, diff=git(a.repo, "diff", mb, a.head),
                        files=files, gate_reports=gates)
        res = rv.review(pr, rv.AnthropicTransport(key, cfg), cfg)
        report["points"] = res["points"]
        md = res["comment"] + "\n"
    (out / "gate-ai-review.json").write_text(json.dumps(report, ensure_ascii=False, indent=1) + "\n", encoding="utf-8")
    (out / "gate-ai-review.md").write_text(md, encoding="utf-8")
    print(md)
    return 0


if __name__ == "__main__":
    sys.exit(main())
