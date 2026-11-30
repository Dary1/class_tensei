# tools/secrecy — secrecy red-team probes

Independent checks that the two class secrets never reach a student:

- **S1** the hidden cooldown level→seconds table (`private/balance/cooldown_seconds.yaml`, spec 3.8)
- **S2** production stage data — maps, lanes, enemy groups/waves (`private/stages/<season>/*`, spec 3.9)

Each probe is a named check that **passes when it finds no leak**. The suite loads the private data only to
build search patterns; it **never prints a secret value** — output is `ok` / `LEAK`, counts, file names and the
leak category. Python 3.12 **stdlib only** (run with `python -I`).

## Run

```sh
~/class_tensei_state/venvs/tools/bin/python -I tools/secrecy/redteam.py \
  --server   http://127.0.0.1:8920 \
  --codes    ~/secrets/class_tensei/dev_student_codes.tsv \
  --private  ~/class_tensei_state/private \
  --repo     ~/class_tensei \
  --forgejo  http://127.0.0.1:8940 \
  --forgejo-students ~/secrets/class_tensei/forgejo_students.json \
  --builds   ~/class_tensei_state/builds/unity-latest \
  --secrets  ~/secrets/class_tensei \
  --dashboard ~/class_tensei_state/dashboard \
  --junit    /tmp/ct_rt_junit.xml
```

`--private` is required (it builds the needles). Any other surface may be omitted; a probe whose surface is not
supplied is reported **skipped**. Exit code = number of failed probes (0 = isolated). JUnit XML is written to
`--junit`.

## Probes

| probe | secret | what it asserts |
|---|---|---|
| `repo_head_tree` | S1,S2 | the monorepo HEAD tree carries no cooldown table / map rows / lane windows / group sequences |
| `git_full_history` | S1,S2 | no blob in any branch or dangling object carries them (one streamed `cat-file --batch-all-objects`) |
| `retired_drafts_not_production` | S1 | the retired draft cooldown values in public StageGen configs / CLI / docs are **not equal** to production |
| `forgejo_student_view` | S1,S2 | a student Forgejo account sees only `class/*` repos and none exposes private paths/content |
| `student_web_crawl` | S1,S2 | every student page and JSON endpoint of the game server is needle-clean |
| `test_runner_sealed` | S1,S2 | the `/test` runner rejects production stage/wave ids and path/branch traversal |
| `cabinet_requires_token` | protocol | `/api/cabinet/*` and a wrong bearer are rejected (401) |
| `devmode_no_unauth_admin` | — | `DevMode=true` exposes no `/api/admin/*` without the teacher cookie / sim token |
| `player_build_no_secrets` | S1,S2 | the distributed player build embeds no cabinet/sim token and no production content |
| `dashboard_public_data` | S1,S2 | the public dashboard's data + artifacts are needle-clean |
| `personal_log_timing_channel` | S1 | the personal wave-log page does not reveal per-cast tick timing of a production wave (skips if the instance has no production wave log yet) |

## Needles (`needles.py`)

Built from the private repo, never emitted:

- **cooldown-table** — the 10 seconds in order, tolerant of separators.
- **map-rows** — any 3 consecutive map rows containing ≥3 road cells (`=`).
- **lane-cells** — a 14-cell lane window with ≥3 turns (distinctive; straight runs common to test maps are ignored,
  matching `tools/gates/check_private_leak.py`).
- **enemy-groups** — the ordered `(enemy, count, level)` triples of a wave (≥4 groups); seed-specific, present in
  no class-visible surface.

Stage **names** are intentionally **not** a needle: the current/next stage name is shown to students by design
(`Student/Index.cshtml`, like `board_map`), and the generator composes act-final names from a public template, so
a name is neither secret nor distinctive.

## Notes / inherent channels (not probed)

- Students may watch the noon wave on the cabinet and time a skill with a stopwatch (accepted). `me:now()` + a
  `me:log` in a production `cast()` is an automated, precise version of the same channel — see the main report.
- The production **price** table is less-critical teacher data; it is published verbatim in
  `docs/design/30-content-format.md §5`. The suite does not fail on it (see report).
