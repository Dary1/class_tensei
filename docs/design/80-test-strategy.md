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
  always end the hook with `lua_error` and never stall the sim (proved by the limit that fires and its message, with a
  120 s liveness watchdog per wave — no time budget; §8).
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

## 7. Teardown guarantee and leftover check (REQ-0025)
The devserver server is shared; a simulation that outlives its run burns other people's CPU (the REQ-0021 semester run
left its vision service spinning on one core for three days, and its game server, because `semester.py` never stopped
its instance and every component had been detached with `setsid`).
- **Supervised runs.** Every runner that starts long-lived children runs as the main process of its own transient
  systemd user unit `ct-run-<name>-<pid>.service` (`tools/proc/supervise.py run`, `KillMode=control-group`,
  `RuntimeMaxSec` 12 h by default). Python drivers call `supervise.ensure_supervised()` (semester.py, chain.py,
  library_change.py, secrecy full_run.py), shell runners source `tools/proc/supervised.sh` (run_linux_headless.sh,
  nightly_linux.sh, own_server_e2e.sh, devserver_e2e.sh, media.sh) — callers do not change. Whatever a run starts
  (setsid, double fork, ignored SIGTERM) stays in the unit's cgroup and is killed when the unit ends: driver exit
  (success, failure, exception), timeout, SIGINT/SIGTERM/SIGHUP to the launched process (it stops the unit), SIGKILL
  of the driver process (systemd ends the unit) and SIGKILL of the launched process (the in-unit shim polls it every
  second and stops the driver). Afterwards the launcher verifies that no process tagged with the unit
  (`CT_SUPERVISED_UNIT`) is left and exits 70 with the list otherwise. Nested runs get their own unit, bound to the
  enclosing one. `CT_UNSUPERVISED=1` turns this off (hosts without a systemd user manager; no guarantee then).
- **Instances.** `tools/semester/instance.sh` refuses an unsupervised start, tags every component with
  `CT_SIM_INSTANCE=<run dir>`, runs each in its own process group, records `<run>/instance.json`, refuses a port or
  X display that is already in use, and `stop` is idempotent and verifying (exit 1 and the list of survivors).
  `semester.py` stops its instance at the end (check `teardown.nothing_left`); `chain.py` starts and stops its own.
- **Tests.** `tools/proc/tests/test_teardown.py` ends a real instance (vision service, Xvfb and an escaping helper) in
  each of those ways and asserts that nothing survives within 45 s; `vision/tests/test_idle_cpu.py` asserts that an
  idle vision service uses < 3 % CPU (vision-interface §3.5 idle rate).
- **Leftover check.** `tools/test_all.sh` ends with the step `leftovers`
  (`python3 tools/proc/supervise.py leftovers`): class_tensei simulation processes of this user (vision service,
  game server, Unity player, FakeVision/FakeCabinet, protocol double, runner scripts, and Xvfb/ffmpeg started with the
  project environment) older than `CT_LEFTOVER_HOURS` (6 h), outside the project's systemd services
  (`class-tensei-*.service` and their jobs), plus anything the test run itself left behind (`CT_TEST_ALL_RUN`). It
  reports PID, parent, age, average CPU and command line, never kills, and fails the step while anything is found —
  a known leftover is not hidden; stop it by hand after checking (`supervise.py stop <name>` for a supervised run,
  otherwise `kill` the listed PID), then the step passes again. Run it any time to check:
  `python3 tools/proc/supervise.py leftovers [--older-than-h H]`; `supervise.py ps` lists running supervised runs.
- **Ports and displays (REQ-0028).** Other services on the shared host may start on any port at any time (once one
  took the fixed private server port of `own_server_e2e.sh`, and that step then ran the player against the foreign
  process). Throwaway test instances therefore take free ports and X displays from
  `tools/proc/free.py port|display PREFERRED` (the preferred value if it is free, else the next free one) and write
  them to `<out>/ports.txt`: `own_server_e2e.sh` (server, FakeVision, display), `devserver_e2e.sh` (display),
  `run_linux_headless.sh` (protocol double, display); `instance.sh` refuses a busy port or display (REQ-0025),
  the semester smoke and the leak tests pick free ones. `own_server_e2e.sh` stops with exit 4 unless its own server
  and FakeVision are up and answering (a health gate), and `devserver_e2e.sh` logs "cabinet NOT connected" when the
  player never connected. The project's own services keep their fixed ports (D11).
- **Where each supervised runner is exercised (REQ-0026).** Every runner that REQ-0025 put under supervision has been
  run end to end; those cheap enough are test_all steps, the others are manual runs with their last verified date
  (update the date when you run one).

  | Runner | Where | Last verified |
  |---|---|---|
  | `tools/semester/semester.py --no-unity` (FakeCabinet) | test_all `--e2e`, step `semester-smoke` (`tools/semester/tests/test_no_unity.py`, 1 school day, ~2 min) | every test_all `--e2e` |
  | `tools/unity/own_server_e2e.sh` (runs `devserver_e2e.sh` against a private server) | test_all `--unity --e2e`, step `unity-own-server` | every test_all `--unity --e2e` |
  | `tools/unity/run_linux_headless.sh`, `nightly_linux.sh` | test_all `--unity`, step `unity-linux` | every test_all `--unity` |
  | `tools/secrecy/full_run.py` | test_all, step `secrecy-redteam` | every test_all |
  | `tools/semester/semester.py` with Unity (short: `--reuse-repo --max-days 2`) | manual | 2026-12-03 (78 checks ok, 1 expected: not cleared in 2 days; nothing left) |
  | `tools/semester/chain.py --run <finished semester run>` | manual (needs a finished semester run) | 2026-12-03 (10/10, max 0.73 mm; nothing left) |
  | `tools/semester/library_change_e2e.sh run` + PC stage `library_change_build.sh` | manual (Windows Unity build) | 2026-12-03 (104/104, 16 min incl. build; nothing left) |
  | `tools/semester/media.sh <roster> <new out dir>` | manual (bakes 25 avatars on the GPU) | 2026-12-03 (25 voices, 25 faces, 25 piece arts, 57 s; nothing left) |
  | `tools/unity/devserver_e2e.sh` alone | not run: it drives the shared dev instance (:8920); use own_server_e2e.sh | — |

## 8. Time in tests: no absolute wall-clock assertions in gates (REQ-0029)
The devserver host is shared with other work and is heavily loaded at times, and CI containers are
CPU-limited, so a duration measured once says more about the machine than about the code. `SandboxFuzzTests` had a
10 µs per-hook budget and a 5 s per-wave budget that failed four times without any code change (13–25 µs, 5.3 s), each
"fixed" by a rerun — a gate that teaches everyone to rerun until green, and that would give a student a red library PR
for something they did not do.
- **Rule.** No test that runs in a gate — student PR gates (`tools/gates/run.sh`, `.forgejo/workflows/pr-gates.yml`),
  main-ci, the test_all steps `dotnet-test` and `gates-all-students`, the standalone snapshot check — asserts on an
  absolute duration. A gate asserts what the product guarantees deterministically: the Lua instruction limit and its
  message, the string/unpack/after caps, managed allocation (`GC.GetAllocatedBytesForCurrentThread()` is exact per
  thread and independent of load), counts of hook calls, events and frames, hashes, causal order (a picture captured
  after the request instant).
- **Liveness deadlines** are allowed: a wait that fails only when something never happens (a hostile script the
  sandbox does not stop, a service that never comes up), at least 10x — preferably 100x — the normal time, with a
  message that says "did not happen", never "too slow". Example: `SandboxFuzzTests.WatchdogSeconds` = 120 s for waves
  that take ≤ 0.7 s.
- **Performance checks** are C# tests with `[Trait("Category", "Perf")]` (every gate filters `Category!=Perf`), run
  alone by the test_all step `perf` (`tools/perf/core_perf.sh`). They assert either a **ratio** against a baseline
  measured in the same process and moment (interleaved short batches, warm-up, GC settled, the minimum per batch —
  interference only ever adds time) or a **generous floor** tied to a product need, and they publish the absolute
  numbers to the dashboard as a trend (`publish_test.py --metric name=value`, suite `core-perf`), never as a budget.
- **Proving a timing test robust.** Repeat it with `tools/perf/repeat.sh --runs N` idle and under artificial load
  inside its own CPU quota — `tools/proc/supervise.py run --name X --cpu-quota 100% -- tools/perf/repeat.sh --runs N
  --spinners 2 -- <test command>` (the test and two busy loops share one core; nothing else on the host is loaded) —
  and show with a negative control (introduce the regression, see it go red, revert) that it still catches what it
  protects.
- **Scan.** `tools/perf/check_timing_asserts.py` (test_all step `timing-scan`, main-ci) lists every clock read in test
  code (C# `Stopwatch`/`Elapsed`/`DateTime.Now`, Python `time.time()`/`monotonic()`/`perf_counter()`, shell
  `date +%s`/`$SECONDS`) and fails unless the line or one of the 6 lines above carries `timing-ok: <reason>` (or the
  file carries `timing-ok-file: <reason>` in its first 40 lines, or `tools/perf/timing_allowlist.txt` lists it — for
  Unity test files). `--list` prints the inventory with the reasons. The library-PR build gate applies the C# rule to
  the student's own tests (`BuildGate.ClockReads`), so a student cannot add a self-timing test that later fails other
  students' PRs.
