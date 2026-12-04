# 60 — Forgejo, PR gates, AI review, merge-to-game

Status: design v1 (REQ-0002). Track D implements (REQ "forgejo-pr-gates"). Spec 4.5, 4.6; D7, D9, D11.
Everything is (proposed) unless it quotes 仕様書.

## 1. Forgejo setup

| Item | Value |
|---|---|
| Server | Forgejo (current LTS, exact image tag pinned in `tools/forgejo/compose.yaml`), docker, data `~/class_tensei_state/forgejo/` |
| Ports | HTTP `127.0.0.1:8940`, SSH `127.0.0.1:8941` (D11). Student access needs a public hostname: proposed `git.example.jp` through a Cloudflare tunnel (needs user ratification; localhost-only until then) |
| Mail | disabled; registration disabled; accounts created only by `tools/forgejo/provision.py` |
| Accounts | `teacher` (admin), one per student (login = student id, e-mail `<id>@students.invalid`, no real names, spec 1.4), `tensei-bot` (server: read repo, read PRs), `tensei-reviewer` (AI review: comment + commit status) |
| Repo | org `class`, repo `class/tensei` = this monorepo; merge style **rebase + fast-forward only** (linear history); LFS on (`*.vrm`) |
| Runner | `forgejo/runner` (pinned tag), docker executor, label `tensei`, job image built from `tools/ci/Dockerfile` (dotnet 8 SDK, Python 3.12/uv, git-lfs); runner has **no secrets** |
| Webhooks | push/PR → game server `POST /api/hooks/forgejo` (40-server §11); PR → reviewer `POST http://127.0.0.1:8950/hook` |

**Source of truth.** Until the semester starts `~/class_tensei` (devserver) is canonical and Forgejo is updated from it.
From the cut-over (runbook, Track F) both are kept equal by `tools/forgejo/sync.sh` (every minute + on webhook):
fast-forward whichever side is behind; if `main` diverged, nothing is rewritten — a `blocked` dashboard event is
emitted and the side that added unpushed commits rebases its own branch (PROJECT.md merge rule).

## 2. Branch and ownership rules
- Students push branches `<id>/<topic>` to `class/tensei` and open PRs to `main` (no forks: one remote for beginners).
- `main` is protected: no direct push (except `teacher` and the sync user), required checks = the four gates + ownership,
  **merge only by `teacher`** (spec 4.5 「最終的なマージは講師が判断する」).
- A PR is exactly one kind:

| Kind | Allowed paths (author = PR author login) |
|---|---|
| content PR | `content/students/<author>/**` only |
| library PR (spec 4.5 「ライブラリへの機能追加」) | `core/Tensei.Library/Extensions/<author>/**` and `core/tests~/Tensei.Library.Tests/Extensions/<author>/**` only |
| teacher PR | anything (author `teacher`) |

Mixed or foreign paths → gate 0 fails with a Japanese explanation. Non-LFS files ≤ 1 MB; a student folder ≤ 80 MB.

## 3. Gates as scripts (all runnable locally: `tools/gates/run.sh <gate|all> --base <sha> --head <sha> --author <login>`)

Implementation: `tools/Tensei.Gates` (dotnet console, uses `Tensei.Content`/`Tensei.Core`/`Tensei.Library`);
`run.sh` wraps it. Each gate writes `gate-<name>.json` (`{"gate","ok","errors":[{"file","line","message_ja"}],"warnings":[…]}`)
and a Japanese Markdown summary to `$GITHUB_STEP_SUMMARY`; exit code 0/1.

| # | Gate (spec 4.5) | Checks |
|---|---|---|
| 0 | ownership (precondition) | §2 path rules; one PR kind |
| 1 | **ビルドチェック** | content: YAML schemas (30-content-format §2), stat budget, param types/ranges, `hooks` == functions in `item.lua`, Lua compiles in the sandbox, sizes; library: `dotnet build` with warnings as errors + analyzer `Tensei.Analyzers` (banned APIs, 10-game-rules §17) + no clock read in the student's own tests (`BuildGate.ClockReads`, 80-test-strategy §8), extension naming/metadata rules (20-lua-api §9) |
| 2 | **AIによる一次レビュー** | §4; sets commit status `gate/ai-review` after posting (never blocks on content) |
| 3 | **説明文と設計データの一致チェック** | §3.1 |
| 4 | **生徒自身が書く、効果のテスト** | content: `tensei-cli test content/students/<author>` (20-lua-api §8 requirements); library: `dotnet test core/tests~/Tensei.Library.Tests --filter Extensions.<Author>` + the whole library/core suite (both with `Category!=Perf`: no performance measurement in a gate, 80-test-strategy §8) + golden replay determinism (80-test-strategy §3) + every student's tests on `main` (a library change must not break others) |

### 3.1 Gate 3 rules (exact)
1. Render `unit/card.md` and `item/card.md` with the PR's data (20-lua-api §10); every `{{…}}` must resolve.
2. Outside placeholders the text contains no `[0-9０-９]` (numbers must be template-injected — spec).
3. Every param declared in `unit.yaml`/`item.yaml` appears as `{{P.<name>}}` in the matching card **and** as `P.<name>`
   in the matching Lua; every `P.<name>` used in Lua is declared.
4. Lua files contain no numeric literal other than `0` and `1` (tokenizer, not regex), except on lines ending with
   `-- number-ok`.
5. Item cards contain `{{author}}` (signature, spec 3.7) and `{{price}}`; unit cards contain `{{cooldown}}`.
6. Card and data agree on the skill/item name (`{{skill.name}}`/`{{item.name}}` used, no hard-coded copy).

### 3.2 Workflow `.forgejo/workflows/pr-gates.yml`
```yaml
name: pr-gates
on: { pull_request: { types: [opened, synchronize, reopened] } }
jobs:
  ownership: { runs-on: tensei, steps: [checkout(fetch-depth 0), "tools/gates/run.sh ownership"] }
  build:     { needs: ownership, runs-on: tensei, steps: [checkout, "tools/gates/run.sh build"] }
  card:      { needs: build, runs-on: tensei, steps: [checkout, "tools/gates/run.sh card"] }
  tests:     { needs: build, runs-on: tensei, steps: [checkout, "tools/gates/run.sh tests"] }
```
`main` push workflow `main-ci.yml`: full build + all tests + regenerate `docs/guides/effects-ja.md` (fails if the
committed handout is stale).

## 4. AI first review (spec 4.5, 4.6; D9)

| Item | Value |
|---|---|
| Service | `tools/ai_review/` (Python 3.12, official `anthropic` SDK), user unit `class-tensei-reviewer.service`, `127.0.0.1:8950` |
| Model | Haiku class: `claude-haiku-5-5` (configurable in `tools/ai_review/config.yaml`), effort `low`, `max_tokens` 2000, structured output |
| Key | `~/secrets/class_tensei/anthropic_api_key`; absent → **mock transport**: posts 「AIレビューは未設定です」 and sets the status to success (never blocks) |
| Input | PR diff + the author's whole folder (data, Lua, card, tests) + gate reports if present + the effect catalogue; author replaced by 「生徒」 (no nickname) |
| Output schema | `{"points": [{"file": str, "line": int, "kind": "指摘" | "質問", "text": str (≤ 200 chars)}]}`, 0–8 points |
| Posting | one PR review of type *comment* (never approve / request changes) + commit status `gate/ai-review` = success |
| Cost guard | per-PR input ≤ 30k tokens (truncate tests first); monthly budget in config (default 3 M input tokens); beyond → mock notice. Estimate: ~8k in / 1k out per PR ≈ $0.0013 → a semester of ~500 PRs ≈ ¥100 (spec 4.6 「月数百円程度」) |

**Prompt policy (system prompt, Japanese):** you are a reviewer for a high-school game class; return only
observations (指摘) and questions (質問) about bugs, mismatch between card and code, unclear names, edge cases
(no target, unit down, boss), and balance surprises; **never give the answer**: no code, no corrected snippet, no
replacement value, no step-by-step fix; ask questions that lead the student to find it; be kind and concrete;
Japanese, plain words. **Post-filter** (deterministic, after the model): drop any point containing a code fence,
a Lua statement pattern (`function `, `local `, `me:`, `=` with identifiers on both sides), or imperative fix
phrases (「〜に書き換え」「〜に変更してください」「正解は」); if all points are dropped, post 「特に指摘はありません。テストは十分ですか？」.
Tested with recorded fixtures (80-test-strategy §2). The LLM is never used at game time (spec 4.6).

## 5. Teacher merge
Teacher reads the gate summaries and the AI comments, may comment, and presses merge (rebase + ff). Library PRs carry
the label `library` (auto-added by gate 0) and need the release steps of §6.

## 6. How a merge reaches the running game

| Change | Path to the game |
|---|---|
| student content (`content/students/<id>/unit|item`) | push webhook → server ingests a `submitted` revision (40-server §11) → shown as 「承認待ち」 → approved in the next presentation / re-presentation session (spec 2.3) → used from the next scan. No rebuild |
| avatar / art | applied on ingest (not gameplay) |
| shared teacher content (`content/rules`, `content/test`, reference cards) | read at the next scan / test run |
| library extension (C#) | `main-ci` green (`.forgejo/workflows/main-ci.yml`) → the teacher updates the server by hand as in `docs/guides/install-production-ja.md` (`git pull` → `dotnet publish` → `migrate` → restart; not between scan start and publication) → effects usable in the test environment; the teacher regenerates the handout (A13) → the teacher builds the Unity Linux player with `tools/unity/build_linux.sh` and installs it on the cabinet PC (teacher guide §11.1). Until the cabinet runs the new `library_hash`, playback uses fallback frames (50-unity-client §5), so nothing breaks. A student skill that uses the new effect is a separate content PR, live after class approval (A14) |
| core / server / Unity (teacher, agents) | normal REQ flow; the same manual server update and `tools/unity/build_linux.sh` |

## 7. Implementation amendments (REQ-0009, all (proposed))
Where this section and §1–§6 differ, this section wins (logged as `decision` events).

| # | Was | Now | Why |
|---|---|---|---|
| A1 | runner = `forgejo/runner` with docker executor, job image with dotnet | our image `class-tensei-ci` (`tools/ci/Dockerfile`, debian slim + git + python3 + runner v13 binary), **host executor inside a fresh container per job** (`tools/forgejo/runner.sh`, `forgejo-runner one-job`), host dotnet SDK mounted read-only, no docker socket, not privileged, `--cap-drop ALL`, read-only root, 2 CPU / 3 GB / 512 pids | no docker socket = no host takeover by student C#; one job per container = no state between students; small image on a shared server |
| A2 | four jobs on `pull_request` | **one job on `pull_request_target`** (`.forgejo/workflows/pr-gates.yml`): checkout of base (trusted tools) + PR head (`pr/`), gates 0/1/3/4, then `tools/gates/report.py` sets the statuses `gate/ownership`, `gate/build`, `gate/ai-review`, `gate/card`, `gate/tests` and posts one Japanese summary comment per head sha | gates cannot be edited by the PR under test; one dotnet build instead of four; required checks are the five `gate/*` contexts |
| A3 | reviewer = systemd unit on the host, triggered by a PR webhook | reviewer = container `class-tensei-reviewer` in the Forgejo compose project (`tools/forgejo/compose.yaml`, unit `class-tensei-forgejo.service`); the CI job asks it (`POST /review {repo, pr, head_sha, gate_reports}`), idempotent per head sha; key + reviewer token staged into a tmpfs dir mounted read-only into that container only | reachable from the runner over the private docker network; the runner never holds the key; gate reports are available to the review |
| A4 | `max_tokens` 2000 | 4000 (`tools/ai_review/config.yaml`) | adaptive thinking (on by default on Haiku 5.5) shares `max_tokens`; cost stays ≈ ¥100/semester |
| A5 | push webhook → server directly | on devserver the webhook goes to `tools/forgejo/hookrelay.py` on the docker gateway `172.31.240.1:8942` (unit `class-tensei-hookrelay.service`), which forwards body + signature unchanged to `127.0.0.1:8920/api/hooks/forgejo` and spools the last 50 deliveries | Forgejo runs in a container and cannot reach the host loopback; in production the server receives the webhook over LAN/tunnel without the relay |
| A6 | library PR: gate 4 runs on every push | gate 4 of a **library** PR runs only after the teacher adds the label `library-run` (status `gate/tests` stays pending until then) | library PRs execute student C#; the teacher looks first |
| A7 | rule 4 "Lua files" | rule 4 (numeric literals 0/1 only) applies to `unit/skill.lua` and `item/item.lua`; student tests may use numbers (positions, durations) | tests need coordinates; tests are not part of the card/data contract |
| A8 | `{{value.<key>}}` on item cards undefined | item cards use `{{stat.<key>}}` (signed delta, `+2`/`-1`); `{{value.<key>}}` on an item card is a gate-3 error | an item has no absolute derived value of its own |
| A9 | branch rule `<id>/<topic>` informal | provisioning protects `<id>/**` for each student (push: owner + teacher) and `main` (push/merge: teacher; required: the five `gate/*` statuses; merge style **rebase** — Forgejo replays the PR commits onto main and fast-forwards, so an outdated PR needs no force-push to the protected student branch and history stays linear); student accounts are *restricted*, cannot create repos or orgs | a student cannot push to someone else's branch; linear history (PROJECT.md) |
| A10 | — | `tools/gates/check_all.sh` runs gates 1/3/4 on every student folder (main CI and fixture checks) | the fixture class and every merged state stay green |
| A11 | gate 1/3 use `Tensei.Content` | until `Tensei.Content`/`tensei-cli test` (REQ-0004/0005) are on `main`, `tools/Tensei.Gates` uses its own schema checks, MoonSharp compile check and card renderer; gate 4 runs `tensei-cli test` when `tools/Tensei.Cli` exists in the base checkout, otherwise only the structural test checks with a warning | gates usable before the engine lands; swap is local to `tools/Tensei.Gates` |
| A12 | gate 0 auto-adds the label `library` | not added; the gate-0 note names the PR kind | adding a label fires the `labeled` trigger and would run the whole job again (found by library-change-e2e, REQ-0015) |
| A13 | gate 4 library: the whole suite incl. the committed-handout check | the library test run sets `TENSEI_CATALOGUE_STALE_OK=1`: the catalogue is still generated and must list the new effect, but `docs/guides/effects-ja.md` (teacher-owned, outside the student's paths) may be stale; the teacher regenerates it after the merge | otherwise every library PR that adds an effect failed gate 4 and could not be fixed by the student (bug found by library-change-e2e, fixed in REQ-0015) |
| A14 | §6 named three deploy scripts (server deploy, a PowerShell player build, a cabinet updater) that were never written | server update = install-production guide (`git pull` → `dotnet publish` → `migrate` → restart); player = `tools/unity/build_linux.sh` (`BUILD_SUFFIX`, `LINK_LATEST=0` for test builds); a student's skill that uses a new effect is a separate content PR after the library merge and goes live after class approval (spec 2.3). Proven end to end by `tools/semester/library_change_e2e.sh` (+ Windows stage `library_change_build.sh`) | the deploy scripts were never written (§6 rewritten to the real procedure in REQ-0017); the e2e follows the documented manual procedure (teacher guide §11.1) |

Sync (§1): `tools/forgejo/sync.sh` (timer `class-tensei-forgejo-sync.timer`, every minute) runs in `push-only` mode until the
semester cut-over (`~/class_tensei_state/forgejo/sync.mode` = `both` afterwards). The private repo is refused by path and is
never mounted into Forgejo, the reviewer or a job container — proven by `tools/forgejo/tests/test_private_isolation.py`.
