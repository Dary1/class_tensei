#!/usr/bin/env python3
"""Render the class_tensei progress dashboard as a static site.

Sources (read-only):
  - REQ board, docs/coverage.yaml and git log, all from the `main` ref of the repo
    (git plumbing; the working tree is never read, so uncommitted files never show)
  - <data>/events.jsonl, <data>/tests/*.json (+ tests/history/*.jsonl), <data>/usage.json
Output: <site>/index.html, style.css, app.js, version.json, robots.txt, artifacts -> <data>/artifacts

Every section is rendered independently: a broken input shows an error box in that section
instead of taking the page down. Python >= 3.9, PyYAML optional (coverage falls back to a
built-in reader for the simple format used in docs/coverage.yaml).
"""
import argparse
import hashlib
import html
import json
import os
import re
import shutil
import subprocess
import sys
import traceback
from collections import OrderedDict, defaultdict
from datetime import datetime, timezone, timedelta
from urllib.parse import quote

JST = timezone(timedelta(hours=9), "JST")
HERE = os.path.dirname(os.path.abspath(__file__))

STATES = [("todo", "未着手"), ("doing", "進行中"), ("done", "完了")]
KINDS = OrderedDict([
    ("start", "開始"), ("progress", "進捗"), ("decision", "決定"), ("test", "テスト"),
    ("fix", "修正"), ("merge", "マージ"), ("blocked", "要確認"), ("done", "完了"),
])
COV_STATUS = OrderedDict([
    ("not_started", "未着手"), ("in_progress", "進行中"), ("done", "完了"),
    ("simulated_only", "シミュレーションのみ"), ("needs_hardware", "実機待ち"), ("needs_user_action", "ユーザーの作業待ち"),
])
CHAPTERS = {"1": "プロジェクト全体", "2": "授業進行", "3": "ゲーム仕様",
            "4": "ソフトウェアシステム全体", "5": "ハードウェアシステム全体"}
TRACK_LABELS = {"infra": "インフラ", "core": "コア", "server": "サーバー", "vision": "マーカー認識",
                "unity": "Unity表示", "content": "コンテンツ", "design": "設計", "hardware": "ハードウェア",
                "gates": "PRゲート", "docs": "ドキュメント", "lesson": "授業進行", "e2e": "通し試験"}
USAGE_LIMIT = 93

esc = html.escape


# ---------------------------------------------------------------- helpers

def parse_ts(s):
    if not s:
        return None
    try:
        s = str(s).strip().replace("Z", "+00:00")
        d = datetime.fromisoformat(s)
        if d.tzinfo is None:
            d = d.replace(tzinfo=timezone.utc)
        return d
    except ValueError:
        return None


def fmt_ts(d, with_date=True):
    if d is None:
        return "—"
    j = d.astimezone(JST)
    return j.strftime("%m/%d %H:%M") if with_date else j.strftime("%H:%M")


def ts_span(d):
    """A time element the client turns into 'n分前' (absolute JST as fallback text)."""
    if d is None:
        return "<span class=muted>—</span>"
    iso = d.astimezone(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    return '<time class=rel datetime="%s" title="%s">%s</time>' % (
        iso, esc(d.astimezone(JST).strftime("%Y-%m-%d %H:%M JST")), esc(fmt_ts(d)))


def inline_md(s):
    s = esc(s)
    s = re.sub(r"`([^`]+)`", r"<code>\1</code>", s)
    s = re.sub(r"\*\*([^*]+)\*\*", r"<b>\1</b>", s)
    return s


def mini_md(text, max_lines=None):
    """Tiny markdown: paragraphs, '-'/'*'/'1.' lists, `code`, **bold**, ### headings, | pipe | tables |."""
    lines = text.strip("\n").splitlines()
    if max_lines and len(lines) > max_lines:
        lines = lines[:max_lines] + ["…"]
    out, in_list, para = [], False, []
    in_table = False

    def flush_para():
        if para:
            out.append("<p>%s</p>" % "<br>".join(inline_md(x) for x in para))
            para.clear()

    for ln in lines:
        if ln.lstrip().startswith("|"):
            flush_para()
            if in_list:
                out.append("</ul>")
                in_list = False
            cells = [c.strip() for c in ln.strip().strip("|").split("|")]
            if all(re.fullmatch(r":?-{2,}:?", c) for c in cells if c):
                continue
            tag = "td" if in_table else "th"
            if not in_table:
                out.append("<div class=tblwrap><table class=mdtable>")
                in_table = True
            out.append("<tr>%s</tr>" % "".join("<%s>%s</%s>" % (tag, inline_md(c), tag) for c in cells))
            continue
        if in_table:
            out.append("</table></div>")
            in_table = False
        m = re.match(r"^\s*(?:[-*]|\d+\.)\s+(.*)$", ln)
        if m:
            flush_para()
            if not in_list:
                out.append("<ul>")
                in_list = True
            out.append("<li>%s</li>" % inline_md(m.group(1)))
            continue
        if in_list and ln.startswith("  ") and ln.strip():
            out[-1] = out[-1][:-5] + " " + inline_md(ln.strip()) + "</li>"
            continue
        if in_list:
            out.append("</ul>")
            in_list = False
        if not ln.strip():
            flush_para()
        elif ln.startswith("#"):
            flush_para()
            out.append("<h5>%s</h5>" % inline_md(ln.lstrip("#").strip()))
        else:
            para.append(ln.strip())
    flush_para()
    if in_list:
        out.append("</ul>")
    if in_table:
        out.append("</table></div>")
    return "\n".join(out)


def section_box(sid, title, body, extra_cls=""):
    return '<section id="%s" class="card %s"><h2>%s</h2>\n%s\n</section>\n' % (sid, extra_cls, esc(title), body)


def error_box(what, exc):
    sys.stderr.write("gen: %s failed:\n%s\n" % (what, traceback.format_exc()))
    return '<div class=errbox>%s の表示中にエラーが発生しました（%s）。</div>' % (esc(what), esc(type(exc).__name__))


def pct_bar(pct, cls=""):
    pct = max(0.0, min(100.0, pct))
    return '<div class="bar %s"><span style="width:%.1f%%"></span></div>' % (cls, pct)


# ---------------------------------------------------------------- git

class Git:
    def __init__(self, repo, ref):
        self.repo, self.ref = repo, ref

    def run(self, *args, input_text=None):
        return subprocess.run(["git", "-C", self.repo, *args], capture_output=True, text=True,
                              check=True, input=input_text, encoding="utf-8", errors="replace").stdout

    def ls(self, path):
        return [x for x in self.run("ls-tree", "-r", "--name-only", self.ref, "--", path).splitlines() if x]

    def show_many(self, paths):
        """Read many blobs in one `git cat-file --batch` call -> {path: text}."""
        if not paths:
            return {}
        proc = subprocess.run(["git", "-C", self.repo, "cat-file", "--batch"],
                              input="".join("%s:%s\n" % (self.ref, p) for p in paths).encode(),
                              capture_output=True, check=True)
        data, out, pos = proc.stdout, {}, 0
        for p in paths:
            nl = data.index(b"\n", pos)
            header = data[pos:nl].decode()
            pos = nl + 1
            if header.endswith("missing"):
                continue
            size = int(header.split()[2])
            out[p] = data[pos:pos + size].decode("utf-8", "replace")
            pos += size + 1
        return out

    def show(self, path):
        return self.show_many([path]).get(path)


# ---------------------------------------------------------------- inputs

def load_reqs(git):
    files = git.ls("docs/REQ/")
    pat = re.compile(r"^docs/REQ/(todo|doing|done)/((REQ-(\d{4}))-([^/]+))\.md$")
    picked = [(f, pat.match(f)) for f in files]
    picked = [(f, m) for f, m in picked if m]
    texts = git.show_many([f for f, _ in picked])
    reqs = []
    for f, m in picked:
        t = texts.get(f, "")
        title_m = re.search(r"^#\s+(.+)$", t, re.M)
        track_m = re.search(r"^[-*]?[ \t]*Track:[ \t]*(\S[^\n]*?)[ \t]*$", t, re.M)
        sections = {}
        for sm in re.finditer(r"^##\s+(.+?)\s*\n(.*?)(?=^##\s|\Z)", t, re.M | re.S):
            sections[sm.group(1).strip().lower()] = sm.group(2).strip()
        reqs.append({
            "state": m.group(1), "id": m.group(3), "num": int(m.group(4)), "slug": m.group(5),
            "title": (title_m.group(1).strip() if title_m else m.group(2)),
            "track": (track_m.group(1).strip().lower() if track_m else ""),
            "goal": sections.get("goal", ""), "outcome": sections.get("outcome", ""),
            "verification": sections.get("verification", ""),
        })
    reqs.sort(key=lambda r: r["num"])
    return reqs


def load_events(data):
    p = os.path.join(data, "events.jsonl")
    evs = []
    if not os.path.exists(p):
        return evs
    with open(p, encoding="utf-8", errors="replace") as f:
        for i, ln in enumerate(f):
            ln = ln.strip()
            if not ln:
                continue
            try:
                e = json.loads(ln)
            except ValueError:
                continue
            if not isinstance(e, dict):
                continue
            e["_ts"] = parse_ts(e.get("ts")) or datetime(1970, 1, 1, tzinfo=timezone.utc)
            e["_i"] = i
            e["kind"] = str(e.get("kind", "progress"))
            e["req"] = str(e.get("req", ""))
            e["agent"] = str(e.get("agent", ""))
            e["msg"] = str(e.get("msg", ""))
            evs.append(e)
    evs.sort(key=lambda e: (e["_ts"], e["_i"]))
    return evs


def load_json(path):
    try:
        with open(path, encoding="utf-8") as f:
            return json.load(f)
    except (OSError, ValueError):
        return None


def load_tests(data):
    tdir = os.path.join(data, "tests")
    out = []
    if not os.path.isdir(tdir):
        return out
    for name in sorted(os.listdir(tdir)):
        if not name.endswith(".json"):
            continue
        rec = load_json(os.path.join(tdir, name))
        if not isinstance(rec, dict):
            continue
        rec.setdefault("suite", name[:-5])
        hist = []
        hp = os.path.join(tdir, "history", rec["suite"] + ".jsonl")
        if os.path.exists(hp):
            with open(hp, encoding="utf-8", errors="replace") as f:
                for ln in f:
                    try:
                        hist.append(json.loads(ln))
                    except ValueError:
                        pass
        rec["_hist"] = hist[-30:]
        out.append(rec)
    return out


def simple_yaml_sections(text):
    """Fallback reader for docs/coverage.yaml when PyYAML is missing (list of flat mappings)."""
    secs, cur = [], None
    for ln in text.splitlines():
        s = ln.split(" #", 1)[0].rstrip() if not ln.lstrip().startswith("#") else ""
        if not s.strip():
            continue
        m = re.match(r"^\s*-\s+(\w+):\s*(.*)$", s)
        if m:
            cur = {}
            secs.append(cur)
            k, v = m.group(1), m.group(2)
        else:
            m = re.match(r"^\s+(\w+):\s*(.*)$", s)
            if not m or cur is None:
                continue
            k, v = m.group(1), m.group(2)
        v = v.strip()
        if v.startswith("[") and v.endswith("]"):
            cur[k] = [x.strip().strip("'\"") for x in v[1:-1].split(",") if x.strip()]
        else:
            cur[k] = v.strip("'\"")
    return {"sections": secs}


def load_coverage(git):
    text = git.show("docs/coverage.yaml")
    if text is None:
        return None
    try:
        import yaml  # noqa
        doc = yaml.safe_load(text)
    except ImportError:
        doc = simple_yaml_sections(text)
    return doc


# ---------------------------------------------------------------- sections

def render_header(usage, reqs, gen_time):
    state, state_cls = "不明", "st-unknown"
    if isinstance(usage, dict):
        st = usage.get("state")
        if st not in ("running", "paused"):
            st = "paused" if max(int(usage.get("five_hour", 0) or 0),
                                 int(usage.get("weekly_all", 0) or 0)) >= USAGE_LIMIT else "running"
        state, state_cls = ("稼働中", "st-run") if st == "running" else ("一時停止中（使用量の上限待ち）", "st-pause")
    n = len(reqs)
    done = sum(1 for r in reqs if r["state"] == "done")
    doing = sum(1 for r in reqs if r["state"] == "doing")
    pct = 100.0 * done / n if n else 0.0
    return """<header class=top>
<div class=titlebox><h1>クラス転移タワーディフェンス <small>開発ダッシュボード</small></h1>
<div class=meta><span class="badge %s">%s</span> <span class=muted>最終生成 {gen}</span>
<button id=themebtn type=button class=ghost aria-label="表示テーマの切り替え">テーマ</button></div></div>
<div class=overall><div class=overall-num><b>%d</b> / %d REQ 完了 <span class=muted>（進行中 %d）</span></div>%s</div>
</header>
<nav class=toc><a href="#blocked">要確認</a><a href="#progress">進捗</a><a href="#usage">使用量</a><a href="#board">REQ</a><a href="#tests">テスト</a><a href="#timeline">タイムライン</a><a href="#decisions">決定事項</a><a href="#coverage">仕様カバレッジ</a><a href="#commits">コミット</a></nav>
""" % (state_cls, esc(state), done, n, doing, pct_bar(pct, "big"))


def open_blocked(events):
    out = []
    for i, e in enumerate(events):
        if e["kind"] != "blocked":
            continue
        resolved_by = None
        # 「ユーザー待ち：…」 waits on the user, not on the REQ: only an explicit 「解決…」 closes it, never the REQ's
        # `done` (REQ-0017: the API key and VRoid Hub items looked resolved when their REQs finished).
        waits_on_user = e["msg"].startswith("ユーザー待ち")
        for later in events[i + 1:]:
            if later["req"] == e["req"] and ((later["kind"] == "done" and not waits_on_user) or later["msg"].startswith("解決")):
                resolved_by = later
                break
        out.append((e, resolved_by))
    return out


def render_blocked(events):
    items = open_blocked(events)
    open_ = [e for e, r in items if r is None]
    closed = [(e, r) for e, r in items if r is not None]
    if open_:
        body = "<ul class=blocklist>" + "".join(
            "<li><b>%s</b> <span class=muted>%s・%s</span><br>%s</li>" % (
                esc(e["req"]), esc(e["agent"]), ts_span(e["_ts"]), esc(e["msg"])) for e in reversed(open_)) + "</ul>"
    else:
        body = "<p class=ok>現在、ユーザーの確認待ちはありません。</p>"
    if closed:
        body += "<details><summary>解決済み（%d件）</summary><ul class=blocklist>%s</ul></details>" % (
            len(closed), "".join("<li><s>%s %s</s><br><span class=muted>→ %s（%s）</span></li>" % (
                esc(e["req"]), esc(e["msg"]), esc(r["msg"]), ts_span(r["_ts"])) for e, r in reversed(closed)))
    return section_box("blocked", "要確認 / ユーザー待ち" + ("（%d件）" % len(open_) if open_ else ""), body,
                       "alert" if open_ else "")


def track_label(t):
    return TRACK_LABELS.get(t, t) if t else "未分類"


def render_progress(reqs, events):
    tracks = OrderedDict()
    for r in reqs:
        tracks.setdefault(r["track"], []).append(r)
    req_track = {r["id"]: r["track"] for r in reqs}
    last_by_track = {}
    for e in events:
        if e["req"] in req_track:
            last_by_track[req_track[e["req"]]] = e
    last_by_agent = OrderedDict()
    for e in events:
        last_by_agent[e["agent"]] = e
    rows = []
    for t, rs in sorted(tracks.items(), key=lambda kv: (kv[0] == "", kv[0])):
        c = defaultdict(int)
        for r in rs:
            c[r["state"]] += 1
        n = len(rs)
        if c["done"] == n:
            st, cls = "完了", "s-done"
        elif c["doing"]:
            st, cls = "進行中", "s-doing"
        else:
            st, cls = "未着手", "s-todo"
        le = last_by_track.get(t)
        rows.append("<tr><td>%s</td><td><span class='pill %s'>%s</span></td><td class=num>%d/%d</td><td class=wide>%s</td><td class=small>%s</td></tr>" % (
            esc(track_label(t)), cls, st, c["done"], n, pct_bar(100.0 * c["done"] / n),
            (esc(le["msg"]) + " <span class=muted>" + ts_span(le["_ts"]) + "</span>") if le else "<span class=muted>—</span>"))
    if not rows:
        body = "<p class=muted>REQはまだありません。</p>"
    else:
        body = "<div class=tablewrap><table class=tracks><thead><tr><th>トラック</th><th>状態</th><th>完了</th><th>進捗</th><th>最新の動き</th></tr></thead><tbody>%s</tbody></table></div>" % "".join(rows)
    if last_by_agent:
        body += "<h3>担当ごとの最新の動き</h3><ul class=agents>%s</ul>" % "".join(
            "<li><b>%s</b> <span class='kind k-%s'>%s</span> %s <span class=muted>%s %s</span></li>" % (
                esc(a), esc(e["kind"]), esc(KINDS.get(e["kind"], e["kind"])), esc(e["msg"]), esc(e["req"]), ts_span(e["_ts"]))
            for a, e in sorted(last_by_agent.items(), key=lambda kv: kv[1]["_ts"], reverse=True))
    return section_box("progress", "全体の進捗（トラック別）", body)


def render_usage(usage):
    if not isinstance(usage, dict):
        return section_box("usage", "使用量", "<p class=muted>まだ記録がありません。</p>")
    rows = []
    for key, label in (("five_hour", "5時間枠"), ("weekly_all", "週間（全モデル）"), ("weekly_fable", "週間（Fable）")):
        try:
            v = float(usage.get(key, 0) or 0)
        except (TypeError, ValueError):
            v = 0.0
        cls = "g-ok" if v < 70 else ("g-warn" if v < USAGE_LIMIT else "g-stop")
        rows.append("<div class=gauge><div class=glabel>%s <b>%d%%</b></div>%s</div>" % (esc(label), v, pct_bar(v, cls)))
    body = "<div class=gauges>%s</div><p class='muted small'>%d%% に達すると作業を一時停止し、リセット後に再開します。記録 %s</p>" % (
        "".join(rows), USAGE_LIMIT, ts_span(parse_ts(usage.get("ts"))))
    return section_box("usage", "使用量", body)


def render_board(reqs, events):
    last_ev = {}
    for e in events:
        last_ev[e["req"]] = e
    cols = []
    for st, label in STATES:
        rs = [r for r in reqs if r["state"] == st]
        if st == "done":
            rs = list(reversed(rs))
        cards = []
        for r in rs:
            le = last_ev.get(r["id"])
            details = ""
            if r["goal"]:
                details += "<h4>目的</h4>" + mini_md(r["goal"], 20)
            if st == "done" and r["outcome"]:
                details += "<h4>結果</h4>" + mini_md(r["outcome"], 30)
            cards.append("""<details class="req s-%s"><summary><span class=rid>%s</span> %s<span class=rtrack>%s</span>%s</summary><div class=reqbody>%s</div></details>""" % (
                st, esc(r["id"]), esc(re.sub(r"^REQ-\d{4}\s*[—–-]\s*", "", r["title"])), esc(track_label(r["track"])),
                ("<span class=rlast>%s %s</span>" % (esc(le["msg"]), ts_span(le["_ts"]))) if le else "",
                details or "<p class=muted>（目的は未記入）</p>"))
        cols.append("<div class=col><h3>%s <span class=count>%d</span></h3>%s</div>" % (
            label, len(rs), "".join(cards) or "<p class=muted>なし</p>"))
    return section_box("board", "REQボード（main）", "<div class=board>%s</div>" % "".join(cols))


def sparkline(hist):
    if len(hist) < 2:
        return ""
    w, h, n = 120, 24, len(hist)
    bw = w / n
    bars = []
    for i, x in enumerate(hist):
        p, f = int(x.get("passed", 0) or 0), int(x.get("failed", 0) or 0)
        tot = p + f
        ratio = p / tot if tot else 0
        bh = max(2, ratio * (h - 2))
        bars.append('<rect x="%.1f" y="%.1f" width="%.1f" height="%.1f" class="%s"/>' % (
            i * bw + 0.5, h - bh, max(1, bw - 1), bh, "sp-ok" if f == 0 and tot else "sp-ng"))
    return '<svg class=spark viewBox="0 0 %d %d" width="%d" height="%d" role="img" aria-label="直近%d回の結果">%s</svg>' % (
        w, h, w, h, n, "".join(bars))


def metrics_html(t):
    """Performance metrics of a run with their range over the shown history (a trend, not a verdict; REQ-0029)."""
    cur = t.get("metrics") or {}
    if not isinstance(cur, dict) or not cur:
        return ""
    parts = []
    for k, v in sorted(cur.items()):
        seen = [float(h["metrics"][k]) for h in t.get("_hist", [])
                if isinstance(h.get("metrics"), dict) and isinstance(h["metrics"].get(k), (int, float))]
        rng = "（直近%d回 %s〜%s）" % (len(seen), "%g" % min(seen), "%g" % max(seen)) if len(seen) >= 2 else ""
        parts.append("<code>%s</code> %s%s" % (esc(k), esc("%g" % v), esc(rng)))
    return "<div class=small>%s</div>" % " · ".join(parts)


def artifact_html(data, rel):
    rel = str(rel).lstrip("/")
    if ".." in rel.split("/"):
        return ""
    url = "artifacts/" + quote(rel)
    name = esc(rel.rsplit("/", 1)[-1])
    if not os.path.exists(os.path.join(data, "artifacts", rel)):
        return "<span class=muted>%s（ファイルなし）</span>" % name
    ext = rel.rsplit(".", 1)[-1].lower() if "." in rel else ""
    if ext in ("png", "jpg", "jpeg", "gif", "webp", "svg"):
        return '<a class=thumb href="%s" target=_blank rel=noopener><img src="%s" alt="%s" loading=lazy></a>' % (url, url, name)
    if ext in ("mp4", "webm"):
        return '<video class=thumbv src="%s" controls preload=none></video>' % url
    icon = "PDF" if ext == "pdf" else (ext.upper() or "FILE")
    return '<a class=filelink href="%s" target=_blank rel=noopener><span class=ficon>%s</span>%s</a>' % (url, esc(icon), name)


def render_tests(tests, data):
    if not tests:
        return section_box("tests", "テスト結果", "<p class=muted>まだテスト結果はありません。</p>")
    rows = []
    tests = sorted(tests, key=lambda t: (int(t.get("failed", 0) or 0) == 0, t.get("suite", "")))
    for t in tests:
        p, f, s = (int(t.get(k, 0) or 0) for k in ("passed", "failed", "skipped"))
        ok = f == 0 and p > 0
        verdict = "<span class='pill %s'>%s</span>" % ("s-done" if ok else "s-ng", "成功" if ok else ("失敗" if f else "未実行"))
        arts = t.get("artifacts") or []
        arts_html = "<div class=arts>%s</div>" % "".join(artifact_html(data, a) for a in arts) if arts else ""
        rows.append("""<tr><td><b>%s</b><div class=small>%s</div>%s%s</td><td>%s</td><td class=num>%d</td><td class="num %s">%d</td><td class=num>%d</td><td class=num>%s</td><td>%s</td><td class=small>%s<br><code>%s</code></td></tr>""" % (
            esc(t.get("suite", "?")), esc(t.get("summary", "")), metrics_html(t), arts_html, verdict, p, "ng" if f else "", f, s,
            esc("%.0f秒" % float(t.get("duration_s", 0) or 0)), sparkline(t.get("_hist", [])),
            ts_span(parse_ts(t.get("ts"))), esc(str(t.get("commit", ""))[:10])))
    body = """<div class=tablewrap><table class=tests><thead><tr><th>スイート</th><th>判定</th><th>成功</th><th>失敗</th><th>スキップ</th><th>時間</th><th>履歴</th><th>実行</th></tr></thead><tbody>%s</tbody></table></div>""" % "".join(rows)
    return section_box("tests", "テスト結果", body)


def render_timeline(events, limit=400):
    if not events:
        return section_box("timeline", "タイムライン", "<p class=muted>まだ記録がありません。</p>")
    recent = list(reversed(events))[:limit]
    reqs = sorted({e["req"] for e in recent if e["req"]})
    chips = "".join("<label class=chip><input type=checkbox class=kf value='%s' checked> %s</label>" % (k, v) for k, v in KINDS.items())
    sel = "<select id=reqf aria-label='REQで絞り込み'><option value=''>すべてのREQ</option>%s</select>" % "".join(
        "<option>%s</option>" % esc(r) for r in reqs)
    items, last_day = [], None
    for e in recent:
        day = e["_ts"].astimezone(JST).strftime("%Y-%m-%d (%a)")
        if day != last_day:
            items.append("<li class=day>%s</li>" % esc(day))
            last_day = day
        items.append("<li class=ev data-kind='%s' data-req='%s'><span class=evtime>%s</span><span class='kind k-%s'>%s</span><span class=evreq>%s</span><span class=evagent>%s</span><span class=evmsg>%s</span></li>" % (
            esc(e["kind"]), esc(e["req"]), esc(fmt_ts(e["_ts"], False)), esc(e["kind"]), esc(KINDS.get(e["kind"], e["kind"])),
            esc(e["req"]), esc(e["agent"]), esc(e["msg"])))
    body = "<div class=filters>%s %s</div><ul class=timeline>%s</ul>" % (chips, sel, "".join(items))
    if len(events) > limit:
        body += "<p class='muted small'>最新 %d 件を表示（全 %d 件）。</p>" % (limit, len(events))
    return section_box("timeline", "タイムライン（新しい順）", body)


def render_decisions(events):
    seen, rows = set(), []
    for e in events:
        if e["kind"] != "decision" or e["msg"] in seen:
            continue
        seen.add(e["msg"])
        rows.append("<li><span class=evreq>%s</span> %s <span class=muted>%s</span></li>" % (
            esc(e["req"]), esc(e["msg"]), ts_span(e["_ts"])))
    body = ("<p class='muted small'>「（提案）」はユーザー未承認の決定です。</p><ol class=decisions>%s</ol>" % "".join(rows)) if rows \
        else "<p class=muted>まだ決定事項はありません。</p>"
    return section_box("decisions", "決定事項（%d件）" % len(rows), body)


def render_coverage(cov, reqs):
    if not isinstance(cov, dict) or not isinstance(cov.get("sections"), list):
        return section_box("coverage", "仕様カバレッジ", "<p class=muted>docs/coverage.yaml がまだ main にありません。</p>")
    req_state = {r["id"]: r["state"] for r in reqs}
    secs = [s for s in cov["sections"] if isinstance(s, dict) and s.get("id")]
    counts = defaultdict(int)
    by_ch = OrderedDict()
    for s in secs:
        st = str(s.get("status", "not_started"))
        if st not in COV_STATUS:
            st = "not_started"
        counts[st] += 1
        by_ch.setdefault(str(s["id"]).split(".")[0], []).append((s, st))
    legend = "".join("<span class='cv cv-%s'>%s %d</span>" % (k, v, counts[k]) for k, v in COV_STATUS.items())
    rows = []
    for ch, items in by_ch.items():
        tiles = []
        for s, st in items:
            rq = s.get("reqs") or []
            if isinstance(rq, str):
                rq = [rq]
            rq_html = " ".join("<span class='rq rq-%s'>%s</span>" % (req_state.get(str(x), "none"), esc(str(x))) for x in rq)
            note = str(s.get("note", "") or "")
            tiles.append("<div class='tile cv-%s' title='%s'><div class=tid>%s</div><div class=tname>%s</div><div class=tst>%s</div><div class=treqs>%s</div></div>" % (
                st, esc(note), esc(str(s["id"])), esc(str(s.get("title", ""))), esc(COV_STATUS[st]), rq_html))
        rows.append("<div class=chrow><div class=chname>%s. %s</div><div class=tiles>%s</div></div>" % (
            esc(ch), esc(CHAPTERS.get(ch, "")), "".join(tiles)))
    n = len(secs)
    pct = 100.0 * counts["done"] / n if n else 0
    body = "<div class=legend>%s</div>%s<div class=matrix>%s</div><p class='muted small'>出典: docs/coverage.yaml（main）。完了 %d / %d 節。</p>" % (
        legend, pct_bar(pct), "".join(rows), counts["done"], n)
    return section_box("coverage", "仕様カバレッジ（仕様書の節ごと）", body)


def render_review(git):
    """「レビューの手引き」 for the user: docs/review-ja.md on main (REQ-0012/0013), collapsed by default."""
    text = git.show("docs/review-ja.md")
    if not text:
        return ""
    body = '<details><summary>開く（何を見ればよいか・ログイン情報のファイル名・ユーザーにしかできないこと）</summary>\n%s\n</details>' % mini_md(text)
    return section_box("review", "レビューの手引き", body)


def render_audit(git):
    """「最終監査」 (REQ-0016): docs/audit/final-audit-ja.md on main, next to the review guide, collapsed by default."""
    text = git.show("docs/audit/final-audit-ja.md")
    if not text:
        return ""
    body = '<details><summary>開く（判定・仕様の全文との対応表・指摘・承認が必要な提案・ユーザーにしかできないこと）</summary>\n%s\n</details>' % mini_md(text)
    return section_box("audit", "最終監査（独立監査人）", body)


def render_commits(git, limit=40):
    raw = git.run("log", git.ref, "-n", str(limit), "--format=%h%x1f%cI%x1f%an%x1f%s")
    rows = []
    for ln in raw.splitlines():
        parts = ln.split("\x1f")
        if len(parts) != 4:
            continue
        h, ts, _an, subj = parts
        m = re.match(r"^(\w+):", subj)
        typ = m.group(1) if m else ""
        rows.append("<li><code>%s</code> <span class='ctype c-%s'>%s</span> %s <span class=muted>%s</span></li>" % (
            esc(h), esc(typ), esc(typ or "—"), esc(subj[len(typ) + 1:].strip() if typ else subj), ts_span(parse_ts(ts))))
    return section_box("commits", "main のコミット履歴（最新%d件）" % limit, "<ul class=commits>%s</ul>" % "".join(rows))


# ---------------------------------------------------------------- page

PAGE = """<!doctype html>
<html lang="ja">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<meta name="robots" content="noindex, nofollow, noarchive">
<meta name="color-scheme" content="light dark">
<title>クラス転移 開発ダッシュボード</title>
<link rel="stylesheet" href="style.css?v={asset_v}">
<script src="app.js?v={asset_v}" defer></script>
<noscript><meta http-equiv="refresh" content="60"></noscript>
</head>
<body data-version="{version}">
<main>
{body}
<footer class=muted>このページは30秒ごとに自動で再生成され、変更があれば自動で更新されます。生成 {gen}</footer>
</main>
</body>
</html>
"""


def safe(fn, what, *args):
    try:
        return fn(*args)
    except Exception as exc:  # noqa: BLE001 — one broken input must not take the page down
        return section_box("err-" + what, what, error_box(what, exc))


def atomic_write(path, data, binary=False):
    tmp = path + ".tmp"
    with open(tmp, "wb" if binary else "w", **({} if binary else {"encoding": "utf-8"})) as f:
        f.write(data)
    os.replace(tmp, path)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--repo", default=os.environ.get("CLASS_TENSEI_REPO", os.path.expanduser("~/class_tensei")))
    ap.add_argument("--ref", default="main")
    ap.add_argument("--data", default=os.environ.get("CLASS_TENSEI_DASH_DATA",
                                                     os.path.expanduser("~/class_tensei_state/dashboard/data")))
    ap.add_argument("--site", default=os.path.expanduser("~/class_tensei_state/dashboard/site"))
    a = ap.parse_args()

    os.makedirs(a.site, exist_ok=True)
    os.makedirs(os.path.join(a.data, "artifacts"), exist_ok=True)
    git = Git(a.repo, a.ref)
    gen_time = datetime.now(timezone.utc)

    def try_load(fn, *args, default=None):
        try:
            return fn(*args)
        except Exception:  # noqa: BLE001
            sys.stderr.write(traceback.format_exc())
            return default

    reqs = try_load(load_reqs, git, default=[])
    events = try_load(load_events, a.data, default=[])
    tests = try_load(load_tests, a.data, default=[])
    usage = load_json(os.path.join(a.data, "usage.json"))
    cov = try_load(load_coverage, git)
    # REQs without a `Track:` line fall back to the agent that logged their first event.
    first_agent = {}
    for e in events:
        first_agent.setdefault(e["req"], e["agent"])
    for r in reqs:
        if not r["track"]:
            r["track"] = first_agent.get(r["id"], "").lower()

    parts = [
        safe(render_header, "ヘッダー", usage, reqs, gen_time),
        safe(render_blocked, "要確認", events),
        safe(render_review, "レビューの手引き", git),
        safe(render_audit, "最終監査", git),
        safe(render_progress, "進捗", reqs, events),
        safe(render_usage, "使用量", usage),
        safe(render_board, "REQボード", reqs, events),
        safe(render_tests, "テスト結果", tests, a.data),
        safe(render_timeline, "タイムライン", events),
        safe(render_decisions, "決定事項", events),
        safe(render_coverage, "仕様カバレッジ", cov, reqs),
        safe(render_commits, "コミット履歴", git),
    ]
    body = "\n".join(parts)

    css = open(os.path.join(HERE, "static", "style.css"), encoding="utf-8").read()
    js = open(os.path.join(HERE, "static", "app.js"), encoding="utf-8").read()
    asset_v = hashlib.sha1((css + js).encode()).hexdigest()[:10]
    # The version ignores the generation timestamp, so clients reload only on real changes.
    version = hashlib.sha1((body + asset_v).encode()).hexdigest()[:16]
    page = PAGE.replace("{asset_v}", asset_v).replace("{version}", version).replace("{body}", body) \
               .replace("{gen}", ts_span(gen_time))

    atomic_write(os.path.join(a.site, "style.css"), css)
    atomic_write(os.path.join(a.site, "app.js"), js)
    atomic_write(os.path.join(a.site, "robots.txt"), "User-agent: *\nDisallow: /\n")
    atomic_write(os.path.join(a.site, "index.html"), page)
    atomic_write(os.path.join(a.site, "version.json"), json.dumps({"v": version}) + "\n")
    link = os.path.join(a.site, "artifacts")
    target = os.path.join(a.data, "artifacts")
    if os.path.islink(link):
        if os.readlink(link) != target:
            os.unlink(link)
            os.symlink(target, link)
    elif os.path.exists(link):
        shutil.rmtree(link)
        os.symlink(target, link)
    else:
        os.symlink(target, link)
    return 0


if __name__ == "__main__":
    sys.exit(main())
