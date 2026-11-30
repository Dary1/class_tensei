# 30 — Content formats (student folders, stages, private repo, bundles)

Status: design v1 (REQ-0002), **frozen interfaces I1 (bundle/result JSON), I3 (student folder), I4 (stage file)**.
All YAML is UTF-8, parsed by `Tensei.Content` (net8, YamlDotNet) on the server and in tools; Unity never parses
YAML — it receives the JSON bundle (§7). Every file has `schema: 1`. (proposed) throughout.

## 1. Where content lives

| Store | Location | Visibility | Contents |
|---|---|---|---|
| **Class repo** | Forgejo `class/tensei` (= this monorepo, D1/D7) | students + teacher | `content/students/<id>/…`, `content/rules/`, `content/test/`, `content/reference_cards/`, `content/default_unit/`, library extensions |
| **Private repo** | `~/class_tensei_state/private/` (git, dir 700, never pushed to Forgejo, D8) | teacher only | production stages, hidden cooldown table, price table, pipeline config |
| **Server state** | `~/class_tensei_state/server/` | server process | `tensei.db` (SQLite), `content-mirror/` (bare clone of the class repo), `waves/<wave_id>/{bundle,result}.json`, `avatars/`, `voice/`, `photos/` |

## 2. Student folder (I3) — `content/students/<id>/`

`<id>` = student id = Forgejo login, regex `^[a-z][a-z0-9_]{1,19}$` (romaji or `s07`; never a real name).
Nickname, reading, marker id, consent flags and first-day seat are **not** in the repo; they are in the server DB
(teacher-entered, 40-server §2) because they are the personal/consent data of spec 1.4/1.5.

```
content/students/mina/
  student.yaml          # avatar reference
  unit/unit.yaml        # unit data (name, stats, skill trigger + params, preview shape)
  unit/skill.lua        # cast(me)
  unit/card.md          # description template (Japanese)
  item/item.yaml        # item data (name, stat deltas, hooks, params)
  item/item.lua         # optional hooks
  item/card.md          # description template (Japanese)
  tests/test_*.lua      # student's own tests (gate 4)
  avatar/avatar.vrm     # only when avatar.source = vrm_file AND avatar.public: true (Git LFS) — REQ-0014
  art/{front,back,left,right}.png   # optional hand-drawn standing pictures for the piece sides
```

`student.yaml`
```yaml
schema: 1
id: mina
avatar:
  source: vroid_hub        # vroid_hub | vrm_private | vrm_file | none
  vroid_hub_model_id: "1234567890123456789"   # when vroid_hub (the student granted use to the teacher, spec 2.2)
  file: avatar/avatar.vrm  # when vrm_file
  public: true             # required with vrm_file: the class repo is visible to every student (spec 1.5)
# (proposed, REQ-0014) vrm_private = the VRM was handed to the teacher (drive / private channel) and lives only in the
# server state avatars/<id>.vrm (+ report); nothing avatar-related but this reference is in the class repo.
  pose:                    # optional (REQ-0018): the avatar's pose on the piece (the four prism walls)
    preset: wave           # stand | wave | point | cheer (default stand)
    expression: happy      # neutral | happy | angry | sad | relaxed | surprised (VRM only)
    bones:                 # optional: [x, y, z] degrees = local rotation on the VRM 1.0 normalized humanoid rig
      head: [0, 0, 6]      #   (rest = identity, avatar faces +Z, left arm along -X); bones: spine chest upperChest neck head
                           #   left/right Shoulder UpperArm LowerArm Hand UpperLeg LowerLeg; each angle -180..180
```

`unit/unit.yaml`
```yaml
schema: 1
name: 氷の魔導士ミナ                 # 1–20 chars
stats: { hp: 4, atk: 7, range: 5, speed: 4 }   # each 1–10, sum == rules.stat_budget (20)
skill:
  name: 氷の輪                       # 1–16 chars
  trigger: { kind: enemies_at_least, count: 3, range: 2 }   # 10-game-rules §6
  params:                            # name: ^[a-z][a-z0-9_]{0,23}$
    radius:   { type: cells,   value: 2 }
    power:    { type: power,   value: 120 }
    slow_pct: { type: percent, value: 40 }
    slow_sec: { type: seconds, value: 3 }
  preview: { shape: self_circle, radius: 2 }   # optional; drawn on the board (idle/preview), not used by the sim
```
Param types and ranges: `cells` 0.25–12, `power` 1–1000, `percent` 1–100, `seconds` 0.05–30, `count` 1–25,
`degrees` 0–359, `number` −1000–1000 (decimals ≤ 2). Preview shapes: `circle{radius}` (around self),
`self_circle{radius}`, `line{length,width}`, `cone{radius,angle}`, `none`.

`item/item.yaml`
```yaml
schema: 1
name: 疾風の靴                       # 1–16 chars
stats: { speed: 2, hp: -1 }          # omitted keys = 0; each −3…+3; sum of positives ≤ 4
hooks: [on_attack]                   # must equal the hook functions defined in item.lua (gate 1)
timer_sec: 5                         # required iff on_timer is listed (1–30)
params:
  power: { type: power, value: 30 }
```

`unit/card.md` (template; 20-lua-api §10)
```markdown
# {{unit.name}}
体力 {{value.hp}}・攻撃 {{value.atk}}・射程 {{value.range}}・速さ {{value.speed}}
## スキル「{{skill.name}}」 {{cooldown}}
敵が近くに集まったら、自分のまわり{{P.radius}}マスの敵に攻撃力の{{P.power}}%のダメージを与え、
{{P.slow_sec}}秒間{{P.slow_pct}}%の{{effect.slow}}をかける。
```
Item cards render `{{price}}` and must contain `{{author}}` (signature, spec 3.7) — the gate rejects an item card
without it.

## 3. Teacher-owned shared content (class repo)

| Path | Contents |
|---|---|
| `content/rules/rules.yaml` | `sim:` section = RulesConfig (§7.2) except the cooldown table; `economy:` start gold, reward formula, equip slots |
| `content/default_unit/` | 「見習い」 unit (10-game-rules §4) in the student-unit format, no item |
| `content/reference_cards/{skill_low,skill_mid,skill_high}/` | unit format + `anchor.yaml {level: 2 / 5 / 8}` (spec 2.4 基準カード) |
| `content/reference_cards/{item_low,item_mid,item_high}/` | item format + `anchor.yaml {level: 2 / 5 / 8}` |
| `content/test/test_rules.yaml` | `cooldown_seconds_all_levels: 6`, `test_enemies:` (`dummy` HP 10000 still, `dummy_boss` HP 30000 boss still, plus walking copies of the archetypes with ×0.8 HP) |
| `content/test/maps/*.yaml` | stage-file format with `groups: []`: `test_open`, `test_line`, `test_corner`, `test_fork` |
| `content/test/allies/<template>/` | fixed test allies (spec 4.3): `test_tank` (hp 9/atk 3/range 3/speed 5, taunt skill), `test_healer` (heal lowest_hp_pct), `test_slow` (circle slow), `test_dps` (single-target damage) |
| `content/test/waves/*.yaml` | public test waves (group lists) — never production stages |

## 4. Stage file (I4) — private `stages/<season>/<id>.yaml` (test maps reuse the format)

```yaml
schema: 1
id: "1-3"                 # ^[1-3]-[1-5]$ for production
act: 1
index: 3
wall: false               # true for x-5
name: 霧の街道
theme: forest             # forest | plains | snow | desert | castle | void  (Unity visual theme)
generator: { version: "1.0.0", seed: 1013, candidate: 2, report: "reports/1-3.json" }
map:
  rows:                   # exactly 18 strings of 18 chars, row 0 = board top; codes in 10-game-rules §2
    - "~~~~~~~~E~~~~~~~~~"
    # … 17 more
  lanes:
    - id: A               # ^[A-C]$
      cells: [[8,0],[8,1],[8,2]]   # [col,row] … ending on a T cell; 4-connected
temple_hp: 20             # optional, default rules
time_limit_s: 240         # optional, default last spawn + 120, cap 600
groups:                   # spawn groups, in file order
  - { at_s: 2.0, enemy: grunt, count: 8, interval_s: 1.5, lane: A, level: 1 }
  - { at_s: 20.0, enemy: archer, count: 2, interval_s: 2.0, lane: alternate, level: 1 }
```
Loader validation (core + pipeline): 18×18; one `E` on the outer ring outside the corner blocks; one 2×2 `T` not
touching the outer ring; keep-out cells all `~` (or `E`/`=` on the ring); every lane starts at `E`, ends on `T`,
only walks `E`/`=`/`T` (`=` cells may lie on the ring), 4-connected, no revisits; every `=` cell lies on a lane; enemies exist in rules;
`count` 1–60, `level` 1–20, `at_s` 0–480; act-1 stages have 1 lane, flyers only in act 3; walls have ≥ 1 boss.

## 5. Private repo layout (D8)

```
~/class_tensei_state/private/            (git, local only; backed up with the server state)
  README.md
  balance/cooldown_seconds.yaml          # levels: [10 increasing seconds] — values exist ONLY in the private repo (spec 3.8)
  balance/price_gold.yaml                # levels: [40, 70, 100, 140, 190, 250, 320, 400, 490, 600]
  pipeline/config.yaml                   # season id, seeds, difficulty curve, reference rosters (70-stage-pipeline)
  stages/<season>/manifest.yaml          # order 1-1…3-5, sha256 per file, generator version, created
  stages/<season>/<id>.yaml              # the 15 production stages
  stages/<season>/reports/<id>.json      # validator + balance report per stage
  stages/<season>/candidates/<id>/cand-<n>.yaml   # rejected/alternative candidates (teacher may swap before use)
```
The server reads it read-only from `Tensei:PrivateRepoPath`; a stage file is frozen once used (its sha256 is
stored with every wave). Students can never reach it: it is not in Forgejo, not served by any endpoint, and test
waves (40-server §9) use only `content/test/`.

## 6. Submitted vs approved (spec 2.3 last bullet)

| State | Meaning | How it is reached |
|---|---|---|
| `submitted` | merged into `main` of the class repo (passed gates, teacher merged) but not yet approved by the class | Forgejo push webhook → server ingests `content/students/<id>/unit` and `/item` separately |
| `approved` | used by the game | class vote in a presentation or re-presentation session (40-server §6) |
| `superseded` | an older approved revision | a newer revision was approved |
| `invalid` | failed server-side validation at ingest (should not happen after gates) | teacher sees it in admin |

- A **revision** = `(kind ∈ {unit, item}, commit sha, git tree id of the folder)`. A new revision row is created only
  when the tree id changes. The game loads files with `git show <commit>:content/students/<id>/<kind>/…`, so an
  approved revision is reproducible forever.
- Unit and item are approved independently. Avatar/art changes are not gameplay and apply on ingest.
- Before the first approval a student fields the default unit and has no item in the shop.

## 7. Sim bundle JSON (I1)

The single input of a simulation (`Simulation(SimBundle)`), produced by the server for production waves, test
waves and replays; parsed by `BundleJson` (Newtonsoft.Json 13.0.3 in .NET and Unity
`com.unity.nuget.newtonsoft-json` 3.2.1). All numbers in the sim part are integers except Lua param values.

### 7.1 Top level
```json
{
  "bundle_version": 1,
  "library_api": 1,
  "library_hash": "3f9a0c12d4e5b6a7",
  "core_commit": "4ffdee3",
  "mode": "prod",
  "wave_id": 42,
  "rules": { },
  "stage": { },
  "units": [ ],
  "items": [ ],
  "placements": [ {"unit": "mina", "x": 5230, "y": 8120, "facing": 90} ]
}
```
| Field | Type | Notes |
|---|---|---|
| `mode` | `"prod"` \| `"test"` | test bundles use test rules and never a production stage |
| `library_hash` | 16 hex | first 16 hex of SHA-256 over the sorted registry signature (names + param specs); Unity refuses to replay a different hash (fallback: 50-unity-client §5) |
| `stage` | object | the stage file (§4) as JSON (same keys) |
| `units` | array of UnitSpec | **sorted by `id`; array index = slot** |
| `items` | array of ItemSpec | sorted by `id`; only items equipped by someone |
| `placements` | array | one per unit; `x`,`y` in lu (server: `PxToLu`), `facing` 0–359; core does the snapping of 10-game-rules §2 |

### 7.2 `rules` (RulesConfig)
```json
{"ticks_per_second": 20, "stat_budget": 20, "stat_base_min": 1, "stat_base_max": 10,
 "stat_eff_min": 1, "stat_eff_max": 15,
 "stat_formula": {"hp": {"base": 100, "per": 50}, "atk": {"base": 5, "per": 3},
                  "range": {"base": 1000, "per": 250}, "speed": {"base": 32, "per": -2, "min": 8}},
 "revive_s": 12, "temple_hp": 20, "unit_hit_radius": 400,
 "level_scaling": {"hp_pct": 15, "atk_pct": 6},
 "enemies": {"grunt": {"ja": "小鬼兵", "hp": 120, "speed": 600, "range": 900, "atk": 8, "interval_s": 1.0,
             "def": 0, "leak": 1, "hit_radius": 250, "stops": true, "ranged": false, "boss": false,
             "flying": false, "splash": 0, "special": null}},
 "lua": {"instr_limit": 100000, "calls_limit": 64, "targets_limit": 200, "after_limit": 8,
         "log_limit": 3, "log_chars": 40, "source_max_bytes": 16384},
 "item_caps": {"stat_delta_min": -3, "stat_delta_max": 3, "stat_positive_sum_max": 4}, "equip_slots": 3}
```
`special` examples: `{"kind": "stun_pulse", "every_s": 10, "radius": 1500, "sec": 1.5}`,
`{"kind": "summon", "every_s": 15, "enemy": "grunt", "count": 4}`, `{"kind": "heal_pulse", "every_s": 3,
"radius": 2000, "amount": 15}`. Seconds fields are converted to ticks by the core (10-game-rules §3).

### 7.3 UnitSpec / ItemSpec
```json
{"id": "mina", "nickname": "ミナ", "name": "氷の魔導士ミナ", "revision": "4ffdee3:8a1b…",
 "default_unit": false,
 "stats": {"hp": 4, "atk": 7, "range": 5, "speed": 4},
 "equipped": ["ken", "mina"],
 "skill": {"name": "氷の輪", "trigger": {"kind": "enemies_at_least", "count": 3, "range": 2},
           "cooldown_ticks": 180, "params": {"radius": 2, "power": 120, "slow_pct": 40, "slow_sec": 3},
           "lua": "function cast(me) … end"}}
```
```json
{"id": "ken", "author_nickname": "ケン", "name": "疾風の靴", "revision": "4ffdee3:77c0…",
 "stats": {"hp": -1, "atk": 0, "range": 0, "speed": 2}, "hooks": ["on_attack"], "timer_sec": 0,
 "params": {"power": 30}, "lua": "function on_attack(me, t) … end"}
```
Additive (proposed, REQ-0004): `skill.preview` (the unit.yaml preview shape, for Unity idle/preview) and
`rules.lua.string_rep_max` (1000).
`cooldown_ticks` is resolved by the server from the voted level and the hidden table (prod) or the test rules (test).
Bundles of production waves are therefore never sent to student browsers.

## 8. Wave result JSON (`WaveResult`)
```json
{"wave_id": 42, "bundle_sha256": "…", "outcome": "win", "temple_hp": 17, "end_tick": 4321,
 "final_hash": "a1b2c3d4e5f60718", "checkpoints": ["…"],
 "placements": [{"unit": "mina", "x": 5230, "y": 8120, "facing": 90, "misplaced": false}],
 "units": [{"id": "mina", "damage": 1234, "healing": 0, "shield": 0, "taken": 300, "kills": 12,
            "downs": 1, "casts": 9, "lua_errors": 0, "mvp_score": 1534}],
 "mvp": "mina", "spawned": 40, "killed": 37, "leaked": 3,
 "log": [{"tick": 120, "kind": "lua_log", "unit": "mina", "text": "氷の輪！"}],
 "errors": [{"tick": 300, "unit": "ken", "script": "item:ken", "hook": "on_attack", "message": "…"}]}
```
- `damage` = HP actually removed (capped at the target's remaining HP), `healing` = HP actually restored,
  `shield` = damage absorbed by shields this unit cast, `taken` = HP lost by this unit.
- `mvp_score = damage + healing + shield + taken` (role-neutral: attackers, healers, shielders and tanks all count);
  `mvp` = highest score, ties → lower slot.
- `log` keeps kinds `lua_log, lua_warn, lua_error, down, revive, boss_kill, leak` (≤ 2000 entries).

## 9. Test-run request (web test environment, 40-server §9)
```json
{"student": "mina", "source": "branch", "ref": "mina/ice-ring", "map": "test_line", "wave": "grunts_10",
 "me": {"x": 5.5, "y": 8.0, "facing": 90}, "items": ["mina"], "allies": ["test_tank", "test_healer"],
 "allies_at": [{"x": 4.5, "y": 8.0}, {"x": 3.5, "y": 6.0}]}
```
`source` = `approved` | `main` | `branch`; positions in マス; the server builds a `mode: "test"` bundle.
