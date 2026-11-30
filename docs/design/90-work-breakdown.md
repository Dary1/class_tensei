# 90 — Work breakdown

Status: design v1 (REQ-0002). Six tracks work in parallel against the frozen interfaces (00-overview §10).
Each REQ file in `docs/REQ/todo/` (not published) is self-contained; this page is the map. Track B (vision) is REQ-0001 (already running).

## 1. REQs

| REQ | Track (label) | Title | Depends on (hard → soft) | Interfaces consumed / provided |
|---|---|---|---|---|
| REQ-0004 | A (`core`) | Deterministic core sim engine, content loader, CLI | design only | provides I1, I4 loader, I7; consumes I3 schema |
| REQ-0005 | A (`core`) | Lua library, sandbox, student test runner, C# extensions, effects handout | 0004 | provides I2, `tensei-cli test`, catalogue |
| REQ-0006 | C (`server`) | Server game loop: DB, auth, ingest, scheduler, scans, waves, cabinet protocol, shop, records | 0004 → 0001 (mock vision until ready), 0008 | provides I5; consumes I1, I6, I7 |
| REQ-0007 | C (`server`) | Voting, sessions, re-presentation, test-wave env, student web, end-roll stats | 0006, 0005 → 0008 | consumes I2 test runner; provides `/api/cabinet/ending` |
| REQ-0008 | D (`content`) | Rules/test/reference content, 25-student fixture, stage pipeline, private repo | 0004 (pipeline), 0005 (Lua runs) — fixture authoring starts at once | provides fixture, stages; consumes I1–I4 |
| REQ-0009 | D (`gates`) | Forgejo, PR gates 0–4, AI reviewer, sync and deploy scripts | 0005, 0008 → 0006 (webhook) | consumes I2, I3; provides gate CLI |
| REQ-0010 | E (`unity`) | Unity cabinet client: modes, layout, scan screen, playback, Linux headless | 0004 → 0006 (mock server mode first), 0001 reference PNG | consumes I1, I5, I6 §2/§5, I7 |
| REQ-0011 | E (`unity`) | Opening, ending, VRM pipeline, king's voice | 0010 → 0006, 0007 | consumes I5 roster/ending |
| REQ-0012 | F (`e2e`) | Integration, hardware simulation, whole-semester simulation, runbooks | 0006, 0007, 0009, 0010 → 0011, 0001 | consumes all |
| REQ-0013 | F (`docs`) | Hardware docs (ch. 5 + 5.7 proposals), piece nets, teacher/student guides, open-source release | → 0001, 0005, 0009 | consumes catalogue, printables |

Why the splits: 0004 lets C and E start on the sim API before Lua lands; 0006 gives E/F the protocol before the voting UI;
0008's fixture is needed by everyone long before Forgejo exists; 0010 gives F a playable cabinet before the cinematics;
0013 (docs) can start immediately and does not wait for integration.

## 2. Dependency order (critical path)
```
0004 core ──► 0005 Lua ──► 0008 stages ──► 0009 gates ──┐
   │            └──────────────► 0007 voting/test env ──┤
   ├──► 0006 server loop ─────────┘                       ├──► 0012 integration + semester sim
   └──► 0010 Unity client ──► 0011 opening/ending ───────┘
0001 vision (running) ──► 0006 (real scans), 0010 (scan PNG), 0012 (hardware sim)
0013 docs runs in parallel from day 1
```

## 3. Shared conventions for every implementation REQ
- PROJECT.md REQ sequence and git rules; worktree `~/class_tensei_worktrees/req-NNNN-slug`; Windows clones only for Unity.
- Design docs are inputs; a needed change to a frozen interface → stop, write it into the REQ as "(proposed) interface
  change", make it additive, log a `decision` event; never silently diverge.
- Every test suite publishes to the dashboard (80-test-strategy §1 names); every decision → `decision` event.
- Ports, paths and names exactly as in 00-overview §6 and the docs; Japanese for all student/teacher-facing text.
- Placeholders are acceptable for art/audio (50-unity-client §11); not for rules, protocol or data formats.

## 4. Acceptance summary (details in each REQ)
| REQ | Done when |
|---|---|
| 0004 | all rules of 10-game-rules have unit tests; ≥ 8 non-Lua golden bundles; property tests; 25-unit 3-min wave `RunToEnd` < 200 ms; YAML loaders validate every rule of 30 §2–§4 |
| 0005 | every effect/selector/shape/trigger/hook tested; sandbox escape and limit tests; ≥ 4 Lua golden bundles; `tensei-cli test` with Japanese output; extension sample + analyzer; `docs/guides/effects-ja.md` generated |
| 0006 | the daily sequence runs end-to-end with synthetic vision and FakeCabinet incl. every failure row of 00 §3.1; shop/records pages; protocol conformance tests |
| 0007 | voting math and flows (incl. calibration, revote, author exclusion, approval, represent trigger) tested; test env runs only `content/test`; hidden-seconds probe test; ending JSON |
| 0008 | 25 fixture students pass all gates; 15 season stages + reports in the private repo, reproducible byte-for-byte; demo config in CI |
| 0009 | Forgejo up with provisioning; gates 0–4 as scripts and CI; AI reviewer with mock + filter tests; merge → server ingest demonstrated |
| 0010 | headless Linux player passes all autotest scenarios; scan screen byte-exact; Mono vs CoreCLR hash equality on goldens |
| 0011 | opening/ending play headless with 25 placeholder VRMs and generated voice; avatar bake outputs faces and piece art |
| 0012 | hardware-sim chain within tolerances; `e2e-semester` passes nightly and publishes its report |
| 0013 | hardware guide incl. 5.7 proposals; piece nets with avatar art; teacher + student guides (JA); release checklist |
