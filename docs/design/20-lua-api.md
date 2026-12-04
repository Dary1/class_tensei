# 20 — Student Lua API, sandbox, tests, library extensions

Status: design v1 (REQ-0002), **frozen interface I2** for Tracks A (implements), D (fixture content, gates),
F (guides). Runtime: **MoonSharp 2.0.0** (D3; spike in REQ-0002). Everything below is (proposed) unless it
quotes 仕様書. Student-facing names are Japanese in the generated handout (§11); code identifiers are English.

## 1. Files a student writes (see 30-content-format §2 for the folder)

| File | Purpose | Required |
|---|---|---|
| `unit/skill.lua` | defines global `cast(me)` — what happens when the skill fires (spec 3.5) | yes |
| `item/item.lua` | defines any of the item hooks of §4 | no (an item may be stats only) |
| `tests/*.lua` | `test_*` functions using the test API (§8; spec 4.5 「生徒自身が書く、効果のテスト」) | yes (gate 4) |

Globals available in every script: `me` is passed as argument; `P` = the script's params table from the YAML
(read-only; writing raises an error). Script-level locals/globals persist for the whole wave (fresh every wave).

Example `skill.lua`:
```lua
-- 氷の輪: 自分のまわりの敵にダメージとスロー
function cast(me)
  local foes = me:area("self_circle", { radius = P.radius })
  me:damage(foes, { power = P.power })
  me:slow(foes, { pct = P.slow_pct, sec = P.slow_sec })
  me:log("氷の輪！")
end
```

## 2. Handles (read-only views; numbers are Lua numbers)

| Field | Unit handle | Enemy handle |
|---|---|---|
| `kind` | `"unit"` | `"enemy"` |
| `id` | student id (string) | spawn id (integer) |
| `name` | unit name | archetype JA name |
| `type` | — | archetype id (`"grunt"`, …) |
| `nickname` | owner's nickname | — |
| `hp`, `max_hp` | current/max HP | current/max HP |
| `atk` | current ATK incl. buffs | — |
| `range` | basic-attack range in マス | — |
| `interval` | basic-attack interval in 秒 | — |
| `x`, `y` | position in マス (cell units, 3 decimals) | same |
| `facing` | degrees, 0 = board top, clockwise | — |
| `alive` | false while down | true until removed |
| `is_boss`, `is_ranged` | — | booleans |
| `remaining` | — | distance to the temple in マス |
| `:has(status)` | true if the status key is active | same |

## 3. Finding targets

| Call | Returns |
|---|---|
| `me:find(selector, opts)` | Lua array of handles, sorted by the selector (10-game-rules §7), at most `opts.count` (default 1, max 25) |
| `me:first(selector, opts)` | the first handle or `nil` |
| `me:area(shape, opts)` | Lua array of handles inside the shape, enemies in `most_advanced` order, allies in slot order |

Common opts: `range` (マス, default `me.range`), `side` = `"enemy"` (default) | `"ally"` for selectors/shapes
valid on both sides. Built-in selectors: `most_advanced, least_advanced, nearest, farthest, strongest,
weakest, boss, ranged, lowest_hp_pct, self, all, down` (`down` = down allies, only meaningful for
`hasten_revive`). Shapes (geometry in 10-game-rules §9; entities count if their hit radius touches the shape):

| Shape | Opts | Meaning |
|---|---|---|
| `circle` | `at` = handle or `{x=, y=}` (マス), `radius` 0.5…5 | circle around a point/target |
| `self_circle` | `radius` 0.5…5 | circle centred on me (spec 3.3 「円形自分中心範囲」) |
| `line` | `dir` = `"facing"` (default) / handle / degrees, `length` 1…12, `width` 0.5…3 (default 1) | rectangle from me (spec 3.3 「直線スキル」) |
| `cone` | `dir`, `radius` 1…6, `angle` 10…180 | fan from me |
| `all` | — | every entity of that side on the board |

## 4. Hooks

| Hook | Script | When | Args |
|---|---|---|---|
| `cast(me)` | skill | skill fires (cooldown 0 + trigger, 10-game-rules §6) | `me` = own unit |
| `on_wave_start(me)` | item | tick 0, slot order | holder |
| `on_attack(me, target)` | item | after each basic-attack hit of the holder | target enemy |
| `on_skill(me)` | item | after the holder's `cast` returned | — |
| `on_hurt(me, attacker, amount)` | item | first time the holder takes damage in a tick | enemy (may be nil for splash), HP lost |
| `on_kill(me, enemy)` | item | an enemy whose kill credit is the holder died (step 6) | enemy handle (hp 0) |
| `on_down(me)` / `on_revive(me)` | item | holder goes down / revives | — |
| `on_timer(me)` | item | every `timer_sec` (item.yaml, 1…30 s) from tick 0 | — |

An item's hooks run as the **holder** (`me` = the unit that equipped it); every holder gets its own script
instance (own state). Hooks are not called while the holder is down, except `on_down`/`on_revive`.

## 5. Effects (all `me:<effect>(targets, opts)`; `targets` = handle or array; returns number affected)

| Effect (JA) | Side | Opts and allowed range | Notes |
|---|---|---|---|
| `damage` ダメージ | enemy | `power` 1…1000 (% of my ATK) | 10-game-rules §9 |
| `dot` 継続ダメージ | enemy | `power` 1…300 per 秒, `sec` 0.5…10 | |
| `heal` 回復 | ally | `power` 1…1000 **or** `pct` 1…100 (% of target max HP) | |
| `hot` 継続回復 | ally | (`power` 1…300 or `pct` 1…20) per 秒, `sec` 0.5…10 | |
| `shield` シールド | ally | `power` 1…1000 or `pct` 1…100, `sec` 0.5…15 | |
| `slow` スロー | enemy | `pct` 1…80, `sec` 0.5…10 | bosses capped at 30 % |
| `stun` スタン | enemy | `sec` 0.25…5 | bosses: slow 50 % for half |
| `knockback` ノックバック | enemy | `cells` 0.25…3 | bosses immune |
| `buff` 強化 | ally | `stat` = `"atk"`/`"speed"`/`"range"`, `pct` 1…100, `sec` 0.5…15 | |
| `weaken` 弱体 | enemy | `pct` 1…80, `sec` 0.5…10 | enemy attack down |
| `mark` 弱点 | enemy | `pct` 1…100, `sec` 0.5…10 | damage taken up |
| `taunt` 挑発 | enemy | `sec` 0.5…10 | they target **me** — deviation from 仕様 3.6 (enemies target the nearest unit), ratified by the user 2026-11-23; with the rules switch `target_override_effects: false` the status is applied but changes no target (10-game-rules §7) |
| `cleanse` 浄化 | ally | — | removes `stun` |
| `hasten_revive` 復活を早める | ally (down) | `sec` 1…12 | use with `me:find("down", {side="ally", range=…})` |
| `cooldown_cut` クールダウン短縮 | ally | `pct` 1…50 | of the **remaining** cooldown; never reveals seconds |

Other calls: `me:after(sec, fn)` (0.05…30 s; ≤ 8 pending per script; `fn` runs at step 3 of the tick, 10-game-rules §16),
`me:log(text)` (≤ 40 characters, ≤ 3 per hook call; shown in the data-pane log and the personal log),
`me:now()` (seconds since wave start). Effects on the wrong side affect nobody (count 0, no error).

**Value limits.** Out-of-range numbers are **clamped** and a `lua_warn` event is recorded (shown in the test
environment and the student's personal log); a non-number where a number is required is an error.
**Numbers from Lua (REQ-0030).** Every Lua number that enters the library goes through one conversion point
(`Tensei.Library.Lua.LuaNumbers`): `inf`, `-inf` and `nan` (what dividing by zero gives) are a runtime error naming the
call and the argument, with the hint 「割る数が 0 になっていないか確かめてください」; finite values outside a documented
range are clamped as above (huge ones too); a parameter without a documented range whose value does not fit the int
field is an error; nothing is converted with a plain float→int cast. `me:log(number)` shows ≤ 2 decimals, from 1e13 on
"1E+17", and Infinity / -Infinity / NaN as text. Standard functions that take an integer (string.sub/byte/char/rep/
find/match/gsub, table.insert/remove/concat/unpack, unpack, select, tonumber's base, bit32, string.format %d %i %u %o
%x %X %c) refuse inf / nan with the same message and take a finite value beyond the int range as the nearest int; a
decimal literal too large for a double (`1e999`) is a load error 「数が大きすぎます」 (Unity's Mono refuses it, CoreCLR
would read infinity).
**Numbers as text, the same on every runtime (REQ-0031).** The interpreter is MoonSharp 2.0.0.0 built from vendored,
patched source (`core/MoonSharp~`, changes in its `TENSEI-PATCHES.md`); server, gates and cabinet load the same DLL, and
nothing a script can observe depends on the .NET runtime or its culture: `tostring(x)`, `"" .. x`, `%s`,
`table.concat` and `error(x)` print Lua 5.2's `"%.14g"` (`1/3` → `0.33333333333333`, `1e15` → `1e+15`, `-0.0` → `-0`;
±infinity / nan as `Infinity` / `-Infinity` / `NaN`); `string.format` follows C printf for `%d %i %u %o %x %X %c %e %E
%f %g %G` with every flag, correctly rounded (ties to even); `tonumber`, arithmetic on numeric strings and literals use
Lua 5.2's grammar (C-locale spaces, hex incl. `0x1p4`, no `inf`/`nan`, a value too large for a double is not a number),
correctly rounded; `tonumber(s, base)` takes bases 2–36; `bit32` reduces operands modulo 2^32 and follows the Lua 5.2
manual (shifts of 32 or more give 0, results unsigned); `<` on strings and `table.sort` compare code units (C locale),
`table.sort` runs one fixed algorithm (CoreCLR's introsort); `string.upper/lower` and the pattern classes `%a %l %u %w
%p …` are ASCII (C locale); identifiers may contain letters of Unicode 15.0 (fixed tables); `pairs` follows insertion
order (a key set to nil keeps its place until a new key is inserted). Proven by the probe `tests/lua_probe` (≈10 000 cases,
expected results computed without .NET) on CoreCLR, Unity EditMode and the Linux player, and by golden
`l08_text_branching`.
Items get tighter caps for frequent hooks:

| Hook | power cap (damage/dot/heal/hot/shield) | control effects |
|---|---|---|
| `cast`, `on_wave_start` | table above | table above |
| `on_timer` | 300 | `stun` ≤ 1 s |
| `on_kill`, `on_skill`, `on_down`, `on_revive` | 200 | `stun` ≤ 1 s |
| `on_attack`, `on_hurt` | 50 | `slow` ≤ 30 %, no `stun`, no `knockback` |

Execution limits (levers in `rules.yaml`): **100 000 VM instructions per hook call**, ≤ 64 effect/selector calls
per hook call, ≤ 200 target applications per hook call, script source ≤ 16 KB, `string.rep` result ≤ 1000 chars.

## 6. Sandbox (normative for Track A)

- One `MoonSharp.Interpreter.Script` per (unit skill) and per (item, holder), created at wave start with
  `CoreModules.Preset_HardSandbox | CoreModules.Coroutine`; then the setup chunk captures `coroutine.yield`
  into a local dispatcher and sets `coroutine = nil`.
- Hook calls go through a **persistent coroutine** (`__loop(f, ...)` yields results) with
  `Coroutine.AutoYieldCounter = 100000` set before every resume; `CoroutineState.ForceSuspended` after a resume =
  limit exceeded. Spike: ~3.5 µs per call (Release, .NET 8) vs ~80 µs when a coroutine is created per call.
- Globals left (from the HardSandbox list `_G,_MOONSHARP,_VERSION,assert,bit32,collectgarbage,error,ipairs,math,
  next,pack,package,pairs,print,select,string,table,tonumber,tostring,type,unpack`): remove `_MOONSHARP`,
  `collectgarbage`, `package`; `print` → no-op in waves, captured output in tests.
  `math`: keep `abs, ceil, floor, fmod, huge, max, min, modf, pi, sqrt` only (IEEE-exact); `string.rep` capped.
- Userdata: only proxy classes (`LuaUnit`, `LuaEnemy`, `LuaMe`) registered explicitly; no C# type is reachable
  from Lua (`UserData.RegistrationPolicy = Explicit`).
- Scripts are compiled once per wave (≈ 1–2 ms each; ≤ 100 scripts per wave).

## 7. Error behaviour

| Case | Effect in the wave | Reported |
|---|---|---|
| syntax error at load | script disabled from tick 0 (skill never fires / item hooks never run; item stats still apply) | `lua_error` event, personal page, gate 1/4 normally catches it earlier |
| runtime error in a hook | effects already applied stay; script disabled for the rest of the wave | `lua_error {tick, student, script, hook, message ≤ 200 chars}`; data-pane log 「〇〇のスキルが止まった」 |
| instruction / call limit exceeded | same as runtime error, message 「処理が長すぎます」 | same |
| out-of-range value | clamped, continues | `lua_warn` |
| inf / nan passed to the library (e.g. `sec = 3 / 0`) | same as runtime error | 「me:slow の sec が無限大（inf）です。0 で割ると無限大になります。割る数が 0 になっていないか確かめてください」 (nan: 「… が nan（数ではない値）です。0 を 0 で割ると nan になります。…」) |
| decimal literal too large (`1e999`) | same as syntax error | 「数が大きすぎます: 1e999（無限大になる数は書けません。とても大きい数には math.huge を使います）」 |

The unit keeps basic-attacking. Nothing is retried within the wave; the next wave starts fresh.

## 8. Student test API (gate 4)

Each `tests/*.lua` defines functions named `test_*`; each runs in a **fresh test world** with the public test
rules (`content/test/test_rules.yaml`: cooldown 6 s for every level, so the hidden table is never involved).

| Call | Meaning |
|---|---|
| `local W = test.world{ map = "test_open" }` | new world; maps from `content/test/maps/` (`test_open`, `test_line`, `test_corner`, `test_fork`) |
| `W:me{ x=, y=, facing=0, items={"self"} }` | place my unit (my `unit.yaml` + `skill.lua`; `items` = item ids, `"self"` = my item) → handle |
| `W:ally{ template="test_tank", x=, y= }` | fixed test ally (`content/test/allies/`) → handle |
| `W:enemy{ type="dummy", x=, y=, hp=, level=1 }` | enemy standing still (`dummy`, `dummy_boss`) or `lane="A"` to walk → handle |
| `W:cast(h)` | fire h's skill now (ignores cooldown and trigger) |
| `W:fire(h, "on_attack", target)` | call one item hook of h directly |
| `W:run(sec)` | advance the world |
| `W:events(kind)` | array of events (`{tick=, kind=, …}`) since creation |
| `expect.eq/ne/lt/le/gt/ge(a, b, msg)`, `expect.near(a, b, tol)`, `expect.truthy(v)`, `expect.has(h, "slow")`, `expect.no_error(W)` | assertions; failure message in Japanese with the line number |

```lua
function test_slow_hits_enemy()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5 }
  local e = W:enemy{ type = "dummy", x = 6, y = 5 }
  W:cast(me)
  W:run(0.5)
  expect.lt(e.hp, e.max_hp, "ダメージが入っていない")
  expect.has(e, "slow")
  expect.no_error(W)
end
```
Gate 4 requires: ≥ 1 test that calls `W:cast` on my unit; ≥ 1 test touching each hook defined in my `item.lua`;
all tests pass; total ≤ 10 s. Runner: `dotnet run --project tools/Tensei.Cli -- test content/students/<id>`
(Japanese output, exit code 0/1). The same runner backs the web test page (40-server §9).

## 9. C# library extensions (spec 1.2, 4.1, 4.5 — optional, students who want to)

Location: `core/Tensei.Library/Extensions/<student_id>/*.cs` + tests in
`core/tests~/Tensei.Library.Tests/Extensions/<student_id>/*.cs`. A library PR touches nothing else (60-pr-gates §3).

```csharp
namespace Tensei.Library.Extensions.Mina {
  [LuaEffect("freeze", Ja = "凍結", Side = Side.Enemy,
             Help = "{sec}秒のあいだ動きも攻撃も止める（ボスは半分）")]
  public sealed class Freeze : IEffect {
    [Param("sec", ParamKind.Seconds, Min = 0.25, Max = 3)] public int SecTicks;   // filled by the library
    public int Apply(EffectContext ctx, IReadOnlyList<EntityRef> targets) {
      int n = 0;
      foreach (var t in targets) { ctx.World.AddStatus(t, StatusKey.Stun, SecTicks, ctx.Source); n++; }
      return n;
    }
  }
}
```
Extension points (interfaces in `Tensei.Library`): `IEffect` (`[LuaEffect]`), `ISelector` (`[LuaSelector]`),
`IShape` (`[LuaShape]`), `ITrigger` (`[LuaTrigger]`). Discovery: reflection over the `Tensei.Library` assembly,
sorted by name (deterministic). Extensions may only call `EffectContext.World` (`WorldApi`): query entities,
geometry helpers, `ApplyDamage`, `Heal`, `AddShield`, `AddStatus` (existing status keys only), `Knockback`,
`CutCooldown`, `Log`. New status kinds or rule changes are **core** changes (teacher only, spec 4.1).
Rules: §17 of 10-game-rules, enforced by the Roslyn analyzer `core/Tensei.Analyzers~` (banned APIs) and gate 1;
names are `snake_case` ASCII, unique, not shadowing built-ins; `Ja` and `Help` are required (the handout is
generated from them); ≥ 1 xUnit test per extension. Merged extensions need a release build to reach the cabinet
(60-pr-gates §6); `library_hash` in bundles guards replay compatibility (30-content-format §7).

## 10. Description templates (spec 4.5 「説明文の数値はテンプレートで差し込む」)

Cards (`unit/card.md`, `item/card.md`) are Markdown with placeholders; the server and the gate render them.

| Placeholder | Renders | Example |
|---|---|---|
| `{{P.<name>}}` | param value (integers without decimals, else up to 2 decimals) | `{{P.slow_pct}}` → 40 |
| `{{stat.<key>}}` | allocated points (`hp, atk, range, speed`) incl. item deltas on item cards as signed (`+2`) | 4 |
| `{{value.<key>}}` | derived value with unit | 300 / 26 / 2.25マス / 1.2秒 |
| `{{cooldown}}` | 「クールダウン Lv.4」, 「…（仮）」 while provisional, 「未投票」 — **never seconds** | |
| `{{price}}` | 「230G」 / 「未投票」 | |
| `{{author}}`, `{{unit.name}}`, `{{skill.name}}`, `{{item.name}}` | names | |
| `{{effect.<name>}}`, `{{shape.<name>}}` | Japanese name from the registry | スロー |
| `{{timer}}` | item `timer_sec` | 5 |

Gate 3 rules (exact checks in 60-pr-gates §3.1, amendments A7/A8 in 60 §7): no ASCII or full-width digit outside placeholders; every
placeholder resolves; every declared param appears in the card **and** in the Lua; no numeric literal in Lua other
than `0` and `1` unless the line ends with `-- number-ok`.

## 11. 「効果の一覧」 (lesson 2 handout, spec 2.2)

Generated, never hand-written: `dotnet run --project tools/Tensei.Cli -- catalogue --lang ja --out
docs/guides/effects-ja.md` lists every effect, selector, shape, trigger and hook with Japanese name, description
(`Help`, with the allowed ranges filled in), side and a one-line example; Track F typesets it to A4 PDF. The
catalogue regenerates in CI on every library merge so the handout always matches the library.
