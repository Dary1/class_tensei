# 00 — Overview

Status: design v1 (REQ-0002). Inputs: `仕様書.md` (spec), `docs/ORCHESTRATION.md` (not published) D1–D13, the frozen vision contract
`docs/design/vision-interface.md` (REQ-0001). Every decision not literally in the spec is **(proposed)**.

| Doc | Content | Main track |
|---|---|---|
| 00-overview | components, processes, daily sequence, failures, deployment, glossary, spec traceability | all |
| 10-game-rules | full rule set, 3.11 resolutions, core API | A |
| 20-lua-api | student Lua API, sandbox, tests, C# extensions, card templates | A, D, F |
| 30-content-format | student folder, stage file, private repo, approval versions, bundle/result JSON | A, C, D |
| 40-server | DB, pages, voting, shop, scheduler, test env, cabinet protocol, end roll | C |
| 50-unity-client | modes, pixel layout, scan screen, playback, opening/ending, VRM, voice, headless | E |
| 60-pr-gates | Forgejo, ownership, four gates, AI review, merge-to-game | D |
| 70-stage-pipeline | stage generator, validators, difficulty curve | D |
| 80-test-strategy | pyramid, golden replays, hardware simulation, semester simulation | all, F |
| 90-work-breakdown | REQs, dependencies, acceptance, frozen interfaces | all |
| vision-interface | (REQ-0001) camera service contract | B |

## 1. Components

| Component | Tech | Where (prod) | Role |
|---|---|---|---|
| `Tensei.Core` (+ `Tensei.Library`) | C# netstandard2.1, MoonSharp | linked into server, tools, Unity | deterministic sim, Lua sandbox, effect/selector library (spec 4.1 core + library) |
| `Tensei.Content` | C# net8, YamlDotNet | server, tools | YAML loading/validation, card templates |
| Game server | ASP.NET Core 8 + SQLite | cabinet PC `:8920` | authority: scheduler, scans, waves, voting, shop, records, test env, student/teacher web UI |
| Vision | Python 3.12 + OpenCV, FastAPI | cabinet PC `:8931` | ArUco scan (REQ-0001) |
| Cabinet client | Unity 6000.6.7f1 Linux player | cabinet PC display | board + data pane, replay, opening/ending |
| Forgejo + runner | docker | devserver `:8940/:8941` | class git, PRs, CI gates |
| AI reviewer | Python + Anthropic API | devserver `:8950` | first review of PRs |
| Stage pipeline | `tools/Tensei.StageGen` | devserver (teacher) | production stages into the private repo |
| Private repo | git | devserver master, copy on cabinet | stages, hidden cooldown table, price table |
| Dashboard | `tools/dash` | devserver `:8910` | progress for the user (not part of the game) |

## 2. Processes on the cabinet PC (production, Ubuntu)

| Process | Port / output | systemd user unit | Restart / health |
|---|---|---|---|
| game server | `127.0.0.1:8920` (+ LAN listener or tunnel for students, §5) | `class-tensei-server.service` | `Restart=always`; `/healthz` |
| vision | `127.0.0.1:8931` | `class-tensei-vision.service` | `Restart=always`; `/health` polled by server every 60 s |
| Unity player | fullscreen 3840×2160 | `class-tensei-cabinet.service` in the auto-login graphical session (user `tensei`) | `Restart=always`; WS reconnect |
| tunnel (optional) | — | `class-tensei-tunnel.service` | always |
| backup | `~/class_tensei_state/backup/` (+ USB/remote copy) | `class-tensei-backup.timer` nightly | — |
Time sync (chrony/NTP) is required; the cabinet clock decides "noon".

## 3. Daily noon sequence (spec 3.9, 4.3, 4.4)

```
T-10min  server pre-check: vision /health (camera, calibrated), Unity connected → admin alert + pane banner if not
T        lock equipment ─► WS scan_begin ─► Unity: dark board + 8 fiducials ─► display_ready
         ─► POST vision /scan {expected_ids = all active students, duration 5 s} (≈ 6.5 s)
         ─► ok?  no ─► scan_end(error: missing nicknames / unexpected ids) ─► retry every 60 s for 15 min ─► needs_teacher
                 yes ─► scan_end(ok) ─► piece-count check passed
         ─► build bundle (approved content, voted levels, hidden cooldown seconds, equipment, placements, stage)
         ─► Simulation.RunToEnd (headless, authoritative, < 1 s) ─► store bundle + result (unpublished)
         ─► WS wave_play ─► Unity verifies hash, plays 3–5 min (fallback frames if needed) ─► wave_played
         ─► publish: gold to everyone, records, stage progress (win → next; loss → same stage tomorrow;
            3rd consecutive loss → re-presentation request), weekly top item (Fri)
         ─► WS result_show ─► board_map(next stage) ─► unlock equipment
```

### 3.1 Failure handling (every step)

| Step / failure | Detection | Handling | Visible to |
|---|---|---|---|
| Camera unplugged / not calibrated | pre-check, vision `ok:false` | banner at T−10; scan fails with `CAMERA_UNAVAILABLE`/`NOT_CALIBRATED` → retries → needs_teacher | pane, admin |
| Unity not connected | WS state | wait 60 s → `UNITY_OFFLINE` → retries | admin |
| Scan screen not shown in time | no `display_ready` in 5 s | `DISPLAY_TIMEOUT` → retry | admin |
| Board not found | vision `BOARD_NOT_FOUND` | retry; check camera mount | pane, admin |
| **Missing piece** (count short) | `MISSING_PIECES` | pane lists the students' display names; students fix pieces; auto-retry 60 s × 15 min; then teacher: retry / force run with last-known positions for missing ids / skip day | pane, web, admin |
| **Unexpected / duplicate piece** | `UNEXPECTED_PIECES`, `DUPLICATE_ID` | pane lists marker ids; remove the spare; retry (cannot be forced) | pane, admin |
| Toppled piece | `PIECE_NOT_UPRIGHT` | stand it up; retry | pane |
| Vision service down | HTTP error | `VISION_DOWN`; systemd restarts vision; retry | admin |
| Simulation exception (core bug) | exception / 60 s timeout | `needs_teacher`; no gold; day can be retried or skipped; bug REQ | admin |
| Student Lua error | `lua_error` | contained: that script stops for the wave; logged; wave continues | pane log, personal page |
| Unity crash / offline during playback | no `wave_played` within duration + 60 s | publish anyway (`fallback_used`); on reconnect the pane shows the result | pane, web |
| Hash mismatch Unity vs server | verify step | fallback frames playback; error logged (determinism bug REQ) | admin |
| Server down at T | — | systemd restart; catch-up until 15:00; otherwise the day is skipped (no loss counted) | admin |
| Power loss | — | all units autostart; SQLite WAL; day state resumes from `days` | — |
| Internet down | — | the noon wave is fully local; content ingest and remote web access pause; last fetched content is used | — |

## 4. Repos and data stores
Monorepo (D1) on devserver `~/class_tensei` and Forgejo `class/tensei` (60-pr-gates §1); private repo (30 §5);
server state `~/class_tensei_state/server` (40 §3); vision state `~/class_tensei_state/vision`.

## 5. Dev vs production deployment

| Aspect | Development (now) | Production (classroom) |
|---|---|---|
| Server | devserver `:8920`, public dev URL `game.example.jp` (tunnel) | cabinet PC; students reach it over the school LAN (`http://<cabinet>:8920` behind Kestrel LAN binding) **or** a tunnel hostname — school decides (§8) |
| Vision | devserver, `synthetic`/`replay` sources | cabinet, `v4l2` 4K UVC camera |
| Unity | Windows editor → wss dev URL; Linux player headless on devserver (Xvfb) | Linux player fullscreen on the 50" 4K panel |
| Forgejo, reviewer, stage pipeline | devserver | devserver (or a school server) — needs a public hostname for students |
| Private repo | devserver | master on devserver, pushed over ssh to the cabinet's state dir |
| Clock | real | real (NTP); the semester simulation uses a dev-only fake clock |
| **Prototype (spec 1.7)** | — | Ubuntu laptop runs server + vision + Unity (`--output-scale 0.5` on a 1080p screen laid flat, vision `pitch_mm` = physical board / 2160), smartphone camera via vision `url` source, 3–6 pieces |

## 6. Glossary and units (use these names everywhere)

| Term | Meaning |
|---|---|
| cell / マス | 120 board px = 1000 lu ≈ 34.25 mm; board = 18 × 18 cells |
| lu | sim length unit (integer), 1/1000 cell |
| tick | 1/20 s |
| student id | `^[a-z][a-z0-9_]{1,19}$`, = Forgejo login = content folder name |
| display name | nickname if `name_public`, else unit name |
| marker id | ArUco id 0–49 of the student's piece |
| slot | index of a unit in the bundle (units sorted by student id) |
| stage id | `1-1` … `3-5`; wall = `x-5` |
| wave | the single daily battle = one attempt at the current stage |
| level | vote result 1–10 (`cooldown`, `price`) |
| revision | `(kind, commit, tree id)` of a student's unit or item; `submitted` / `approved` |
| bundle / result | sim input / output JSON (30 §7, §8) |
| stats | `hp` 体力, `atk` 攻撃, `range` 射程, `speed` 速さ |

## 7. Spec traceability (line-by-line pass)

| Spec | Statement (abridged) | Covered by |
|---|---|---|
| 1.1 | class builds and plays one TD | whole design |
| 1.1 | part-time teacher, from April 2027 | out of software scope (§8) |
| 1.1 | one class, ~25 | fixture of 25 (D12), roster layout ≤ 39 (50 §3.2), markers 0–49 |
| 1.2 | takeaways: MOD experience, peers, AR interest | PR flow (60), cooperative placement (10), physical pieces (vision) |
| 1.2 | syllabus: level design + Unity (C#) | Lua content (20, 30) + library C# (20 §9); guides (F) |
| 1.2 | level design = one unit + one item + Lua scripts | 30 §2 |
| 1.2 | everyone writes Lua; C# only volunteers | 20 §1, §9; 60 §2 |
| 1.3 | run until cleared; one term expected | 10 §14, 70 §5 estimate |
| 1.4 | no personal data beyond nicknames; only permitted nicknames shown | 40 §2 (`name_public`), 30 §2 |
| 1.5 | school permission; student consent for avatars/art | out of scope (§8) + consent flags 40 §2 |
| 1.6 | open-source cabinet, library, lesson method; video | F guides (90: F2); video production out of scope |
| 1.7 | prototype on Ubuntu laptop + smartphone by April 2027 | §5 prototype profile; F2; vision `url` source |
| 2.1 | 90-min periods, mostly self-study, follow-ups, gaps, code written in class | out of scope (operations); web test env + local gate runner support in-class work (40 §9, 60 §3); lesson guide (F2) |
| 2.2 | 4 lessons (+1) | lesson guide (F2), semester sim (80 §6) |
| 2.2-1 | VRoid avatar, VRoid Hub permission or VRM via Git/drive | 30 §2 `student.yaml`, 50 §8 |
| 2.2-2 | paper cards first; effects list shown first | 20 §11 handout; F2 printable card template |
| 2.2-3 | presentation, votes, then one wave | 40 §6.1, §8.3 |
| 2.2-4 | reflection lesson before tear-down | F2 guide; ending timing 10 §14 |
| 2.3 | re-presentation: condition 3.9, re-present skill, re-decide cooldown, role change allowed, reworks need class approval | 40 §6.1, §6.6; 30 §6 |
| 2.4 | reference cards low/mid/high; provisional votes; 調整パッチ回 | 30 §3, 40 §6.1, §6.3 |
| 2.5 | weekly most-bought item | 40 §10 |
| 3.1 | isekai class summoned to defend a temple | 50 §6 opening, themes |
| 3.2 | cooperative; auto-battler decided by placement; 1 unit each; all always on field incl. absent | 10 §4, §5; 40 §2 (no attendance) |
| 3.2 | one entrance | 10 §2 |
| 3.2 | only placement can change; own piece; during breaks | 10 §2 (placement from scan), §14 (next map shown in advance) |
| 3.2 | no forced role split; no anti-quarrel mechanism | 10 §13 (equal gold, no role rules); no such features anywhere |
| 3.3 | five example conversations | 10 §9 "how each … is achievable", 20 §3/§5, 40 §8.4 preview scan |
| 3.4 | unit + item per student; ~4 stats by teacher; fixed point budget; items change stats | 10 §4, §13; 30 §2 |
| 3.5 | skill = what happens; cost = cooldown, no energy; starts on cooldown | 10 §6; 20 §4 |
| 3.6 | no RNG; enemy → nearest unit in range; unit → most advanced enemy; revive in wave; no carry | 10 §7, §10, §15, §17 |
| 3.7 | gold → buy/equip; item direction free; signature | 10 §13; 40 §7; 20 §10 (`{{author}}` required) |
| 3.7 | predicted student behaviour (not spec) | no design needed |
| 3.8 | effects by author, constraints by vote; 10 levels normalised; cooldown 1–10 hidden seconds; author can't vote; teacher revote | 40 §6; 10 §20; 30 §5 |
| 3.9 | daily noon; premade, not roster-fitted; changes; 3×5 with walls; failed → again; 3 losses → re-presentation; prod waves untestable | 10 §14; 40 §8, §9; 70 |
| 3.10 | opening; ending (MVP wave, popular items, gate, first-day seats, photo with powered-off cabinet) | 50 §6, §7; 40 §14 |
| 3.11 | paths; temple HP; items/gold; vote aggregation; Lua runtime | 10 §2, §12, §13; 40 §6.4; 20 §6 (MoonSharp) |
| 4.1 | Unity on cabinet PC; all write Lua; library C# incl. targeting, extensible via PR; core by teacher (waves, costs, win/loss, marker reading/judgement), students don't touch core | 50; 20; 60 §2 ownership gate; D1 layout |
| 4.2 | board: background, terrain, ranges, effects, occlusion-tolerant | 50 §3.1 |
| 4.2 | data pane: unit states, temple HP, wave, log | 50 §3.2 |
| 4.2 | personal browser: stats, logs, records, purchase, equip | 40 §4, §7 |
| 4.3 | scheduled noon wave; content pipeline; test env (solo placement, fixed test allies, no prod) | 40 §8, §9; 70 |
| 4.4 | ArUco 4×4_50 ids 0–49; auto scan at configurable time; expected = all students; ~5 s accumulation, mismatch error, occlusion tolerance; 4 on-screen corner fiducials; heading; dark board; lens calibration; parallax correction | vision-interface (B); 40 §8; 50 §4; 10 §1 |
| 4.5 | PRs; library PRs; build, AI review (no answers), description/data match with templates, student tests; teacher merges | 60; 20 §8, §10 |
| 4.6 | teacher uses Claude Code for system development and stage level design; API key for automated reviews, Haiku class, a few hundred yen/month; no real-time LLM GM; check ToS | development process (this project) and the stage pipeline run by the teacher (70); 60 §4; no LLM at game time (60 §4); ToS check out of scope (§8) |
| 4.7 | Timeline + Cinemachine opening; local voice AI; no student data to video AI; end roll from git + logs; 3D-scanned classroom | 50 §6–§9; 40 §14 |
| 4.8 | store nicknames only | 40 §2, §3 |
| 5.1–5.6 | panel, regions, PC, camera, mount, lighting, protection, pieces, cabling, enclosure, camera placement, operations | F2 hardware docs; B printables/camera; 50 §3 regions |
| 5.7 | undecided: camera model, protection material, enclosure, lighting | F2 proposals (90) |

## 8. Out of software scope (needs school / user action)
1. School permission for installing the cabinet and camera, students appearing on camera, publishing work (1.5).
2. Written consent of each student for avatar/art use and publication (1.5); the teacher records flags in admin.
3. Hardware purchase and installation, air conditioning (5.6), on-site lighting adjustment (5.6).
4. 3D scan of the classroom and the final classroom photo with the powered-off cabinet (3.10, 4.7) — software only consumes them.
5. Checking current terms of Anthropic API, VRoid Hub, the voice model, Forgejo etc. before rollout (4.6).
6. School network: student devices reaching the game server and Forgejo (LAN or tunnel hostname).
7. VRoid Hub application registration by the teacher (API download), Anthropic API key and billing (D9).
8. Scheduling of lessons and follow-ups (2.1), the teacher's employment (1.1), recording/editing the public video (1.6).
9. Entering the first-day seat chart (admin page) — data entry by the teacher.

## 9. Proposed decisions that change what users see or do (index)
Game: 18×18 cell board, units snap off non-buildable cells; lanes 1/2/2–3 per act; temple HP 20; stats budget 20
(1–10 each, items ±3, cap 15); revive 12 s; skill on full cooldown after revive; declarative skill triggers; equal gold
for all, 3 equip slots, one copy per item, no selling; identical retry of a lost stage; next map shown in advance;
preview scan button; daily waves continue while a re-presentation is pending.
Voting: calibration with reference cards (anchors 2/5/8), median, quorum 5, approval yes ≥ no for reworks, votes
anonymous, teacher does not vote. Test env: flat 6 s cooldown. Web: login by code only. Gates: numbers in cards
only via templates, Lua numeric literals limited to 0/1. Ending: MVP wave = closest victory. Ops: Forgejo public
hostname needed; library changes need a Unity rebuild (fallback frames meanwhile).

## 10. Frozen interfaces
| Id | Interface | Doc |
|---|---|---|
| I1 | sim bundle / wave result JSON | 30 §7, §8 |
| I2 | student Lua API + test API + extension interfaces | 20 |
| I3 | student folder schema | 30 §2 |
| I4 | stage file schema | 30 §4 |
| I5 | server ↔ Unity protocol | 40 §12 |
| I6 | vision HTTP API + scan screen | vision-interface |
| I7 | core C# API (`Simulation`, `SimEvent`) | 10 §18 |
| I8 | dashboard contract | ORCHESTRATION.md |
Changes after freeze: additive only; breaking changes need a REQ and a version bump (`bundle_version`, `library_api`).
