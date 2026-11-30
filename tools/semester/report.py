#!/usr/bin/env python3
"""Japanese HTML report of a semester simulation run (REQ-0012): timeline, stage results, economy curves, what each
scripted student did, every failure injection and the recovery, screenshots.  report.py <run_dir> [--compare other_run]"""
from __future__ import annotations

import html
import json
import sys
from pathlib import Path

E = html.escape


def svg_lines(series: dict[str, list[float]], w=760, h=220, colors=("#2f6fd6", "#d6772f", "#3a9a5b")) -> str:
    pts = [v for s in series.values() for v in s]
    if not pts:
        return ""
    n = max(len(s) for s in series.values())
    lo, hi = 0, max(pts) or 1
    out = [f'<svg viewBox="0 0 {w} {h}" class="chart" role="img">',
           f'<line x1="40" y1="{h-24}" x2="{w-8}" y2="{h-24}" stroke="currentColor" stroke-opacity=".3"/>']
    for k in range(5):
        y = h - 24 - (h - 40) * k / 4
        out.append(f'<text x="2" y="{y+4:.0f}" font-size="10" fill="currentColor" opacity=".6">{hi*k/4:.0f}</text>')
    for (name, s), c in zip(series.items(), colors):
        if len(s) < 2:
            continue
        p = " ".join(f"{40+(w-50)*i/(n-1):.1f},{h-24-(h-40)*(v-lo)/(hi-lo):.1f}" for i, v in enumerate(s))
        out.append(f'<polyline fill="none" stroke="{c}" stroke-width="2" points="{p}"/>')
    out.append("</svg>")
    leg = " ".join(f'<span class="key"><i style="background:{c}"></i>{E(nm)}</span>' for nm, c in zip(series, colors))
    return "".join(out) + f'<div class="legend">{leg}</div>'


def main() -> int:
    run = Path(sys.argv[1])
    r = json.loads((run / "report.json").read_text(encoding="utf-8"))
    cmp = None
    if "--compare" in sys.argv:
        cmp = json.loads((Path(sys.argv[sys.argv.index("--compare") + 1]) / "report.json").read_text(encoding="utf-8"))
    days = [d for d in r["days"] if d.get("wave_id")]
    wins = sum(d.get("outcome") == "win" for d in days)
    checks = r["checks"]
    fails = [c for c in checks if not c["ok"]]
    cleared = any(p["key"] == "cleared" for p in r["phases"])
    stages: dict[str, dict] = {}
    for d in days:
        s = stages.setdefault(d["stage"], {"attempts": 0, "wins": 0, "hp": []})
        s["attempts"] += 1
        s["wins"] += d.get("outcome") == "win"
        s["hp"].append(d.get("temple_hp"))
    css = """
:root{--bg:#fbfaf7;--fg:#1f2430;--mut:#6b7080;--card:#fff;--line:#e4e1da;--ok:#2f8a4e;--ng:#c23b3b;--acc:#2f6fd6}
@media (prefers-color-scheme:dark){:root{--bg:#15171c;--fg:#e8e6e1;--mut:#9aa0ad;--card:#1e2128;--line:#2e323b;--ok:#5cc983;--ng:#f07a7a;--acc:#7aa7ff}}
body{margin:0;background:var(--bg);color:var(--fg);font:15px/1.6 system-ui,'Noto Sans JP',sans-serif}
main{max-width:1100px;margin:0 auto;padding:16px}
h1{font-size:1.5rem;margin:.2em 0} h2{font-size:1.15rem;margin:1.6em 0 .5em;border-bottom:1px solid var(--line);padding-bottom:4px}
.card{background:var(--card);border:1px solid var(--line);border-radius:10px;padding:12px 14px;margin:8px 0}
.kpis{display:grid;grid-template-columns:repeat(auto-fit,minmax(150px,1fr));gap:8px}.kpi b{font-size:1.5rem;display:block}
table{border-collapse:collapse;width:100%;font-size:13px} th,td{border-bottom:1px solid var(--line);padding:4px 6px;text-align:left;vertical-align:top}
.wrap{overflow-x:auto} .ok{color:var(--ok)} .ng{color:var(--ng)} .mut{color:var(--mut)}
.shots{display:grid;grid-template-columns:repeat(auto-fit,minmax(300px,1fr));gap:10px} .shots img{width:100%;border-radius:6px;border:1px solid var(--line)}
.chart{width:100%;height:auto;color:var(--fg)} .legend{font-size:12px}.key{margin-right:12px}.key i{display:inline-block;width:10px;height:10px;margin-right:4px;border-radius:2px}
small{color:var(--mut)}"""
    o = [f"<!doctype html><html lang=ja><meta charset=utf-8><meta name=viewport content='width=device-width,initial-scale=1'>"
         f"<title>学期シミュレーション報告</title><style>{css}</style><main>",
         f"<h1>学期まるごとシミュレーション 報告（{E(r['run'])}）</h1>",
         f"<p class=mut>架空の25人クラス（フィクスチャ）で、Forgejo のPRゲート → ゲームサーバー（偽の時計） → 本物のビジョン（合成カメラ映像） → "
         f"ヘッドレスUnityプレイヤーまでを実際に動かした記録です。開始 {E(r.get('started',''))} / 終了 {E(r.get('finished',''))}</p>",
         "<div class=kpis>",
         f"<div class='card kpi'><b>{'クリア' if cleared else '未クリア'}</b><small>3-5 の結果</small></div>",
         f"<div class='card kpi'><b>{len(days)}</b><small>ウェーブ数（授業日）</small></div>",
         f"<div class='card kpi'><b>{wins} 勝 / {len(days)-wins} 敗</b><small>勝敗</small></div>",
         f"<div class='card kpi'><b class='{'ok' if not fails else 'ng'}'>{len(checks)-len(fails)} / {len(checks)}</b><small>検査（成功／全体）</small></div>",
         f"<div class='card kpi'><b>{len(r['purchases'])}</b><small>アイテム購入</small></div>", "</div>"]
    if cmp:
        a = [(d["stage"], d.get("outcome"), d.get("final_hash")) for d in days]
        b = [(d["stage"], d.get("outcome"), d.get("final_hash")) for d in cmp["days"] if d.get("wave_id")]
        same = a == b
        o.append(f"<h2>再現性（2回目の実行との比較）</h2><div class=card><b class='{'ok' if same else 'ng'}'>"
                 f"{'一致' if same else '不一致'}</b>：{len(a)} 日分の（ステージ、勝敗、最終ハッシュ）を比較"
                 f"（{E(cmp['run'])}）</div>")
    if fails:
        o.append("<h2>失敗した検査</h2><div class='card wrap'><table><tr><th>日</th><th>検査</th><th>内容</th></tr>")
        o += [f"<tr><td>{E(str(c.get('day')))}</td><td class=ng>{E(c['name'])}</td><td>{E(c['detail'])}</td></tr>" for c in fails]
        o.append("</table></div>")
    o.append("<h2>授業の流れ</h2><div class='card wrap'><table><tr><th>日付</th><th>出来事</th></tr>")
    o += [f"<tr><td>{E(str(p.get('at') or ''))}</td><td>{E(p['title'])}</td></tr>" for p in r["phases"]]
    o.append("</table></div>")
    o.append("<h2>日ごとのタイムライン</h2><div class='card wrap'><table><tr><th>#</th><th>日付</th><th>ステージ</th><th>結果</th>"
             "<th>神殿HP</th><th>スキャン回数</th><th>位置誤差（最大）</th><th>Unity検証</th><th>障害と復旧</th></tr>")
    for d in r["days"]:
        res = {"win": "<span class=ok>勝利</span>", "loss": "<span class=ng>敗北</span>"}.get(d.get("outcome"), E(str(d.get("status"))))
        pe = d.get("pos_err_mm")
        uh = "—" if d.get("unity_hash_ok") is None else ("一致" if d.get("unity_hash_ok") == 1 else "代替フレーム" if d.get("fallback_used") else "不一致")
        inj = "、".join(E(k) for k in (d.get("injection") or {}))
        ev = "<br>".join(E(e) for e in d.get("events", []) if "状態" not in e or d.get("injection"))
        o.append(f"<tr><td>{d['n']}</td><td>{E(d['date'])}</td><td>{E(d['stage'])}{'（悪い配置）' if d.get('mode')=='bad' else ''}</td><td>{res}</td>"
                 f"<td>{d.get('temple_hp','')}</td><td>{d.get('attempts','')}</td>"
                 f"<td>{f'{pe['max']:.1f} mm' if pe else '—'}</td><td>{uh}</td><td>{('<b>'+inj+'</b><br>') if inj else ''}{ev}</td></tr>")
    o.append("</table></div>")
    o.append("<h2>ステージごとの勝敗</h2><div class='card wrap'><table><tr><th>ステージ</th><th>挑戦</th><th>勝ち</th><th>神殿HP</th></tr>")
    o += [f"<tr><td>{E(k)}</td><td>{v['attempts']}</td><td>{v['wins']}</td><td>{E(', '.join(str(x) for x in v['hp']))}</td></tr>" for k, v in stages.items()]
    o.append("</table></div>")
    eco = [d.get("economy") for d in days if d.get("economy")]
    if eco:
        o.append("<h2>ゴールドとアイテムの推移</h2><div class=card>")
        o.append(svg_lines({"クラスの所持金合計（G）": [e["gold_total"] for e in eco]}))
        o.append(svg_lines({"所持アイテム数（クラス合計）": [e["items_owned"] for e in eco], "装備中の数": [e["equipped"] for e in eco]},
                           colors=("#d6772f", "#3a9a5b")))
        o.append("</div>")
    if r.get("weekly"):
        o.append("<h2>週1回の発表（一番買われたアイテム）</h2><div class='card wrap'><table><tr><th>金曜日</th><th>期待</th><th>発表</th></tr>")
        o += [f"<tr><td>{E(w['date'])}</td><td>{E(', '.join(w['expect']) or 'なし')}（{w['count']}個）</td><td>{E(w['body'])}</td></tr>" for w in r["weekly"]]
        o.append("</table></div>")
    o.append("<h2>投票</h2>")
    for v in r["votes"]:
        o.append(f"<div class='card wrap'><b>{E({'presentation':'発表会','patch':'調整パッチ回','represent':'再発表'}.get(v['kind'], v['kind']))}</b>"
                 f" <small>{E(str(v.get('apply')))}</small><table><tr><th>対象</th><th>項目</th><th>結果</th></tr>")
        for it in v["items"]:
            i = it["item"]
            lv = i.get("resultLevel", i.get("result_level"))
            ap = i.get("resultApproved", i.get("result_approved"))
            o.append(f"<tr><td>{E(str(it['subject']))}</td><td>{E(str(it['measure']))}</td><td>Lv.{lv}{'' if ap is None else ('（承認）' if ap else '（却下）')}</td></tr>")
        o.append("</table></div>")
    o.append("<h2>生徒ごとの行動</h2><div class='card wrap'><table><tr><th>生徒</th><th>タイプ</th><th>駒を動かした回数</th><th>買ったアイテム</th><th>MVP</th></tr>")
    roster = r.get("roster", [])
    for s in roster:
        moves = sum(s["id"] in d.get("moved", []) for d in r["days"])
        buys = [p["item"] for p in r["purchases"] if p["sid"] == s["id"] and p["ok"]]
        mvp = sum(d.get("mvp") == s["id"] for d in days)
        o.append(f"<tr><td>{E(s['nickname'])}（{E(s['id'])}）</td><td>{E(s['persona'])}</td><td>{moves}</td><td>{E(', '.join(buys))}</td><td>{mvp}</td></tr>")
    o.append("</table></div>")
    if r.get("prs"):
        o.append("<h2>プルリクエスト（第2コマ）</h2><div class='card wrap'><table><tr><th>生徒</th><th>PR</th><th>最初のゲート</th><th>最終</th></tr>")
        for p in r["prs"]:
            first = "、".join(f"{k.split('/')[1]}:{v}" for k, v in (p.get("first") or {}).items() if v != "success") or "すべて成功"
            o.append(f"<tr><td>{E(p['sid'])}</td><td>#{p['number']} {E(p.get('bad') or '')}</td><td>{E(first)}</td>"
                     f"<td>{'すべて成功' if all(v == 'success' for v in p['final'].values()) else E(json.dumps(p['final']))}</td></tr>")
        o.append("</table></div>")
    if r.get("ending"):
        e = r["ending"]
        o.append("<h2>エンディング（エンドロールの集計）</h2><div class=card>"
                 f"<p>MVPのウェーブ：{E(json.dumps(e.get('mvp_wave'), ensure_ascii=False))}</p>"
                 f"<p>人気アイテム：{E(', '.join(f'{x.get('name')}（{x.get('author')}）{x.get('purchases')}個' for x in e.get('popular_items', [])))}</p></div>")
    if r.get("screens"):
        o.append("<h2>スクリーンショット</h2><div class=shots>")
        import base64
        for s in r["screens"]:
            f = run / s["file"]
            if not f.exists():
                continue
            src = "data:image/jpeg;base64," + base64.b64encode(f.read_bytes()).decode()   # self-contained report
            o.append(f"<figure class=card><img src='{src}' loading=lazy alt=''><figcaption><small>{E(str(s.get('day')))}</small> {E(s['caption'])}</figcaption></figure>")
        o.append("</div>")
    o.append("<h2>すべての検査</h2><div class='card wrap'><table><tr><th>日</th><th>検査</th><th>結果</th><th>内容</th></tr>")
    o += [f"<tr><td>{E(str(c.get('day')))}</td><td>{E(c['name'])}</td><td class={'ok' if c['ok'] else 'ng'}>{'OK' if c['ok'] else 'NG'}</td><td>{E(c['detail'])}</td></tr>" for c in checks]
    o.append("</table></div></main>")
    (run / "report.html").write_text("".join(o), encoding="utf-8")
    print(run / "report.html")
    return 0


if __name__ == "__main__":
    sys.exit(main())
