# 10 — Game rules (playable rule set)

Status: design v1 (REQ-0002). Everything not literally in 仕様書 is **(proposed)**.
Implemented by Track A (`core/Tensei.Core`); numbers marked "lever" live in `RulesConfig`
(§20) and can change without code changes. The sim is deterministic and uses no RNG (spec 3.6).

## 1. Coordinate systems and units

| Frame | Origin / axes | Unit | Used by |
|---|---|---|---|
| Board px | top-left of the board as players see the screen; +x right, +y down | px (continuous) | vision, Unity |
| Board mm | same | mm = px × `pitch_mm` (0.2854) | vision only |
| **Sim** | same | **lu** ("length unit"), integer; **1 cell = 1000 lu = 120 px** (≈ 34.25 mm on PN-HS501) | core, server, stage files |
| Grid | cell (col, row), 0-based, col = x, row = y; 18 × 18 cells | cell | stage files, UI |

- Board = 2160 px = 18 cells = 18000 lu. `lu = px × 25 / 3`; `px = lu × 0.12`.
- Conversion of a scan result: `x_lu = RoundHalfAwayFromZero(x_px × 25 / 3)` (same for y), done once by the
  server (`Tensei.Core.Units.PxToLu(double)`); from then on everything is integer. The physical pitch
  never enters the sim, so a different monitor (spec 5.2) only changes vision's `pitch_mm`.
- Cell of a point: `col = x_lu / 1000`, `row = y_lu / 1000` (integer division; x in [0, 18000)).
- **Heading** (piece facing, spec 4.4): integer degrees `facing` ∈ [0, 359], 0 = toward −y (top of the
  board), clockwise; identical to vision `heading_deg` rounded half-away and taken mod 360.
  Direction vector: `(dx, dy) = (Sin[f], −Cos[f])` with the integer table `Trig.Sin65536[0..359]`
  (`round(sin(deg)·65536)`, generated once and committed as constants).
- Students see lengths in **マス** (cells, decimals allowed, e.g. 2.5 マス) and times in **秒**.

## 2. Map (proposed)

18 × 18 cells per stage. A piece top (30 mm) fits in one cell (34 mm).

| Code | Name (JA) | Buildable | Notes |
|---|---|---|---|
| `.` | 草地 | yes | units may stand here |
| `#` | 岩・森・水 | no | decoration / blocks building |
| `~` | 外周 | no | **keep-out**: whole outer ring (row/col 0 and 17) and the 2×2 block in each corner (cells with col∈{0,1,16,17} and row∈{0,1,16,17}). Reason: vision coverage limit at the edges and the corner fiducials (vision-interface §2.2, §6). Lane cells (`=`) and the entrance `E` may lie on the ring; they are never buildable. |
| `=` | 道 | no | path cell |
| `E` | 入口 | no | exactly **one** per stage (spec 3.2), on the outer ring, not in a corner block |
| `T` | 神殿 | no | exactly one 2×2 block, not on the outer ring |

**Paths (resolves 3.11 「道の本数」, proposed).** One entrance; the road may fork into **lanes** that all end at
the temple. A lane is an orthogonal polyline of cell centres from the `E` cell to a `T` cell
(4-connected; consecutive cells differ by exactly one step). Lanes may share cells (fork/merge).

| Act | Lanes | Flying enemies |
|---|---|---|
| 1 (stages 1-1…1-5) | 1 | no |
| 2 (2-1…2-5) | 1 at 2-1, then 2 | no |
| 3 (3-1…3-5) | 2–3 | yes (§11) |

Rationale: one lane teaches the basics; forks create the "who covers which side" talk of spec 3.3 without
needing more pieces than the class has. Which lane an enemy takes is written in the stage file per spawn
group (`lane: A`, or `lane: alternate` = round-robin over the lanes in file order by spawn index); never random.

Path length `L_lane` = (number of cells − 1) × 1000 lu. An enemy's `progress` ∈ [0, L_lane] in lu; its position
is the exact integer interpolation along the polyline. Typical lane length: 35–60 cells.

**Placement.** A unit stands at its scanned point (lu, not snapped). If the cell under that point is not `.`
(or the point is off-board), the unit is moved to the centre of the nearest `.` cell (minimum squared
distance; ties → smaller row, then smaller col) and flagged `misplaced` (shown on the board and data pane).
Pieces can never overlap physically, so no further rule is needed.

## 3. Time

- **20 ticks per second** (`TicksPerSecond = 20`, not configurable). 1 tick = 50 ms.
- Seconds → ticks: `RoundHalfAwayFromZero(sec × 20)`, minimum 1 for positive durations.
- A wave lasts at most `time_limit_s` (stage file; default last spawn + 120 s; hard cap 600 s = 12000 ticks).

## 4. Units and the four stats (spec 3.4)

Each student has exactly one unit, always on the field (spec 3.2). Units never move (positions come from the pieces).

**Stat points (lever).** Budget **20 points** over four stats; each base stat 1…10. Items add −3…+3 per stat;
the effective point value is clamped to 1…15.

| Key | JA | Formula (p = effective points) | p=1 | p=5 | p=10 | p=15 |
|---|---|---|---|---|---|---|
| `hp` | 体力 | max HP = 100 + 50p | 150 | 350 | 600 | 850 |
| `atk` | 攻撃 | damage of a basic attack = 5 + 3p | 8 | 20 | 35 | 50 |
| `range` | 射程 | basic-attack range (lu) = 1000 + 250p | 1.25 マス | 2.25 マス | 3.5 マス | 4.75 マス |
| `speed` | 速さ | basic-attack interval (ticks) = max(8, 32 − 2p) | 1.5 s | 1.1 s | 0.6 s | 0.4 s |

A unit with no approved content yet uses the **default unit** 「見習い」 (5/5/5/5, skill = 1 target
`damage{power=200}` on `most_advanced`, cooldown level 5) so that the piece count always matches (spec 3.2).

## 5. Basic attack

- Every `interval` ticks, if not stunned/down, the unit attacks the **most advanced enemy** within `range`
  (spec 3.6) — selector `most_advanced` (§7). Damage = §9 with `power = 100`. Hits instantly (Unity draws a
  0.2 s projectile purely for show). If no enemy is in range the timer stays at 0 and the unit attacks on the
  first tick one is.
- At wave start and on revive the attack timer is 0 (attack immediately when a target appears).

## 6. Skill (spec 3.5)

| Item | Rule |
|---|---|
| Definition | `unit.yaml` (name, trigger, params, preview shape) + `skill.lua` function `cast(me)` (20-lua-api) |
| Cost | cooldown only; no shared energy (spec 3.5) |
| Cooldown | class vote level 1…10 (spec 3.8) → seconds via the **hidden** table `cooldown_seconds` (private repo, §20) |
| Wave start | cooldown starts **full** (spec 3.5): `cd_remaining = cooldown_ticks` |
| Each tick | `cd_remaining = max(0, cd_remaining − 1)` (also while stunned or while no target) |
| Firing | when `cd_remaining == 0`, not stunned, not down, and the **trigger** is satisfied → call `cast(me)`, then `cd_remaining = cooldown_ticks` |
| Revive | `cd_remaining = cooldown_ticks` again (proposed) |
| Error | a Lua error or limit breach disables the skill for the rest of the wave (20-lua-api §7) |

Triggers (declarative in `unit.yaml`, evaluated in C# every tick — cheap and deterministic):

| `trigger.kind` | Params | Satisfied when |
|---|---|---|
| `enemy_in_range` (default) | `range` (マス, default = unit range) | ≥ 1 enemy within range |
| `enemies_at_least` | `count` 2…10, `range` | ≥ count enemies within range |
| `boss_in_range` | `range` | a boss within range |
| `ally_hurt` | `pct` 10…99, `range` | an ally (incl. self) alive below pct % HP within range |
| `always` | — | always (buff/heal-over-time style skills) |

Library extensions may add triggers (20-lua-api §9).

## 7. Targeting (spec 3.6)

Defaults are fixed by spec: **enemy → nearest unit in range; unit → most advanced enemy**.
All selectors are total orders: primary key, then stable id ascending (enemy `spawn_id`, unit `slot`
= index of the student id in ascending order). Down units and dead enemies are never selected.

"Advance" = remaining distance to the temple: `L_lane − progress` for walkers, straight-line lu
distance to the temple centre for flyers; **most advanced = smallest remaining**.

| Selector | Side | Order (first = chosen) |
|---|---|---|
| `most_advanced` | enemies | smallest remaining distance |
| `least_advanced` | enemies | largest remaining distance |
| `nearest` | enemies / allies | smallest distance² to the caster |
| `farthest` | enemies / allies | largest distance² (within range) |
| `strongest` | enemies | largest max HP |
| `weakest` | enemies | smallest current HP |
| `boss` | enemies | bosses only, most advanced first |
| `ranged` | enemies | enemies with range ≥ 2000 lu, most advanced first |
| `lowest_hp_pct` | allies | smallest hp×1000/max_hp |
| `self` | allies | the caster |
| `all` | either | most advanced (enemies) / slot order (allies) |

Enemy default: nearest living unit within the enemy's range; ties → lower slot (spec 3.6). A **taunt** (§8) overrides
it — **deviation from 仕様 3.6, ratified by the user 2026-11-23** (default on). Rules switch `target_override_effects`
(`content/rules/rules.yaml`, §20; default `true`): `false` = strict spec 3.6 — enemies always attack the nearest unit in
range; `taunt` is still applied as a status (visible, `h:has("taunt")`) but changes no target (REQ-0017).

## 8. Status effects (proposed)

| Key | JA | On | Effect | Stacking |
|---|---|---|---|---|
| `slow` | スロー | enemy | move speed × (100 − pct)/100 | instances kept; effective = **max** pct |
| `stun` | スタン | enemy, unit | no move, no attack, no cast (cooldowns still tick) | remaining = max(remaining, new) |
| `shield` | シールド | unit | absorbs damage before HP | instances add; total ≤ max HP; consumed oldest first |
| `dot` | 継続ダメージ | enemy | `power`% of the caster's ATK every 1 s | independent instances |
| `hot` | 継続回復 | unit | heal every 1 s | independent |
| `buff` | 強化 | unit | +pct % to `atk` (damage), `speed` (interval ÷), or `range` | per stat: sum of instances, cap +100 % |
| `weaken` | 弱体 | enemy | its attack damage × (100 − pct)/100 | effective = max pct |
| `mark` | 弱点 | enemy | damage taken × (100 + pct)/100 | effective = max pct |
| `taunt` | 挑発 | enemy | targets the taunter while the taunter is alive and within the enemy's range — deviation from 仕様 3.6 (ratified by the user 2026-11-23), off with `target_override_effects: false` (§7) | latest application wins |
| `knockback` | ノックバック | enemy | instant: progress −= cells×1000 (≥ 0); flyers moved back along their line | — |

Each entity holds ≤ 8 instances per key (oldest dropped). Durations are in ticks; an instance applied at tick t
with duration d expires at the start of tick t + d. Periodic effects fire at t+20, t+40, … while active.
Bosses: stun becomes `slow 50%` for half the duration; slow pct is capped at 30; immune to knockback and taunt.

## 9. Damage and healing (integer, fixed order of operations)

```
raw     = atk_eff * power / 100                       // atk_eff includes buffs: atk * (100+buff)/100
after   = raw * (100 - def) / 100                     // def: enemy armour %, units have def 0
marked  = after * (100 + mark) / 100
final   = max(1, marked)                              // integer division (floor) at every step
weaken applies to enemy attacks: final_enemy = max(1, enemy_atk * (100 - weaken) / 100)
shield absorbs first; HP never below 0; heal = min(amount, max_hp - hp)
power-based heal/shield/hot = atk_eff * power / 100; pct-based = target.max_hp * pct / 100
```

**Area shapes** (spec 3.3 examples; caster at C, entity centre at E, entity hit radius `hr`, units have hr = 400):
circle `|E−At|² ≤ (r+hr)²`; self_circle = circle at C; line along unit vector d (Trig table, ×65536):
`along = dot(E−C, d)/65536`, `across = |cross(E−C, d)|/65536`, inside iff `−hr ≤ along ≤ len+hr` and
`across ≤ w/2 + hr`; cone: `|E−C| ≤ r+hr` and `dot(E−C, d) ≥ Isqrt(|E−C|²) × Cos65536[angle/2]`
(the cone test uses the centre only). All in lu with `long` arithmetic.

**How each spec 3.3 conversation is achievable:** tank takes ranged fire — place the high-HP unit closest to the
lane so it is the "nearest unit in range" (+ `taunt`), healer within `heal` range; slow + AoE — `slow` on
`self_circle`/`circle` + an ally's `circle` damage; long-cooldown boss killer — selector `boss` + high `power`,
allies use `most_advanced` on minions; line skill — `line` shape along `facing` (the piece's heading), so the
spot on a straight lane matters; self-centred circle at a round corner — `self_circle`, with a healer whose
range covers it.

## 10. Down and revive (spec 3.6)

A unit at 0 HP goes **down**: it cannot act or be targeted; statuses are cleared. After **12 s** (lever
`revive_s`) it revives at full HP in place with its skill on full cooldown. Healing cannot revive; the effect
`hasten_revive` shortens the timer. Nothing about down/HP carries to the next day.

## 11. Enemies (proposed)

| id | JA | HP | speed (lu/s) | range (lu) | atk / interval | def % | leak | hit r (lu) | behaviour |
|---|---|---|---|---|---|---|---|---|---|
| `grunt` | 小鬼兵 | 120 | 600 | 900 | 8 / 1.0 s | 0 | 1 | 250 | stops while a unit is in range |
| `runner` | 斥候 | 70 | 1200 | 900 | 5 / 0.8 s | 0 | 1 | 200 | never stops (attacks while moving) |
| `brute` | 重装兵 | 420 | 400 | 1000 | 18 / 1.5 s | 30 | 2 | 350 | stops |
| `archer` | 弓兵 | 90 | 600 | 3500 | 10 / 1.5 s | 0 | 1 | 250 | ranged; stops |
| `mage` | 魔導士 | 110 | 500 | 3000 | 12 / 2.0 s, splash r=1000 | 0 | 1 | 250 | ranged AoE; stops |
| `shaman` | 祈祷師 | 100 | 500 | 2500 | heals enemies in r=2000 by 15 every 3 s | 0 | 1 | 250 | support; stops while a unit is in range |
| `flyer` | 飛竜の子 | 80 | 900 | 900 | 6 / 1.0 s | 0 | 1 | 250 | act 3; flies straight from `E` to the temple centre; never stops |
| `boss_gate` | 門番 (1-5) | 4000 | 300 | 1200 | 45 / 2.0 s; every 10 s stuns units within 1500 lu for 1.5 s | 20 | 10 | 600 | boss; never stops |
| `boss_dragon` | 黒竜 (2-5) | 7000 | 350 | 4000 | 30 / 2.5 s, splash r=1500 | 10 | 10 | 700 | boss; ranged; never stops |
| `boss_lord` | 魔王 (3-5) | 12000 | 300 | 2500 | 50 / 2.0 s; every 15 s summons 4 `grunt` at its position | 25 | 20 | 700 | boss; never stops |

- **Movement** (integer): `v = speed × (100 − slow) / 100` lu/s; each tick `acc += v; step = acc / 20;
  acc %= 20; progress += step` (no float, exact over time). Flyers advance the same `step` along their straight
  line (position = E + (T−E) × flown / total, integer division).
- **Level scaling** (spawn group `level` L ≥ 1, lever): `hp = base × (100 + 15(L−1)) / 100`,
  `atk = base × (100 + 6(L−1)) / 100`; speed/range unchanged.
- "Stops": while its chosen target exists it does not advance. Leaking: an enemy whose progress reaches
  `L_lane` (flyer: reaches the temple centre) is removed and deals `leak` damage to the temple.
- Summoned enemies spawn at the summoner's progress on the same lane.

## 12. Temple, win and loss (resolves 3.11 「神殿の耐久力」, proposed)

- **Temple HP = 20** at the start of every wave (lever, per stage overridable `temple_hp`). Nothing carries over.
- **Loss**: temple HP ≤ 0 → wave ends immediately.
- **Win**: all spawn groups done, no enemy alive, temple HP > 0.
- **Time limit**: at `time_limit_s` every remaining enemy leaks at once; then win/loss is evaluated.
- Rationale: 20 makes one boss leak (10) survivable once on act 1, and 20 small leaks a clear signal.

## 13. Gold and items (resolves 3.11 「アイテムとゴールドの詳細」, proposed)

| Topic | Rule |
|---|---|
| Who earns | **every student the same amount** per wave (absent students too: their unit fought). No kill bounties (spec 3.2: no forced roles; supports are not punished) |
| Amount (lever) | win: `100 + 20(n−1)` gold for stage number n = 1…15 (1-1 → 100, 2-1 → 200, 3-5 → 380); loss: `floor(win×0.3 / 10)×10` (1-1 → 30, 3-5 → 110) |
| Start | 100 gold when the account is created |
| Shop | every **approved** item of every student (incl. one's own). Price = class vote level → `price_gold` table (private repo, lever): L1…L10 = 40, 70, 100, 140, 190, 250, 320, 400, 490, 600 |
| Ownership | at most one copy of each item per student; bought items are kept forever; no selling |
| Equip | **3 slots**; equip/unequip any owned item freely, except between scan start and wave publication (locked) |
| Effect | item `stats` deltas (each −3…+3, sum of positive deltas ≤ 4) + optional Lua hooks (20-lua-api §4) |
| Signature | every item shows 「作：<author nickname>」 on its card, in the shop and in the data pane (spec 3.7) |
| Revisions | a re-approved item keeps its owners; its new stats/hooks apply from the next wave; a price change does not refund |
| Expected flow | total income over 15 straight wins ≈ 3600 gold → roughly 8–12 purchases per student over the semester |

## 14. Stages and progression (spec 3.9)

- 15 stages `1-1 … 3-5` (3 acts × 5). **Stages x-5 are walls**: boss + highest difficulty of the act.
- Stages are generated **before** the semester (70-stage-pipeline) and never adapted to the class roster.
- "Stage changes every time" = no two stages share map or wave script; the board shows the *next* stage's map
  (terrain, lanes, entrance, temple, wall badge) from the end of the previous wave so students can place pieces
  during breaks (spec 3.2). Enemy composition is never shown in advance (spec 3.9 last bullet).
- **One wave per school day** at the configured time (default 12:00, 40-server §8). One wave = one attempt at the
  current stage.
- **Win** → next stage the next school day. **Loss** → the same stage, identical, the next school day (proposed:
  identical so that the class can learn and re-place).
- **3 consecutive losses on the same stage** → a re-presentation request is opened (spec 2.3/3.9;
  40-server §6.6). The loss counter resets to 0 when the re-presentation session is applied or the stage is won.
- **Clearing 3-5** → the game is cleared (spec 1.3); the ending plays after the result screen (50-unity §7).

## 15. What carries across days

| Carries | Does not carry |
|---|---|
| gold, owned items, equipped items | unit HP, down state, statuses, cooldowns |
| approved unit/item revisions and voted levels | temple HP |
| current stage, consecutive-loss counter | Lua globals/state (fresh per wave) |
| records, logs, MVP history | |

## 16. Tick order (normative)

For tick t = 0, 1, 2, …:
1. **Spawns** due at t (group order in the file, then index in the group); summons queued last tick.
2. **Expire** status instances; fire periodic `dot`/`hot`; revive timers; `cd_remaining` decrement.
3. **Deferred Lua callbacks** (`me:after`) due at t, in scheduling order.
4. **Units** in slot order: skill (trigger check → `cast`) then basic attack.
5. **Enemies** in spawn_id order: special abilities, target acquisition, attack or move.
6. **Resolve deaths**: enemies with hp ≤ 0 removed (kill credit = last damage source), units with hp ≤ 0 go down;
   item hooks `on_kill`/`on_down` fire here in slot order.
7. **Leaks** in spawn_id order → temple HP; then loss/win/time-limit checks.
8. If `t % 20 == 19`: checkpoint hash (§17).

Effects apply immediately when called; entities with hp ≤ 0 are skipped by selectors for the rest of the tick.

## 17. Determinism rules (normative for Track A and library PRs)

- No `float`/`double` in sim state or sim arithmetic; no `System.Random`, `DateTime`, `Guid`, `GetHashCode`,
  `Dictionary`/`HashSet` enumeration, LINQ `OrderBy` on unstable keys, parallelism or static mutable state.
- Square roots: `Isqrt(long)` (integer floor). Angles: the committed `Trig.Sin65536` table.
- Lua numbers are doubles; values entering the sim from Lua are converted by `RoundHalfAwayFromZero` at the API
  boundary (seconds → ticks, マス → lu, percent → int). `math.random`, `math.randomseed`, `os`, `io`, `load*`
  are removed (20-lua-api §6). Lua table iteration in MoonSharp follows insertion order (verified).
- **State hash**: FNV-1a 64 over a canonical little-endian byte stream: tick, temple HP, then each unit in slot
  order (slot, hp, down_timer, cd_remaining, attack_timer, shield total, status instances sorted by (key, expiry)),
  then each live enemy in spawn_id order (spawn_id, archetype index, lane, progress, x, y, hp, statuses).
  Checkpoint k (every 20 ticks) = FNV-1a 64 of (checkpoint k−1 ‖ state bytes). Final hash = last checkpoint
  after the end tick. Hex string `"%016x"`.

## 18. Core public API (frozen for C, D, E, F)

```csharp
namespace Tensei.Core {
  public sealed class SimBundle { /* mirrors bundle JSON, 30-content-format §7 */ }
  public static class BundleJson { public static SimBundle Parse(string json); public static string Write(SimBundle b); }
  public sealed class Simulation : IDisposable {
    public Simulation(SimBundle bundle);
    public int Tick { get; }                       // next tick to run
    public SimPhase Phase { get; }                 // Running | Won | Lost
    public void Step();                            // run exactly one tick
    public IReadOnlyList<SimEvent> DrainEvents();  // events since the last drain, in emission order
    public SimView View { get; }                   // read-only snapshot (units, enemies, temple, statuses)
    public string CheckpointHash { get; }          // last checkpoint, "%016x"
    public WaveResult Result { get; }              // non-null once Phase != Running
    public static WaveResult RunToEnd(SimBundle b); // headless; used by server, tools, tests
  }
}
```
**Additive API (proposed, REQ-0004):** `Simulation(SimBundle, IScriptHost)` (explicit script host; the
one-argument constructor finds `Tensei.Library.LuaScriptHost` by assembly name and throws if the bundle has Lua but
the library is absent), `Simulation.World` (`SimWorld`, library-facing, not frozen), `Simulation.RunToEndInstance()`,
`BundleJson.Sha256(b)` (= `bundle_sha256`), `WaveResultJson.Parse/Write`, `Units.PxToLu/CellsToLu/SecondsToTicks`,
`Trig.Sin65536/Cos65536`. `SimEvent` fields: `tick, kind, src, dst` (entity refs `"u<slot>"`/`"e<spawn_id>"`/`"temple"`),
`amount, status, duration, effect, shape, enemy_type, x, y, boss, unit, script, hook, text`. Skill params and
fractional seconds/cells travel as exact decimals in the bundle DTOs.
`WaveResult` = 30-content-format §8. `SimEvent` kinds (JSON names as in §8 `log` and Unity effects):
`spawn, attack, skill_cast, effect, damage, heal, shield, status_on, status_off, down, revive, kill, leak,
summon, lua_log, lua_warn, lua_error, wave_end`. Each carries `tick` and the ids involved; `skill_cast` and `effect` carry
the resolved shape (`circle{x,y,r}`, `line{x,y,dir,len,w}`, `cone{x,y,dir,r,angle}`) so Unity can draw it.

## 19. Worked examples

**Stats.** ミナ allocates hp 4 / atk 7 / range 5 / speed 4 (= 20): HP 300, ATK 26, range 2250 lu (2.25 マス),
interval 24 ticks (1.2 s) → 21.7 damage/s from basic attacks. With item 「疾風の靴」 (speed +2, hp −1):
speed p=6 → 20 ticks (1.0 s), hp p=3 → 250.

**Skill.** 氷の輪: `trigger enemies_at_least{count=3, range=2}`; `cast`: every enemy in `self_circle{radius=2}`
takes `damage{power=120}` and `slow{pct=40, sec=3}`. Cooldown vote level 4 → a hidden number of seconds from the private table (never written in the class repo).
Damage per enemy = 26×120/100 = 31; a level-1 grunt (120 HP) at 600 lu/s moves 360 lu/s while slowed, so it
stays ~3.3 s longer inside a 2-マス circle — the "ダマにする" of spec 3.3 for the AoE ally next to her.

**Mitigation.** A brute (def 30) hit by ATK 35 with `mark 20`: 35×100/100 = 35 → 35×70/100 = 24 →
24×120/100 = 28 damage.

**Stage.** 1-1: one lane of 42 cells (41000 lu), 3 groups (8 grunts @1.5 s, 6 grunts + 2 archers @1.2 s,
10 grunts @1.0 s), level 1, temple 20. A placement-agnostic reference roster wins with ≥ 18 temple HP (pipeline
target band, 70-stage-pipeline §5). Win → every student +100 gold; loss → +30 and 1-1 again tomorrow.

**Re-presentation.** 2-5 lost Mon, Tue, Wed → request opened Wed after the wave; the teacher holds the
session Thu; values apply from Fri's wave; the counter restarts at 0.

## 20. Balance levers (`RulesConfig`, defaults; server sends them inside every bundle)

| Lever | Default | Where |
|---|---|---|
| `stat_budget`, base min/max, effective clamp | 20, 1/10, 1/15 | `content/rules/rules.yaml` (public, teacher-owned) |
| stat formulas (base + per-point) | §4 | `content/rules/rules.yaml` |
| `revive_s` | 12 | `content/rules/rules.yaml` |
| `temple_hp` | 20 | `content/rules/rules.yaml`, stage override |
| enemy archetype table, level scaling 15 %/6 % | §11 | `content/rules/rules.yaml` |
| `cooldown_seconds[1..10]` (hidden) | 10 strictly increasing whole seconds, level 1 ≥ 3 s, level 10 ≤ 45 s — **values only in the private repo** (spec 3.8; the earlier draft values in git history are retired, the production table was regenerated, REQ-0008) | `private/balance/cooldown_seconds.yaml` |
| `price_gold[1..10]` | 40, 70, 100, 140, 190, 250, 320, 400, 490, 600 | `private/balance/price_gold.yaml` |
| gold rewards win/loss, start gold | §13 | `content/rules/rules.yaml` |
| equip slots, item delta caps | 3, ±3, Σ+ ≤ 4 | `content/rules/rules.yaml` |
| Lua limits | 20-lua-api §5 | `content/rules/rules.yaml` |
| `target_override_effects` — effects may override the enemy target rule (taunt); deviation from 仕様 3.6 ratified by the user 2026-11-23, `false` = strict spec | `true` | `content/rules/rules.yaml` |
| test-env cooldown (public) | 6 s for every level | `content/test/test_rules.yaml` |

Changing a lever changes the bundle, never past results (each stored wave keeps its own bundle).

## 21. Implementation clarifications (proposed, REQ-0004)

Points the text above left open, fixed by the core implementation (`core/Tensei.Core`) and its tests:

| Topic | Rule as implemented |
|---|---|
| "within range" | every range test (basic attack, enemy targeting, triggers, selectors with `range`) counts an entity if its **hit radius touches** the range circle: `|E−C|² ≤ (range + hr)²` (units hr = `unit_hit_radius` 400, enemies per archetype). Without this a grunt (range 900) could never reach a unit standing next to the lane (1000 lu). |
| Timers | cooldowns and attack timers are decremented at step 2 / step 4 of every tick **including tick 0 and the revive tick**, so a skill with `cooldown_ticks = C` first fires at tick C−1 and then every C ticks; basic attacks fire every `interval` ticks exactly. |
| Periodic `dot`/`hot` | fire at applied+20k ticks **including the expiry tick** (fire, then expire), so `sec = 3` gives 3 ticks of effect. `dot` stores raw damage per second (caster ATK × power / 100 at application); def and mark apply at each tick. |
| Boss stun | the converted `slow 50 %` is exempt from the 30 % boss slow cap (otherwise the stun rule would be void). |
| `alternate` lanes | round-robin by the enemy's index **within its group**. |
| Summons | spawn at step 1 of the next tick at the summoner's lane progress (same lane; flyers/stationary summoners: same position); get the next spawn ids. |
| Specials | an archetype special fires every `every_s` after spawn; the timer runs while stunned, firing needs "not stunned". `shaman` has atk 0 (heals only). |
| Win / time limit | a stage with no spawn groups is won at tick 0. At the time limit every remaining enemy leaks, then win iff temple HP > 0. |
| Hash stream | per unit also `x, y, facing`; per enemy also `move_acc, attack_timer, special_timer`; statuses as `(key, expiry, value, stat, src kind, src id)` sorted by (key, expiry, insertion). Full layout in `SimWorld.StateHash`. A checkpoint is also taken on the end tick, so `final_hash` = last checkpoint. |
| Selectors | ties → spawn id / slot ascending; ally `nearest`/`farthest` exclude the caster; `self` = caster if alive; `down` = down allies in slot order. |
| Enemy damage via effects | `DealDamage(enemy → unit, power)` = `enemy atk × power / 100`, then weaken, then max(1). Shields absorb oldest first and credit `shield` to the shield's caster; `on_hurt` gets the HP actually lost. |
| Hostile values | out-of-range bundle numbers saturate (seconds, cells, counts ≤ 1000 per group, time limit ≤ 600 s) instead of throwing; validation (30 §4) rejects them earlier. |
| Units | `PxToLu` is the only floating-point code in the core (boundary, server side); enforced by an IL scan test together with the bans of §17. |
