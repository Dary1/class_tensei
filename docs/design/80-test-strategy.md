# 80 — Test strategy

Status: design v1 (REQ-0002). Owners in brackets. Every suite publishes to the dashboard with
`ct_publish_test --suite <name>` (Japanese summary, screenshots as artifacts). (proposed) throughout.

## 1. Pyramid

| Level | Suite (dashboard name) | Tool | Owner | Runs |
|---|---|---|---|---|
| Unit | `core-unit` — stats, damage order, statuses, shapes, selectors, triggers, movement, tick order, each Lua effect/hook, sandbox limits, error containment | xUnit | A | every push |
| Unit | `server-unit` — voting normalisation/median/quorum/author exclusion/revote, ledger, shop locks, scheduler state machine with fake clock, templates | xUnit | C | every push |
| Unit | `gates` — each gate on fixture PR diffs (good/bad cases), AI-review post-filter on recorded model outputs | xUnit / pytest | D | every push |
| Unit | `vision` | pytest | B | every push |
| Property | `core-property` — §2 | FsCheck | A | every push |
| Golden | `golden-replay` — §3 | xUnit + Unity hashcheck | A, E | every push / nightly |
| Integration | `server-integration` — server + synthetic vision + `Tensei.FakeCabinet` (§4) | xUnit (WebApplicationFactory) | C, F | every push |
| Integration | `stagegen` — demo config reproducibility + validators | xUnit | D | nightly |
| UI | `unity-editmode`, `unity-linux` (headless player scenarios, 50-unity-client §10) | Unity test runner, Xvfb | E | nightly + on demand |
| System | `hardware-sim` — §5 | pytest + dotnet | F (with B) | nightly |
| System | `e2e-semester` — §6 | `tools/semester/semester.py` | F | nightly (sim), weekly (with Unity) |

## 2. Property tests (FsCheck generators over valid bundles: random stats within budget, random placements on
buildable cells, random stage from the demo generator, random effect scripts from a grammar of API calls)
- Determinism: `RunToEnd(b)` twice → equal checkpoints; serialise/parse the bundle → equal hash.
- Invariants each tick: 0 ≤ hp ≤ max_hp; temple HP never increases; progress ≤ lane length; no selector returns down
  units or dead enemies; cooldown starts full; Lua runaway scripts (`while true do end`, deep recursion, huge tables)
  always end the hook with `lua_error` and never stall the sim (wall-clock ≤ 2 s per wave in CI).
- Voting: normalisation is monotonic; median within [min, max] of normalised votes; the author's vote never counts;
  result level ∈ 1…10; identity mapping when calibration is non-monotonic.
- Economy: balance never negative; equipment ⊆ inventory; ≤ 3 slots.

## 3. Determinism / golden replays
- `tests/golden/bundles/*.json` (≥ 12: each enemy archetype, each effect, bosses, forks, flyers, Lua errors, misplaced
  pieces, 25-unit fixture on 1-1 and on a demo wall) with `expected.json` (final hash + checkpoints + outcome).
- Run under dotnet (CoreCLR) on every push and under Unity Mono (`--tensei-hashcheck`) nightly; any mismatch fails.
- A change of expected hashes requires a commit `tests: golden update (REQ-NNNN) — <reason>`; reviewers check the reason.
- Production waves keep their bundle; `tools/Tensei.Cli replay waves/<id>/bundle.json` must reproduce the stored hash
  forever (backwards compatibility test over all stored bundles in the semester simulation).

## 4. Fake cabinet
`tools/Tensei.FakeCabinet` (dotnet console): implements the Unity side of I5 (hello, display_ready, verify + "play" at
any speed, wave_progress, wave_played, opening/ending done) so server and e2e tests do not need Unity. Options:
`--offline-days`, `--hash-mismatch`, `--slow-display`. Real Unity replaces it in the weekly run.

## 5. Hardware simulation plan (spec 4.4 / ch. 5 proven in simulation)
Chain: **placement truth → synthetic camera → vision → server → headless Unity**.
1. A placement file (ids, lu positions, facing) is rendered by vision's simulation renderer (REQ-0001) into camera
   frames of the scan screen (fiducials from `scan_board_2160.png`, 104 mm piece tops, lens distortion, noise),
   saved as a frame directory; vision runs with `PUT /config/source {"kind": "replay", "path": <dir>}`
   (vision-interface §3.5). If the renderer has no placement-file input yet, Track F adds it as an additive vision change.
2. The server runs its normal scan (`POST /scan`) → placements → bundle. Assert: position error ≤ 5 mm (≈ 146 lu),
   heading error ≤ 3°, misplacement snapping identical to truth snapping.
3. Scenarios: nominal (25 pieces), pieces covering ≤ 6 fiducials, one missing piece (error → retry → fixed),
   a spare piece (unexpected), a toppled piece, camera moved (warning), smartphone stream source for the 1.7 prototype
   (recorded video through `url`), 88° and 95° lenses at spec heights and the proposed heights.
4. Headless Unity screenshot of the scan screen compared byte-exact with the vision reference (50-unity-client §4);
   the same placements replayed as a wave and screenshotted.

## 6. Whole-semester simulation (`e2e-semester`)
Driver `tools/semester/semester.py` (Python, stdlib + PyYAML; instance control `tools/semester/instance.sh`) + script `tests/e2e/semester.yaml`; fake clock (`POST /api/admin/clock`, dev only);
fixture = the 25 fictional students of Track D (D12) with personas (careful, sloppy, library-contributor, absentee,
harsh/lenient voters). All student actions go through the real interfaces (Forgejo API for PRs, web endpoints for votes,
shop, test runs; vision replay source for scans).

| Phase (spec) | Simulated events | Assertions |
|---|---|---|
| Setup | provision Forgejo, accounts, placeholder VRMs, voice via mock TTS | 25 accounts, codes, avatars served |
| Lesson 1 アバター (2.2) | `student.yaml` avatar refs merged | avatars baked (Unity run only) |
| Lesson 2 カード (2.2) | handout generated; 25 content PRs; 3 fail gates first (digit in card, unused param, budget) and are fixed; AI review mock comments | gates as expected, no answer-like comment survives the filter |
| Lesson 3 発表会 (2.2, 2.4, 3.8) | presentation session: calibration, votes by personas, author tries to vote (rejected), one teacher revote, apply (provisional); game start; opening; first wave | levels provisional; author votes 0; opening played |
| Daily waves (3.9, 4.3, 4.4) | each school day 12:00: scan from replay frames, wave, publish; personas buy/equip; holidays skipped | gold ledger, records, one wave per day |
| Anomalies | day 4 missing piece → retry → fixed; day 9 cabinet offline → fallback publish; day 12 vision down → `needs_teacher` → force run | state machine path, audit log |
| Weekly (2.5) | every Friday | top-item announcement correct (ties) |
| 調整パッチ回 (2.4) | after 5 school days | levels final |
| Forced 3 losses (2.3, 3.9) | placements for stage 2-5 chosen badly three days running | represent request opened; represent session with 3 reworks (one rejected by approval vote) → approved revisions used next day; counter reset |
| Rework without approval (2.3) | a student merges a rework between sessions | game keeps the old revision until approved |
| Library PR (4.5) | a contributor adds an effect via library PR | gates incl. all student tests; fallback frames until the cabinet build updates |
| Ending (3.10, 4.7) | 3-5 cleared | ending JSON (MVP wave rule, popular items, git stats), ending played (short in nightly, full weekly) |

Global invariants after every simulated day: §2 economy/voting invariants, stored bundles replay to stored hashes,
no production stage reachable from student endpoints (probe test), no seconds of cooldown in any student-visible
response (grep test over all HTML/JSON responses for the hidden table values in a cooldown context).
Output: `e2e-semester` report (JSON + HTML timeline + screenshots) on the dashboard. Nightly ≤ 30 min (no Unity).
