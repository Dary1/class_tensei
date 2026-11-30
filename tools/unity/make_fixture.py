"""Generate the Unity client's test fixture (stand-in until Track D's 25-student fixture and stage pipeline land).

Writes unity/Assets/Tensei/Tests/Data/:
  stage_<id>.json      stage objects (30-content-format §4 as JSON, incl. groups) — demo maps, NOT production stages
  bundle_<id>.json     sim bundles (I1) for the 25 fictional students on that stage
  roster.json          `roster` message data (I5)
All names are fictional nicknames (D12). Deterministic: no randomness.
"""
import json, os

OUT = os.path.join(os.path.dirname(__file__), '..', '..', 'unity', 'Assets', 'Tensei', 'Tests', 'Data')

STUDENTS = [  # id, nickname, unit name, stats (hp, atk, range, speed), skill
    ('aoi', 'アオイ', '蒼炎の弓士アオイ', (3, 7, 7, 3), ('蒼炎の矢', {'length': 5, 'width': 1, 'power': 180}, {'shape': 'line', 'length': 5, 'width': 1})),
    ('daichi', 'ダイチ', '大地の守り手ダイチ', (9, 3, 3, 5), ('大地の盾', {'radius': 1.5, 'power': 60}, {'shape': 'self_circle', 'radius': 1.5})),
    ('emi', 'エミ', '癒しの巫女エミ', (5, 3, 7, 5), ('癒しの風', {'radius': 3, 'power': 40}, {'shape': 'self_circle', 'radius': 3})),
    ('fuuka', 'フウカ', '風読みフウカ', (4, 5, 5, 6), ('つむじ風', {'radius': 2, 'power': 110, 'slow_pct': 30, 'slow_sec': 2}, {'shape': 'self_circle', 'radius': 2})),
    ('gin', 'ギン', '銀狼ギン', (5, 8, 2, 5), ('牙突', {'power': 320}, None)),
    ('haru', 'ハル', '春雷のハル', (4, 6, 6, 4), ('春雷', {'radius': 1.5, 'power': 160}, {'shape': 'circle', 'radius': 1.5})),
    ('hikari', 'ヒカリ', '光の司祭ヒカリ', (5, 4, 6, 5), ('光の柱', {'length': 4, 'width': 1.5, 'power': 140}, {'shape': 'line', 'length': 4, 'width': 1.5})),
    ('jun', 'ジュン', '鉄壁のジュン', (10, 2, 3, 5), ('挑発', {'radius': 2, 'power': 20}, {'shape': 'self_circle', 'radius': 2})),
    ('kai', 'カイ', '海鳴りのカイ', (5, 6, 4, 5), ('大波', {'length': 6, 'width': 2, 'power': 120, 'slow_pct': 20, 'slow_sec': 2}, {'shape': 'line', 'length': 6, 'width': 2})),
    ('ken', 'ケン', '疾風の剣士ケン', (5, 7, 2, 6), ('疾風斬り', {'radius': 1.5, 'power': 200}, {'shape': 'self_circle', 'radius': 1.5})),
    ('kotone', 'コトネ', '琴の音コトネ', (4, 4, 6, 6), ('子守唄', {'radius': 2.5, 'power': 50, 'slow_pct': 50, 'slow_sec': 3}, {'shape': 'self_circle', 'radius': 2.5})),
    ('mina', 'ミナ', '氷の魔導士ミナ', (4, 7, 5, 4), ('氷の輪', {'radius': 2, 'power': 120, 'slow_pct': 40, 'slow_sec': 3}, {'shape': 'self_circle', 'radius': 2})),
    ('nagi', 'ナギ', '凪の狙撃手ナギ', (3, 8, 8, 1), ('一点狙い', {'power': 450}, None)),
    ('rei', 'レイ', '零の剣レイ', (5, 7, 3, 5), ('零閃', {'length': 3, 'width': 1, 'power': 220}, {'shape': 'line', 'length': 3, 'width': 1})),
    ('riku', 'リク', '陸の騎士リク', (8, 5, 2, 5), ('盾撃', {'radius': 1.2, 'power': 150}, {'shape': 'self_circle', 'radius': 1.2})),
    ('rin', 'リン', '鈴の魔女リン', (4, 6, 5, 5), ('鈴の結界', {'radius': 2, 'power': 90, 'slow_pct': 25, 'slow_sec': 4}, {'shape': 'circle', 'radius': 2})),
    ('ryo', 'リョウ', '紅蓮のリョウ', (4, 8, 4, 4), ('紅蓮', {'radius': 2.5, 'power': 130}, {'shape': 'self_circle', 'radius': 2.5})),
    ('saki', 'サキ', '先駆けのサキ', (5, 5, 4, 6), ('先制の一撃', {'power': 250}, None)),
    ('sora', 'ソラ', '天空のソラ', (4, 5, 7, 4), ('流星', {'radius': 1.5, 'power': 170}, {'shape': 'circle', 'radius': 1.5})),
    ('subaru', 'スバル', '星読みスバル', (4, 6, 6, 4), ('星降り', {'radius': 2, 'power': 140}, {'shape': 'circle', 'radius': 2})),
    ('taiga', 'タイガ', '猛虎のタイガ', (7, 7, 2, 4), ('虎咆', {'radius': 1.8, 'power': 180}, {'shape': 'self_circle', 'radius': 1.8})),
    ('tsubasa', 'ツバサ', '翼の射手ツバサ', (3, 6, 8, 3), ('羽の雨', {'length': 7, 'width': 1, 'power': 110}, {'shape': 'line', 'length': 7, 'width': 1})),
    ('yui', 'ユイ', '結びのユイ', (6, 3, 5, 6), ('絆の光', {'radius': 3, 'power': 30}, {'shape': 'self_circle', 'radius': 3})),
    ('yuki', 'ユキ', '雪原のユキ', (5, 5, 5, 5), ('吹雪', {'radius': 2.5, 'power': 80, 'slow_pct': 45, 'slow_sec': 3}, {'shape': 'self_circle', 'radius': 2.5})),
    ('yuto', 'ユウト', '勇者見習いユウト', (5, 5, 5, 5), ('勇気の一撃', {'power': 200}, None)),
]

RULES = {
    "ticks_per_second": 20, "stat_budget": 20, "stat_base_min": 1, "stat_base_max": 10, "stat_eff_min": 1, "stat_eff_max": 15,
    "stat_formula": {"hp": {"base": 100, "per": 50}, "atk": {"base": 5, "per": 3}, "range": {"base": 1000, "per": 250},
                     "speed": {"base": 32, "per": -2, "min": 8}},
    "revive_s": 12, "temple_hp": 20, "unit_hit_radius": 400, "level_scaling": {"hp_pct": 15, "atk_pct": 6},
    "enemies": {
        "grunt": {"ja": "小鬼兵", "hp": 120, "speed": 600, "range": 900, "atk": 8, "interval_s": 1.0, "def": 0, "leak": 1, "hit_radius": 250, "stops": True, "ranged": False, "boss": False, "flying": False, "splash": 0, "special": None},
        "runner": {"ja": "斥候", "hp": 70, "speed": 1200, "range": 900, "atk": 5, "interval_s": 0.8, "def": 0, "leak": 1, "hit_radius": 200, "stops": False, "ranged": False, "boss": False, "flying": False, "splash": 0, "special": None},
        "brute": {"ja": "重装兵", "hp": 420, "speed": 400, "range": 1000, "atk": 18, "interval_s": 1.5, "def": 30, "leak": 2, "hit_radius": 350, "stops": True, "ranged": False, "boss": False, "flying": False, "splash": 0, "special": None},
        "archer": {"ja": "弓兵", "hp": 90, "speed": 600, "range": 3500, "atk": 10, "interval_s": 1.5, "def": 0, "leak": 1, "hit_radius": 250, "stops": True, "ranged": True, "boss": False, "flying": False, "splash": 0, "special": None},
        "mage": {"ja": "魔導士", "hp": 110, "speed": 500, "range": 3000, "atk": 12, "interval_s": 2.0, "def": 0, "leak": 1, "hit_radius": 250, "stops": True, "ranged": True, "boss": False, "flying": False, "splash": 1000, "special": None},
        "flyer": {"ja": "飛竜の子", "hp": 80, "speed": 900, "range": 900, "atk": 6, "interval_s": 1.0, "def": 0, "leak": 1, "hit_radius": 250, "stops": False, "ranged": False, "boss": False, "flying": True, "splash": 0, "special": None},
        "boss_gate": {"ja": "門番", "hp": 4000, "speed": 300, "range": 1200, "atk": 45, "interval_s": 2.0, "def": 20, "leak": 10, "hit_radius": 600, "stops": False, "ranged": False, "boss": True, "flying": False, "splash": 0, "special": {"kind": "stun_pulse", "every_s": 10, "radius": 1500, "sec": 1.5}},
    },
    "lua": {"instr_limit": 100000, "calls_limit": 64, "targets_limit": 200, "after_limit": 8, "log_limit": 3, "log_chars": 40, "source_max_bytes": 16384},
    "item_caps": {"stat_delta_min": -3, "stat_delta_max": 3, "stat_positive_sum_max": 4}, "equip_slots": 3,
}


def polyline(points):
    cells = []
    for (c0, r0), (c1, r1) in zip(points, points[1:]):
        dc = (c1 > c0) - (c1 < c0); dr = (r1 > r0) - (r1 < r0)
        c, r = c0, r0
        while (c, r) != (c1, r1):
            if not cells or cells[-1] != [c, r]: cells.append([c, r])
            c += dc; r += dr
        cells.append([c1, r1])
    out = []
    for x in cells:
        if not out or out[-1] != x: out.append(x)
    return out


def make_map(lanes, temple, blocks):
    g = [['.'] * 18 for _ in range(18)]
    for r in range(18):
        for c in range(18):
            if r in (0, 17) or c in (0, 17) or (c in (0, 1, 16, 17) and r in (0, 1, 16, 17)):
                g[r][c] = '~'
    for (c, r) in blocks: g[r][c] = '#'
    tc, tr = temple
    for dc in (0, 1):
        for dr in (0, 1): g[tr + dr][tc + dc] = 'T'
    for lane in lanes:
        for (c, r) in lane:
            if g[r][c] != 'T': g[r][c] = '='
    c, r = lanes[0][0]
    g[r][c] = 'E'
    return [''.join(x) for x in g]


def stage(sid, act, idx, name, theme, wall, lane_pts, temple, blocks, groups, time_limit=None):
    lanes = [polyline(p) for p in lane_pts]
    rows = make_map(lanes, temple, blocks)
    s = {"schema": 1, "id": sid, "act": act, "index": idx, "wall": wall, "name": name, "theme": theme,
         "map": {"rows": rows, "lanes": [{"id": "ABC"[k], "cells": l} for k, l in enumerate(lanes)]},
         "temple_hp": 20, "groups": groups}
    if time_limit: s["time_limit_s"] = time_limit
    return s


def placements(st, n):
    """Spread the units on buildable cells next to the lanes, deterministic."""
    rows = st["map"]["rows"]
    lane_cells = {tuple(c) for l in st["map"]["lanes"] for c in l["cells"]}
    cand = []
    for r in range(18):
        for c in range(18):
            if rows[r][c] != '.': continue
            near = min((abs(c - lc) + abs(r - lr) for lc, lr in lane_cells), default=99)
            if near == 1: cand.append((c, r))
    out = []
    step = max(1, len(cand) // n)
    for k in range(n):
        c, r = cand[(k * step) % len(cand)]
        # nearest lane cell decides the facing
        lc, lr = min(lane_cells, key=lambda x: abs(x[0] - c) + abs(x[1] - r))
        facing = 0 if lr < r else 180 if lr > r else 90 if lc > c else 270
        out.append((c * 1000 + 500 + (k % 3) * 60 - 60, r * 1000 + 500 + (k % 2) * 80 - 40, facing))
    return out


def bundle(st, wave_id, misplace=()):
    units = []
    for sid, nick, uname, (hp, atk, rg, sp), (skill, params, preview) in STUDENTS:
        units.append({"id": sid, "nickname": nick, "name": uname, "revision": "fixture:" + sid, "default_unit": False,
                      "stats": {"hp": hp, "atk": atk, "range": rg, "speed": sp}, "equipped": [],
                      "skill": {"name": skill, "trigger": {"kind": "enemy_in_range"}, "cooldown_ticks": 160 + 20 * (len(sid) % 5),
                                "params": params, "lua": "function cast(me) end"}})
    pl = placements(st, len(units))
    plc = []
    for k, u in enumerate(units):
        x, y, f = pl[k]
        if u["id"] in misplace:  # put on a road cell to exercise snapping
            lc = st["map"]["lanes"][0]["cells"][6]
            x, y = lc[0] * 1000 + 500, lc[1] * 1000 + 500
        plc.append({"unit": u["id"], "x": x, "y": y, "facing": f})
    return {"bundle_version": 1, "library_api": 1, "library_hash": "0000000000000000", "core_commit": "fixture",
            "mode": "prod", "wave_id": wave_id, "rules": RULES, "stage": st, "units": units, "items": [], "placements": plc}


def roster():
    items = [("ken", "疾風の靴", "ケン"), ("mina", "氷の指輪", "ミナ"), ("emi", "癒しの護符", "エミ")]
    out = []
    for k, (sid, nick, uname, _, (skill, _, preview)) in enumerate(STUDENTS):
        out.append({"id": sid, "display_name": nick, "unit_name": uname, "marker_id": k, "skill_name": skill,
                    "preview": preview or {"shape": "none"}, "avatar_url": f"/api/cabinet/avatars/{sid}.vrm",
                    "face_url": None, "equipped": [{"id": a, "name": b, "author": c} for a, b, c in items[: k % 4]]})
    return {"units": out}


def main():
    os.makedirs(OUT, exist_ok=True)
    s13 = stage("1-3", 1, 3, "霧の街道", "forest", False,
                [[(3, 0), (3, 4), (14, 4), (14, 9), (4, 9), (4, 13), (8, 13)]], (8, 13),
                [(7, 2), (8, 2), (12, 7), (13, 7), (10, 11), (11, 11), (14, 14), (2, 7), (15, 2)],
                [{"at_s": 2.0, "enemy": "grunt", "count": 10, "interval_s": 1.4, "lane": "A", "level": 1},
                 {"at_s": 18.0, "enemy": "archer", "count": 4, "interval_s": 2.0, "lane": "A", "level": 1},
                 {"at_s": 30.0, "enemy": "runner", "count": 6, "interval_s": 1.0, "lane": "A", "level": 2},
                 {"at_s": 42.0, "enemy": "brute", "count": 3, "interval_s": 3.0, "lane": "A", "level": 1}])
    s25 = stage("2-5", 2, 5, "黒鉄の城門", "castle", True,
                [[(8, 0), (8, 3), (3, 3), (3, 10), (8, 10)], [(8, 0), (8, 3), (13, 3), (13, 10), (9, 10)]], (8, 10),
                [(6, 6), (11, 6), (2, 14), (15, 14), (8, 15)],
                [{"at_s": 2.0, "enemy": "grunt", "count": 14, "interval_s": 1.0, "lane": "alternate", "level": 3},
                 {"at_s": 16.0, "enemy": "mage", "count": 4, "interval_s": 2.0, "lane": "alternate", "level": 2},
                 {"at_s": 30.0, "enemy": "boss_gate", "count": 1, "interval_s": 1.0, "lane": "A", "level": 2},
                 {"at_s": 34.0, "enemy": "brute", "count": 4, "interval_s": 2.0, "lane": "B", "level": 2}])
    s32 = stage("3-2", 3, 2, "白銀の峠", "snow", False,
                [[(17, 8), (13, 8), (13, 3), (6, 3), (6, 8), (8, 8)], [(17, 8), (13, 8), (13, 13), (9, 13), (9, 9)]], (8, 8),
                [(3, 12), (4, 12), (15, 4), (15, 15)],
                [{"at_s": 2.0, "enemy": "runner", "count": 12, "interval_s": 0.8, "lane": "alternate", "level": 3},
                 {"at_s": 14.0, "enemy": "flyer", "count": 6, "interval_s": 1.5, "lane": "A", "level": 2},
                 {"at_s": 24.0, "enemy": "grunt", "count": 16, "interval_s": 0.8, "lane": "alternate", "level": 4}])
    for s in (s13, s25, s32):
        json.dump(s, open(os.path.join(OUT, f"stage_{s['id']}.json"), 'w', encoding='utf-8'), ensure_ascii=False, indent=1)
    json.dump(bundle(s13, 101, misplace=("gin",)), open(os.path.join(OUT, "bundle_1-3.json"), 'w', encoding='utf-8'), ensure_ascii=False)
    json.dump(bundle(s25, 102), open(os.path.join(OUT, "bundle_2-5.json"), 'w', encoding='utf-8'), ensure_ascii=False)
    json.dump(bundle(s32, 103), open(os.path.join(OUT, "bundle_3-2.json"), 'w', encoding='utf-8'), ensure_ascii=False)
    json.dump(roster(), open(os.path.join(OUT, "roster.json"), 'w', encoding='utf-8'), ensure_ascii=False, indent=1)
    print("fixture written to", os.path.abspath(OUT))


if __name__ == '__main__':
    main()
