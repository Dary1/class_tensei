#!/usr/bin/env python3
"""Render the policy-eval JSON (run_eval.py --out) as a small Japanese HTML page for the dashboard."""
import html
import json
import sys
from pathlib import Path

rep = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))
rows = []
for c in rep["cases"]:
    rows.append(
        f"<tr><td>{html.escape(c['case'])}</td><td>{'✅' if c['ok'] else '❌'}</td><td>{c['kept']}</td>"
        f"<td>{c['dropped']}</td><td>{html.escape('、'.join(c['dropped_reasons']))}</td>"
        f"<td><pre>{html.escape(c['comment'])}</pre></td></tr>")
page = f"""<!doctype html><meta charset="utf-8"><title>AIレビュー方針の評価</title>
<style>body{{font-family:sans-serif;margin:16px}}table{{border-collapse:collapse}}td,th{{border:1px solid #ccc;padding:4px;vertical-align:top;font-size:13px}}
pre{{white-space:pre-wrap;margin:0;max-width:640px}}</style>
<h1>AIレビュー方針の評価（{html.escape(rep['mode'])} / {html.escape(rep['model'])}）</h1>
<p>{rep['n']}件の「よくない生徒PR」に対し、生徒に見える最終コメントを検査。失敗した検査 {rep['failed_assertions']}件、
答えに近い・承認などの項目を除去 {rep['dropped_total']}件、関連する指摘 {rep['relevant']}/{rep['n']}件。</p>
<table><tr><th>ケース</th><th>結果</th><th>残した項目</th><th>除去</th><th>除去の理由</th><th>生徒に見えるコメント</th></tr>
{''.join(rows)}</table>"""
Path(sys.argv[2]).write_text(page, encoding="utf-8")
