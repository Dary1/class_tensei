#!/usr/bin/env python3
"""Charts + Japanese HTML for the dashboard from the stage pipeline outputs (REQ-0008). Shows only meta data (validity,
win rates, difficulty) — never maps or enemy composition (production stages stay private, spec 3.9).

  report.py explore EXPLORE.json OUT_DIR
  report.py season  SEASON_DIR EVIDENCE.json OUT_DIR
  report.py class   SEASON_DIR OUT_DIR          (REQ-0015 validator V9)
"""
import json
import sys
from collections import Counter
from pathlib import Path

import matplotlib

matplotlib.use("Agg")
import matplotlib.pyplot as plt  # noqa: E402
from matplotlib import font_manager  # noqa: E402

for f in font_manager.findSystemFonts():
    if "NotoSansCJK" in f or "NotoSerifCJK" in f:
        font_manager.fontManager.addfont(f)
plt.rcParams["font.family"] = ["Noto Sans CJK JP", "Noto Serif CJK JP", "DejaVu Sans"]

BANDS = {"1-1": (0.95, 1.0), "1-2": (0.88, 0.95), "1-3": (0.80, 0.90), "1-4": (0.70, 0.85), "1-5": (0.45, 0.60),
         "2-1": (0.80, 0.90), "2-2": (0.75, 0.85), "2-3": (0.70, 0.80), "2-4": (0.60, 0.75), "2-5": (0.35, 0.50),
         "3-1": (0.70, 0.80), "3-2": (0.65, 0.75), "3-3": (0.55, 0.70), "3-4": (0.50, 0.65), "3-5": (0.25, 0.40)}
JA = {"lane_self_cross": "道が自分と交差", "lane_length": "道の長さが範囲外", "no_round_corner": "曲がり角（U字）が無い",
      "fork_length": "分かれ道の長さ", "fork_failed": "分かれ道を作れない", "fork_too_similar": "分かれ道が似すぎ",
      "lane_turns": "曲がりが少ない", "lane_no_straight": "直線が無い", "temple_distance": "神殿が入口に近い", "entrance": "入口"}


def explore(src, out):
    r = json.loads(Path(src).read_text())
    out = Path(out)
    out.mkdir(parents=True, exist_ok=True)
    rows = r["rows"]
    ok = [x for x in rows if x["ok"]]
    fig, ax = plt.subplots(1, 2, figsize=(12, 4.5))
    rej = Counter(r["map_attempt_rejections"])
    names = [JA.get(k, k) for k, _ in rej.most_common()]
    ax[0].barh(names[::-1], [v for _, v in rej.most_common()][::-1], color="#888")
    ax[0].set_title(f"地図の試行で捨てた理由（候補{len(rows)}件の裏で）")
    for act, color in ((1, "#2a9d8f"), (2, "#e9c46a"), (3, "#e76f51")):
        ws = [x["w"] for x in ok if x["w"] is not None and x["id"].startswith(f"{act}-")]
        ax[1].hist(ws, bins=[i / 10 for i in range(11)], alpha=0.6, label=f"第{act}幕", color=color)
    ax[1].set_title("難しさの分布（調整前 D=1 での勝率）")
    ax[1].set_xlabel("参照編成の勝率")
    ax[1].legend()
    fig.tight_layout()
    fig.savefig(out / "stage-explore.png", dpi=110)
    summary = (f"候補{len(rows)}件中 有効{len(ok)}件（{100 * len(ok) / max(1, len(rows)):.0f}%）、"
               f"無効{len(rows) - len(ok)}件（理由: {dict(Counter(x['reject'] for x in rows if not x['ok']))}）。")
    (out / "stage-explore.txt").write_text(summary)
    print(summary)


def season(season_dir, evidence, out):
    out = Path(out)
    out.mkdir(parents=True, exist_ok=True)
    rows = []
    for rp in sorted((Path(season_dir) / "reports").glob("*.json")):
        rep = json.loads(rp.read_text())
        ch = next((c for c in rep["candidates"] if c["candidate"] == rep["chosen"]), None)
        rows.append((rep["id"], ch, len(rep["candidates"]), sum(1 for c in rep["candidates"] if c["rejected"])))
    ids = [r[0] for r in rows]
    ws = [r[1]["w"] if r[1] else 0 for r in rows]
    fig, ax = plt.subplots(figsize=(12, 4.5))
    for i, sid in enumerate(ids):
        lo, hi = BANDS[sid]
        ax.add_patch(plt.Rectangle((i - 0.4, lo), 0.8, hi - lo, color="#cde", zorder=0))
    ax.bar(range(len(ids)), ws, width=0.5, color=["#c0392b" if s.endswith("-5") else "#2c7fb8" for s in ids], zorder=2)
    ax.set_xticks(range(len(ids)), ids)
    ax.set_ylim(0, 1.05)
    ax.set_ylabel("参照編成×配置の勝率 W")
    ax.set_title("選ばれた15ステージの勝率（青い帯＝目標の難しさ、赤＝壁ステージ）")
    fig.tight_layout()
    fig.savefig(out / "stage-season.png", dpi=110)
    ev = json.loads(Path(evidence).read_text()) if evidence and Path(evidence).exists() else []
    if ev:
        fig, ax = plt.subplots(figsize=(12, 4.5))
        labels = {"items_none": "アイテム無し", "items_expected": "想定どおり買った", "items_max": "たくさん買った"}
        for k, (lab, color) in enumerate(labels.items()):
            sub = [e for e in ev if e["items"] == lab]
            gx = [ids.index(e["id"]) + (k - 1) * 0.27 for e in sub]
            ax.bar(gx, [e["by_strategy"].get("greedy_coverage", 0) for e in sub], width=0.25, label=f"{color}・よく考えた配置", alpha=0.9)
        rnd = [e for e in ev if e["items"] == "items_expected"]
        ax.plot([ids.index(e["id"]) for e in rnd], [e["by_strategy"].get("random_valid", 0) for e in rnd], "kx", label="想定アイテム・でたらめな配置（20通り）の勝率")
        ax.set_xticks(range(len(ids)), ids)
        ax.set_ylim(0, 1.05)
        ax.set_title("架空クラス25人：配置とアイテムで勝敗が変わる（とくに壁ステージ x-5）")
        ax.legend(fontsize=8)
        fig.tight_layout()
        fig.savefig(out / "stage-walls.png", dpi=110)
    tr = []
    for sid, ch, n, nrej in rows:
        if not ch:
            tr.append(f"<tr><td>{sid}</td><td colspan=6>選べる候補なし</td></tr>")
            continue
        evx = {e["items"]: e for e in ev if e["id"] == sid}
        def fx(k, strat="greedy_coverage"):
            e = evx.get(k)
            return f"{e['by_strategy'].get(strat, 0):.2f}" if e else "-"
        tr.append(f"<tr><td>{sid}{'（壁）' if sid.endswith('-5') else ''}</td><td>{ch['lanes']}</td><td>{ch['w']:.2f}</td>"
                  f"<td>{BANDS[sid][0]:.2f}–{BANDS[sid][1]:.2f}</td><td>{ch['by_roster'].get('fixture25', 0):.2f}</td>"
                  f"<td>{fx('items_none')} / {fx('items_expected')} / {fx('items_max')}</td><td>{fx('items_expected', 'random_valid')}</td>"
                  f"<td>{n}件中 {nrej}件不採用</td></tr>")
    html = ("<!doctype html><meta charset=utf-8><title>ステージ選定結果</title><style>body{font-family:sans-serif;margin:16px}"
            "td,th{border:1px solid #ccc;padding:4px 8px;font-size:13px}table{border-collapse:collapse}</style>"
            "<h1>本番15ステージ（中身は非公開・数値だけ）</h1><table><tr><th>ステージ</th><th>道</th><th>勝率W</th><th>目標</th>"
            "<th>架空クラスの勝率</th><th>架空クラス・よく考えた配置の勝率（アイテム無し／想定／多め）</th><th>でたらめ配置の勝率</th><th>候補</th></tr>"
            + "".join(tr) + "</table>")
    (out / "stage-season.html").write_text(html)
    print("season report written")




def class_season(season_dir, out):
    """REQ-0015: the class validator V9 per stage — band, plausible / careless win rates, wall checks, expected days.
    Meta data only (no map, no enemy composition, no seconds)."""
    out = Path(out)
    out.mkdir(parents=True, exist_ok=True)
    s = json.loads((Path(season_dir) / "reports" / "season.json").read_text())
    ids = [r["id"] for r in s["stages"]]
    c = [r["class"] for r in s["stages"]]
    fig, ax = plt.subplots(2, 1, figsize=(11, 7.5), gridspec_kw={"height_ratios": [3, 2]})
    x = range(len(ids))
    for i, k in enumerate(c):
        lo, hi = k["band"]
        ax[0].add_patch(plt.Rectangle((i - 0.4, lo), 0.8, hi - lo, color="#cfe3ff", zorder=0))
    ax[0].plot(x, [k["w_plausible"] for k in c], "o-", color="#1f5fbf", label="よく考えた配置（12通り）の勝率")
    ax[0].plot(x, [k["w_careless"] for k in c], "x--", color="#c0392b", label="でたらめな配置＋適当なアイテム（8通り）")
    for i, k in enumerate(c):
        if k.get("wall_prev_formation"):
            ax[0].annotate("前の配置: " + ("負け" if k["wall_prev_formation"] == "loss" else "勝ち"), (i, 0.02), ha="center", fontsize=8)
    ax[0].set_xticks(list(x)); ax[0].set_xticklabels(ids); ax[0].set_ylim(0, 1.05); ax[0].set_ylabel("勝率")
    ax[0].set_title("各ステージの難しさ（青い帯＝目標。架空クラス25人の実際の作品・投票値・その日までに買えるアイテム）")
    ax[0].legend(loc="upper right", fontsize=8)
    ex = [k["expected_attempts"] for k in c]
    cum = [sum(ex[: i + 1]) for i in range(len(ex))]
    ax[1].bar(x, ex, color="#7fb3d5", label="見込みの挑戦回数（1/勝率）")
    ax2 = ax[1].twinx()
    ax2.plot(x, cum, "s-", color="#34495e", label="累計の授業日")
    lo, hi = s["expected_school_days_band"]
    ax2.axhspan(lo, hi, color="#d5f5e3", alpha=0.5, zorder=0)
    ax2.set_ylabel("累計（授業日）")
    ax[1].set_xticks(list(x)); ax[1].set_xticklabels(ids); ax[1].set_ylabel("回")
    ax[1].set_title(f"学期の長さの見込み：{s['expected_attempts_total']} 授業日（目標 {lo:.0f}〜{hi:.0f}、仕様書 1.3）")
    fig.tight_layout()
    fig.savefig(out / "stage-class-season.png", dpi=110)
    rows = "".join(
        f"<tr><td>{i}</td><td>{k['band'][0]:.2f}–{k['band'][1]:.2f}</td><td>{k['w_plausible']:.2f}</td><td>{k['w_careless']:.2f}</td>"
        f"<td>{ {'loss': '負け', 'win': '勝ち', None: '—'}[k.get('wall_prev_formation')] }</td>"
        f"<td>{'—' if k.get('w_after_3_losses') is None else format(k['w_after_3_losses'], '.2f')}</td><td>{k['expected_attempts']}</td></tr>"
        for i, k in zip(ids, c))
    (out / "stage-class-season.html").write_text(
        "<!doctype html><meta charset=utf-8><title>ステージの難しさ（クラスで検証）</title><body style='font-family:sans-serif'>"
        "<h1>本番シーズンの難しさ（検証器V9：実際のクラス内容で試合）</h1>"
        f"<p>学期の長さの見込み：<b>{s['expected_attempts_total']} 授業日</b>（目標 {lo:.0f}〜{hi:.0f}）。"
        "よく考えた配置＝基本の4配置＋少しずらした8配置。アイテムはその日までのゴールドで役割に合うものを買った場合。</p>"
        "<table border=1 cellpadding=4><tr><th>ステージ</th><th>目標の勝率</th><th>よく考えた配置</th><th>でたらめな配置</th>"
        "<th>壁：前のステージの配置のまま</th><th>壁：3回負けたあと</th><th>見込みの回数</th></tr>"
        + rows + "</table><img src='stage-class-season.png' style='max-width:100%'></body>", encoding="utf-8")


if __name__ == "__main__":
    if sys.argv[1] == "explore":
        explore(sys.argv[2], sys.argv[3])
    elif sys.argv[1] == "class":
        class_season(sys.argv[2], sys.argv[3])
    else:
        season(sys.argv[2], sys.argv[3], sys.argv[4])
