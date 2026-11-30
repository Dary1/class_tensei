#!/usr/bin/env python3
"""Coverage of the fixture class (REQ-0008 DC-2): every effect, selector, shape, trigger and hook of the library is used
by at least one of the 25 students, and every spec 3.3 conversation has the mechanics it needs.
Usage: coverage_class25.py [--json OUT] [--md OUT]   exit 1 if something is not covered."""
from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path

import yaml

ROOT = Path(__file__).resolve().parents[2]
EFFECTS = ["damage", "dot", "heal", "hot", "shield", "slow", "stun", "knockback", "buff", "weaken", "mark", "taunt",
           "cleanse", "hasten_revive", "cooldown_cut"]
SELECTORS = ["most_advanced", "least_advanced", "nearest", "farthest", "strongest", "weakest", "boss", "ranged",
             "lowest_hp_pct", "self", "all", "down"]
SHAPES = ["circle", "self_circle", "line", "cone", "all"]
TRIGGERS = ["enemy_in_range", "enemies_at_least", "boss_in_range", "ally_hurt", "always"]
HOOKS = ["on_wave_start", "on_attack", "on_skill", "on_hurt", "on_kill", "on_down", "on_revive", "on_timer"]
CALLS = ["after", "log", "now", "first", "find", "area"]
# spec 3.3 conversations → the mechanics that make them playable (10-game-rules §9)
TALKS = {
    1: ("遠距離攻撃を受けるタンク＋ヒーラー", [("effect", "taunt"), ("effect", "heal"), ("selector", "lowest_hp_pct")]),
    2: ("範囲スローでダマ＋AOE", [("effect", "slow"), ("shape", "circle"), ("effect", "damage")]),
    3: ("長いクールダウンのボス単体火力＋雑魚処理", [("selector", "boss"), ("trigger", "boss_in_range"), ("selector", "most_advanced")]),
    4: ("直線スキル", [("shape", "line")]),
    5: ("円形自分中心範囲＋ヒーラーの射程", [("shape", "self_circle"), ("effect", "heal")]),
}


def scan() -> dict:
    use: dict[str, dict[str, list[str]]] = {k: {} for k in ("effect", "selector", "shape", "trigger", "hook", "call")}

    def add(kind, name, who):
        use[kind].setdefault(name, [])
        if who not in use[kind][name]:
            use[kind][name].append(who)

    for d in sorted((ROOT / "content" / "students").iterdir()):
        sid = d.name
        unit = yaml.safe_load((d / "unit" / "unit.yaml").read_text(encoding="utf-8"))
        add("trigger", (unit["skill"].get("trigger") or {}).get("kind", "enemy_in_range"), sid)
        item = yaml.safe_load((d / "item" / "item.yaml").read_text(encoding="utf-8"))
        for h in item.get("hooks") or []:
            add("hook", h, sid)
        for lua in (d / "unit" / "skill.lua", d / "item" / "item.lua"):
            if not lua.exists():
                continue
            src = re.sub(r"--[^\n]*", "", lua.read_text(encoding="utf-8"))
            for m in re.finditer(r"me:([a-z_]+)\(", src):
                name = m.group(1)
                if name in EFFECTS:
                    add("effect", name, sid)
                if name in CALLS:
                    add("call", name, sid)
            for m in re.finditer(r'me:(?:find|first)\(\s*"([a-z_]+)"', src):
                add("selector", m.group(1), sid)
            for m in re.finditer(r'me:area\(\s*"([a-z_]+)"', src):
                add("shape", m.group(1), sid)
    return use


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--json")
    ap.add_argument("--md")
    a = ap.parse_args()
    use = scan()
    missing = []
    for kind, names in (("effect", EFFECTS), ("selector", SELECTORS), ("shape", SHAPES), ("trigger", TRIGGERS),
                        ("hook", HOOKS), ("call", ["after", "log", "now"])):
        for n in names:
            if not use[kind].get(n):
                missing.append(f"{kind}:{n}")
    roster = yaml.safe_load((ROOT / "tests" / "fixtures" / "class25" / "roster.yaml").read_text(encoding="utf-8"))
    talks = {}
    for t, (title, needs) in TALKS.items():
        who = [s["id"] for s in roster["students"] if t in (s.get("talk") or [])]
        ok = bool(who) and all(use[k].get(n) for k, n in needs)
        talks[t] = {"title": title, "students": who, "ok": ok}
        if not ok:
            missing.append(f"talk:{t}")
    rep = {"students": len(list((ROOT / "content" / "students").iterdir())), "use": use, "talks": talks, "missing": missing}
    if a.json:
        Path(a.json).write_text(json.dumps(rep, ensure_ascii=False, indent=1), encoding="utf-8")
    if a.md:
        lines = ["# 架空クラス25人：ライブラリ網羅表", "", "| 種類 | 名前 | 使っている生徒 |", "|---|---|---|"]
        for kind in ("effect", "selector", "shape", "trigger", "hook", "call"):
            for n, who in sorted(use[kind].items()):
                lines.append(f"| {kind} | `{n}` | {', '.join(who)} |")
        lines += ["", "## 仕様3.3の会話例", ""]
        for t, v in talks.items():
            lines.append(f"- {t}. {v['title']}：{'✅' if v['ok'] else '❌'} {', '.join(v['students'])}")
        Path(a.md).write_text("\n".join(lines) + "\n", encoding="utf-8")
    print(f"{rep['students']} students; missing: {missing or 'none'}")
    return 1 if missing else 0


if __name__ == "__main__":
    sys.exit(main())
