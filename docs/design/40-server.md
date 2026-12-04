# 40 — Game server (`server/Tensei.Server`)

Status: design v1 (REQ-0002), **frozen interface I5 (cabinet protocol, §12)**. Track C implements; E and F build
against §12; D against §13. ASP.NET Core 8 + SQLite (D4); server-rendered Razor Pages, mobile-first, Japanese UI,
no external CDN (works on a school LAN without internet). Everything is (proposed) unless it quotes 仕様書.

## 1. Process and configuration

| Item | Value |
|---|---|
| Listen | `127.0.0.1:8920` (D11). Dev instance public as `https://game.example.jp` through a Cloudflare tunnel |
| Unit | `class-tensei-server.service` (systemd user unit), `Restart=always` |
| Projects | `server/Tensei.Server` (web + scheduler), references `core/Tensei.Core`, `core/Tensei.Library`, `core/Tensei.Content~` (folder names: 50-unity-client §1) |
| Time zone | `Asia/Tokyo` for every schedule and "day" |

`appsettings.json` keys (`Tensei:` prefix, overridable by env `Tensei__X`):

| Key | Default |
|---|---|
| `StateDir` | `~/class_tensei_state/server` |
| `PrivateRepoPath` | `~/class_tensei_state/private` |
| `ContentRepoUrl` | `http://127.0.0.1:8940/class/tensei.git` |
| `ContentMirror` | `<StateDir>/content-mirror` (bare) |
| `ForgejoApiUrl` / `ForgejoTokenFile` | `http://127.0.0.1:8940/api/v1` / `~/secrets/class_tensei/forgejo_server_token` |
| `ForgejoWebhookSecretFile` | `~/secrets/class_tensei/forgejo_webhook_secret` |
| `CabinetTokenFile` | `~/secrets/class_tensei/cabinet_token` |
| `VisionUrl` | `http://127.0.0.1:8931` |
| `PublicBaseUrl` | `http://127.0.0.1:8920` (the URL printed on login slips; a deployment sets its own, e.g. the dev instance in `~/class_tensei_state/server/server.env`, read by the unit) |

Secrets listed above are created by Track C/D and registered in `docs/SECRETS.md` (not published).

## 2. Accounts and auth (spec 1.4, 4.8)

- **Students** log in with a teacher-issued **login code** only (8 chars from `23456789ABCDEFGHJKMNPQRSTUVWXYZ`,
  shown as `KM7Q-4TZP`; stored as ASP.NET `PasswordHasher` hash; looked up through an HMAC index column).
  Printed slips: a printable HTML page shown once after issuing codes (§15). Lost code → teacher regenerates.
- **Teacher**: single admin account, password set with `dotnet Tensei.Server.dll admin set-password` (hash in DB).
- Cookie auth (30-day sliding), antiforgery on all forms, login rate limit 10/min/IP.
- **Cabinet** (Unity): bearer token from `CabinetTokenFile` on `/ws/cabinet` and `/api/cabinet/*`.
- Stored per student: id, nickname, reading (kana, for the king's voice), marker id, `name_public`,
  `avatar_consent`, first-day seat. Nothing else (spec 4.8). If `name_public = 0` the student is shown by unit
  name only and the king says 「勇者よ」; if `avatar_consent = 0` a neutral silhouette avatar is used (spec 1.5).
- Attendance is never recorded (spec 3.2: absent students' units fight; expected pieces = all students, 4.4).

## 3. Database (SQLite, `<StateDir>/tensei.db`, WAL, migrations in code)

```sql
students(id TEXT PK, nickname TEXT NOT NULL, nickname_reading TEXT, marker_id INTEGER UNIQUE NOT NULL,
  login_code_hash TEXT NOT NULL, login_code_index TEXT UNIQUE NOT NULL, name_public INTEGER NOT NULL DEFAULT 1,
  avatar_consent INTEGER NOT NULL DEFAULT 0, seat_label TEXT, seat_x REAL, seat_y REAL,
  active INTEGER NOT NULL DEFAULT 1, created_at TEXT NOT NULL)
teacher(id INTEGER PK CHECK(id=1), display_name TEXT, password_hash TEXT NOT NULL)
revisions(id INTEGER PK, student_id TEXT NOT NULL, kind TEXT CHECK(kind IN('unit','item')), commit_sha TEXT,
  tree_id TEXT, status TEXT CHECK(status IN('submitted','approved','superseded','invalid')), ingested_at TEXT,
  approved_at TEXT, session_id INTEGER, error TEXT, UNIQUE(student_id, kind, tree_id))
levels(student_id TEXT, measure TEXT CHECK(measure IN('cooldown','price')), level INTEGER CHECK(level BETWEEN 1 AND 10),
  provisional INTEGER, session_id INTEGER, set_at TEXT, PRIMARY KEY(student_id, measure))
vote_sessions(id INTEGER PK, kind TEXT CHECK(kind IN('presentation','patch','represent')), title TEXT,
  status TEXT CHECK(status IN('draft','open','applied','cancelled')), provisional INTEGER, created_at TEXT,
  applied_at TEXT, represent_request_id INTEGER)
vote_items(id INTEGER PK, session_id INTEGER, ord INTEGER, subject_id TEXT, measure TEXT, revision_id INTEGER,
  needs_approval INTEGER, status TEXT CHECK(status IN('pending','open','closed')), round INTEGER DEFAULT 1,
  result_level INTEGER, result_approved INTEGER, votes_counted INTEGER, opened_at TEXT, closed_at TEXT)
votes(item_id INTEGER, round INTEGER, voter_id TEXT, level INTEGER, approve INTEGER, cast_at TEXT,
  PRIMARY KEY(item_id, round, voter_id))
calibrations(session_id INTEGER, voter_id TEXT, measure TEXT, anchor TEXT CHECK(anchor IN('low','mid','high')),
  level INTEGER, PRIMARY KEY(session_id, voter_id, measure, anchor))
game(id INTEGER PK CHECK(id=1), started_at TEXT, current_stage TEXT, consecutive_losses INTEGER, cleared_at TEXT,
  paused INTEGER, season TEXT)
days(date TEXT PK, status TEXT, stage_id TEXT, wave_id INTEGER, note TEXT)
scans(id INTEGER PK, date TEXT, reason TEXT CHECK(reason IN('daily','preview','manual')), started_at TEXT,
  finished_at TEXT, ok INTEGER, error_code TEXT, result_json TEXT)
waves(id INTEGER PK, date TEXT, stage_id TEXT, stage_sha256 TEXT, bundle_sha256 TEXT, outcome TEXT, temple_hp INTEGER,
  end_tick INTEGER, final_hash TEXT, sim_ms INTEGER, mvp_id TEXT, created_at TEXT, published_at TEXT,
  unity_hash_ok INTEGER, fallback_used INTEGER)
wave_unit_stats(wave_id INTEGER, student_id TEXT, damage INTEGER, healing INTEGER, shield INTEGER, taken INTEGER,
  kills INTEGER, downs INTEGER, casts INTEGER, lua_errors INTEGER, mvp_score INTEGER, PRIMARY KEY(wave_id, student_id))
gold_ledger(id INTEGER PK, student_id TEXT, delta INTEGER, reason TEXT CHECK(reason IN('start','wave','purchase','admin')),
  ref TEXT, created_at TEXT)
inventory(student_id TEXT, item_id TEXT, price_paid INTEGER, bought_at TEXT, PRIMARY KEY(student_id, item_id))
equipment(student_id TEXT, slot INTEGER CHECK(slot BETWEEN 1 AND 3), item_id TEXT, PRIMARY KEY(student_id, slot),
  UNIQUE(student_id, item_id))
announcements(id INTEGER PK, kind TEXT, title TEXT, body TEXT, payload_json TEXT, created_at TEXT, show_until TEXT)
represent_requests(id INTEGER PK, stage_id TEXT, opened_at TEXT, session_id INTEGER, closed_at TEXT)
test_runs(id INTEGER PK, student_id TEXT, created_at TEXT, status TEXT, request_json TEXT, result_path TEXT, error TEXT)
settings(key TEXT PK, value_json TEXT)
audit(id INTEGER PK, at TEXT, actor TEXT, action TEXT, detail_json TEXT)
```
Gold balance = `SUM(delta)`; never negative (purchase checks in one transaction). Files: `waves/<id>/bundle.json`,
`result.json`, `frames.json.gz` (fallback/test viewer), `test-runs/<id>/…`, `avatars/<id>.vrm`, `faces/<id>.png`,
`voice/<id>.wav`, `photos/classroom.jpg`. Nightly backup (`sqlite3 .backup` + tar of the state dir and private
repo) to `~/class_tensei_state/backup/server-YYYYMMDD.tgz`, 30 kept.

## 4. Student pages (Japanese, `/`)

| Route | Content |
|---|---|
| `/login`, `/logout` | login code |
| `/` | my unit (HP/ATK/range/speed values, skill, cooldown **level**), gold, equipped items, today's stage and next wave time, announcements, open vote link |
| `/unit` | rendered cards (approved and, if any, 「承認待ち」 submitted revision), revision history, voted levels (「（仮）」 when provisional) |
| `/shop` | all approved items: card, 「作：〇〇」, price, owners count; buy button (disabled when locked/owned/insufficient) |
| `/equip` | 3 slots, owned items; change while unlocked |
| `/records` | per wave: date, stage, result, my damage/healing/shield/taken/kills/downs/casts/MVP; totals; gold history; purchases (spec 4.2 「戦績」) |
| `/logs` | my unit's log lines, warnings and Lua errors per wave (spec 4.2 「ログ」) |
| `/waves`, `/waves/{id}` | class wave history: date, stage, result, temple HP, MVP nickname, top 3 contributors |
| `/items/{id}` | item card |
| `/vote` | live voting (§6) |
| `/test` | test-wave environment (§9) |
| `/preview` | button 「配置を確認」 → preview scan (§8.4) |

## 5. Teacher pages (`/admin`)

| Route | Content / actions |
|---|---|
| `/admin` | status: game state, today's day state, Unity/vision health, alerts (scan failures, represent request, invalid revisions, Lua errors) |
| `/admin/students` | create/edit (id, nickname, reading, marker id, name_public, avatar_consent, seat), regenerate code, deactivate, slips PDF |
| `/admin/content` | revisions per student (submitted/approved), ingest log, re-ingest button |
| `/admin/sessions`, `/admin/sessions/{id}` | create session (§6), run console: open/close item, revote, show/hide on cabinet, apply |
| `/admin/game` | start game, pause/resume scheduler, scan now, run wave now, preview now, skip day, force run with last-known positions, stage progress, play opening/ending, replay a wave on the cabinet |
| `/admin/schedule` | §8.1 settings, holidays |
| `/admin/announcements` | post an info banner |
| `/admin/vision` | `/health`, annotated snapshot, mount check, calibration buttons (proxy to vision §3.4–3.5) |
| `/admin/ending` | preview of the ending data (§14), seat map editor |
| `/admin/audit` | audit log |
| `/admin/prism`, `/admin/prism/jobs/{id}` | character prism print (REQ-0018): units (thumbnail, nickname, id, marker, avatar, pose), ids `1,3,5-9` / student ids / `all` plus ticks, options (margin, gap, guide, paper, shared cut lines), live sheet count (`GET /admin/prism/plan`), background job (one at a time, `tools/prism/prism.sh make` in its own systemd user scope when available), progress page, PDF inline/download (`/admin/prism/jobs/{id}/pdf[?download=1]`), thumbnails `/admin/prism/face/{id}.png` — all teacher-only; identical requests reuse the finished PDF. Config `Tensei:Prism*` (tool, renderer, player, cache dir, scope limits). REQ-0019: units = active students (their imported private VRM when consent + `piece_print` allow) + **extra pieces** (table `prism_units`, VRM in `<state>/avatars/extra/`, CLI `prism-unit`; not students: no login/content/scan/wave); unusable VRMs listed as 「使用不可」 and left out per unit; a background thumbnail job; every derived response `Cache-Control: private, no-store`; students and anonymous get 401 / the login redirect |

## 6. Voting (spec 2.2, 2.3, 2.4, 3.8; resolves 3.11 「投票の集計方法」)

### 6.1 Sessions and items
| Session kind | When | Items | Values |
|---|---|---|---|
| `presentation` | lesson 3 (発表会) | per student: `cooldown` (unit) + `price` (item), each with `needs_approval = 1` for the first revision | **provisional** (spec 2.4) |
| `patch` | 「調整パッチ回」 after real play (teacher schedules; suggested after 5 school days) | per student: `cooldown` + `price` of the approved revisions | final |
| `represent` | 再発表のコマ (spec 2.3, opened by §6.6) | per student: `cooldown` (each re-presents the skill); a pending unit rework (may change the role: stats, skill, trigger — spec 2.3) → that item `needs_approval`; a pending item rework → extra `price` item with `needs_approval` | final |

### 6.2 Flow
1. Teacher opens an item → shown on `/vote` (students poll `/api/vote/state` every 2 s) and on the cabinet data
   pane (`vote_show`). The card is rendered from the revision being voted on.
2. Voters pick a level **1–10** (cooldown: 「短い 1 … 10 長い」; price: 「安い 1 … 10 高い」) and, if
   `needs_approval`, 「承認する／しない」. Votes can be changed while the item is open.
3. **The author cannot vote** on their own items (server rejects; UI hides) (spec 3.8). The teacher does not vote.
4. Teacher closes → result computed (§6.4) and shown as a **level only**.
5. **Teacher-forced revote** (spec 3.8): `round += 1`, item reopens, earlier rounds are kept for audit, ignored.
6. When every item is closed the teacher **applies** the session: `levels` updated (provisional flag per kind),
   approvals executed (revision → `approved`, previous → `superseded`). Effective from the next scan.

### 6.3 Calibration with the reference cards (spec 2.4 「基準カード」, 3.8 「段階の意味は正規化する」)
On first entry to a session each voter rates the three teacher reference cards of each measure in the session
(`content/reference_cards/*`, anchors **low = 2, mid = 5, high = 8**). Skippable (then identity mapping).

Normalisation of voter v: piecewise-linear `f_v` through the points `(1,1), (a_low,2), (a_mid,5), (a_high,8), (10,10)`
where `a_*` are v's ratings of the cards. Points with equal x are merged (keep the anchor); if the x sequence is not
strictly increasing (e.g. `a_low ≥ a_mid`) the identity mapping is used. Normalised vote = `f_v(raw)` kept in
thousandths (integer).

### 6.4 Aggregation (proposed: median, as suggested by spec 3.11)
- Collect normalised votes of the current round. **Median**; for an even count the mean of the two middle values.
- Round half up to an integer, clamp 1…10 → `result_level`.
- Quorum: at least `min(5, eligible voters)` votes, else the result is 「票不足」 and the teacher must revote or keep
  the previous level.
- Approval (`needs_approval`): approved iff `yes ≥ no` among voters who answered (abstaining allowed).
  Not approved → the old revision stays (the student may rework and resubmit).
- Individual votes are never shown to anyone; the teacher sees counts and a histogram of normalised values.

### 6.5 Hidden cooldown mapping
Only levels are stored, displayed or sent to browsers. Seconds exist only in `private/balance/cooldown_seconds.yaml`,
inside production bundles (served only to the cabinet token) and in the sim. Templates render `{{cooldown}}` as a
level. The test environment uses a flat 6 s (§9). The Unity data pane shows cooldown as a ring without numbers.

### 6.6 Re-presentation trigger (spec 2.3, 3.9)
After a published loss: `consecutive_losses += 1`; on reaching **3** → insert `represent_requests`, post
announcement `represent` (cabinet banner 「再発表のコマを開きます」, web home), admin alert. Daily waves continue
(the teacher may pause). Applying a `represent` session closes the request and sets `consecutive_losses = 0`.
A further 3 losses open a new request. Pending reworks (spec 2.3 last bullet) wait for a `represent` session.

## 7. Shop and equipment (spec 3.7, 4.2)
- `POST /shop/buy/{itemId}`: item approved and priced, not owned, balance ≥ price, not locked → ledger `purchase`
  (−price) + inventory row, one transaction.
- `POST /equip {slot, item_id|null}`: item owned, not equipped in another slot, not locked.
- **Lock**: from scan start until the wave is published (and during an open preview scan); UI says 「ウェーブ中は変更できません」.
- Equipment at scan start is what the bundle uses.

## 8. Scheduler and daily sequence (spec 3.9, 4.3, 4.4)

### 8.1 Settings (`settings` table, `/admin/schedule`)
| Key | Default | Meaning |
|---|---|---|
| `scan_time` | `"12:00:00"` | daily scan start (spec 4.4 「時刻は設定で変えられる」) |
| `school_days` | `[1,2,3,4,5]` | ISO weekdays |
| `holidays` | `[]` | dates without waves |
| `retry_interval_s` | 60 | rescan interval after a failed scan |
| `retry_window_min` | 15 | automatic retries stop after this |
| `catchup_until` | `"15:00:00"` | a missed scan (server down) still runs until then |
| `scan_duration_s` | 5.0 | passed to vision (spec 4.4 「約5秒」) |
| `weekly_announce_weekday` | 5 | Friday, after the wave (or 15:00 if no wave) |
| `preview_enabled`, `preview_cooldown_s`, `preview_blackout_min` | true, 120, 15 | preview scans |
| `paused` | false | scheduler pause |

### 8.2 Day state machine
`idle → scanning → (scan_failed ↺ retry) → simulating → playing → published` | `skipped` | `needs_teacher`.
Driven by a hosted service ticking every second; every transition is persisted in `days` and the audit log.

| Step | Action | Failure handling |
|---|---|---|
| T = scan_time, school day, game started, not cleared, not paused | lock equipment; `scanning` | — |
| Unity check | Unity connected? | wait ≤ 60 s, else `scan_failed: UNITY_OFFLINE` |
| Scan screen | WS `scan_begin` → wait `display_ready` (≤ 5 s) | timeout → `scan_failed: DISPLAY_TIMEOUT` |
| Scan | `POST {VisionUrl}/scan {expected_ids: all active students' marker ids, duration_s: 5, wait: true}` (vision-interface §3.2) | HTTP error → `VISION_DOWN`; `ok:false` → vision `error_code` |
| End | WS `scan_end` with ok / missing nicknames / unexpected ids | — |
| Retry | every 60 s while within 15 min | after the window → `needs_teacher` (admin: retry, force run with last-known positions for *missing* ids only, skip day). Unexpected pieces must be removed physically |
| Simulate | build bundle (approved revisions, levels → cooldown ticks, equipment, placements, current stage); `Simulation.RunToEnd` in a worker with 60 s timeout; store bundle/result | exception → `needs_teacher` (a core bug, never a student's: Lua errors are contained) |
| Play | WS `wave_play`; Unity replays | Unity offline or no `wave_played` within `end_tick/20 + 60 s` → publish anyway, `fallback_used` |
| Publish | gold ledger for all active students, `wave_unit_stats`, stage progression, represent check, weekly announcement check; WS `result_show`, then `board_map` of the next stage; unlock | — |

A day is "played" once published; a `run wave now` by the teacher (lesson 3) counts as that day's wave.
If the server was down at T and starts before `catchup_until`, the sequence starts immediately.

### 8.3 Starting the game
`/admin/game` 「ゲーム開始」 sets `started_at`, `current_stage = 1-1`, grants start gold, plays the opening
(§12 `opening_play`); then 「今すぐウェーブ」 runs the first wave in lesson 3 (spec 2.2 「ウェーブを1回実行して終わる」).

### 8.4 Preview scan (proposed)
Any student may press 「配置を確認」: same scan as §8.2 (reason `preview`, dark board ~7 s), then WS
`preview_show` → the board draws every unit's range ring and its skill `preview` shape for 60 s and flags
misplaced pieces. Global cooldown 120 s; disabled 15 min before `scan_time`, during waves, votes, opening, ending.

## 9. Test-wave environment (spec 4.3)
- Page `/test`: choose **source** (`approved` / `main` / one of *my* branches `refs/heads/<id>/*` in Forgejo),
  **map** (`content/test/maps`), **test wave** (`content/test/waves`), tap a cell grid to place my unit and set
  its facing, choose fixed test allies (`content/test/allies`, spec 「味方はテスト用の固定ユニット」) and their
  cells, choose items (owned + my own). Request JSON = 30-content-format §9.
- Button 「自分のテストを実行」 runs my `tests/*.lua` (20-lua-api §8) on the chosen source.
- Execution: one background worker, ≤ 1 queued run per student, ≤ 30 runs per student per day; results: outcome,
  stats, log, warnings, errors, and `frames.json.gz` (positions/HP every 2 ticks) for the browser 2D replay
  (canvas, vanilla JS).
- **Production waves cannot be run** (spec): the runner only accepts ids that exist under `content/test/`; the
  bundle builder for `mode: "test"` has no access path to the private repo.
- **Hidden cooldown stays hidden**: test bundles use `cooldown_seconds_all_levels: 6` from
  `content/test/test_rules.yaml` for every level, so timing a skill in the test environment reveals nothing
  about the production table. Rationale: a different but plausible cadence keeps tests useful (the skill fires
  several times per run) while making the level→seconds mapping unobservable outside the noon wave.

## 10. Records, logs, announcements (spec 2.5, 4.2)
- Per wave and student: `wave_unit_stats`; full log in `result.json`. Personal pages filter by student.
- **Weekly most-bought item** (spec 2.5): on `weekly_announce_weekday` after publication, count `inventory.bought_at`
  in the ISO week (Mon–Sun, Asia/Tokyo) per item; announce the top item(s) (ties: all) with author signature, or
  「今週は購入がありませんでした」. Shown on the cabinet (`announce`, until the next day's scan) and on `/`.

## 11. Content ingest (how a merge reaches the game; 60-pr-gates §6)
Forgejo push webhook (`POST /api/hooks/forgejo`, HMAC-SHA256 with the webhook secret) on `main` → `git fetch`
into the mirror → for each `content/students/<id>/{unit,item}` whose tree id changed: validate with
`Tensei.Content` (schema, Lua compiles, card renders) → `revisions` row `submitted` (or `invalid`). Shared content
(`content/rules`, `content/test`, `content/reference_cards`) is read at the mirror's `main` head at scan time; the
commit used is recorded in the bundle. Avatars: `student.yaml` changes trigger the avatar fetch job (50-unity §8).

## 12. Cabinet protocol (I5)

### 12.1 WebSocket `GET /ws/cabinet` (header `Authorization: Bearer <cabinet token>`)
Envelope (both directions): `{"type": "<name>", "seq": 17, "ts": "2027-04-12T12:00:00+09:00", "data": {…}}`.
One cabinet connection at a time (a new one replaces the old). Ping every 15 s (`ping`/`pong`).

| Type (server → Unity) | `data` |
|---|---|
| `hello_ack` | `{"server_version": "1.0.0", "library_hash": "3f9a…", "fid_white": 128, "scan_bg": 16, "board_px": 2160}` |
| `roster` | `{"units": [{"id": "mina", "display_name": "ミナ", "unit_name": "氷の魔導士ミナ", "marker_id": 7, "skill_name": "氷の輪", "preview": {"shape": "self_circle", "radius": 2}, "avatar_url": "/api/cabinet/avatars/mina.vrm", "face_url": "/api/cabinet/faces/mina.png", "equipped": [{"id": "ken", "name": "疾風の靴", "author": "ケン"}]}]}` |
| `board_map` | `{"stage": {"id": "1-3", "name": "霧の街道", "act": 1, "index": 3, "wall": false, "theme": "forest", "map": {"rows": […], "lanes": […]}}, "next_wave_at": "…", "attempt": 2, "consecutive_losses": 1, "game_state": "running"}` — never contains `groups` |
| `scan_begin` | `{"scan_id": "20270412T120000-3f2a", "reason": "daily"}` |
| `scan_end` | `{"scan_id": "…", "ok": false, "error_code": "MISSING_PIECES", "message_ja": "駒が見つかりません：ミナ、ケン", "missing": [{"marker_id": 7, "display_name": "ミナ"}], "unexpected": [31], "retry_at": "…"}` |
| `preview_show` | `{"placements": [{"unit": "mina", "x": 5230, "y": 8120, "facing": 90, "misplaced": false}], "duration_s": 60}` |
| `wave_play` | `{"wave_id": 42, "bundle_url": "/api/cabinet/waves/42/bundle", "bundle_sha256": "…", "final_hash": "a1b2…", "checkpoints_url": "/api/cabinet/waves/42/checkpoints", "speed": 1.0}` |
| `result_show` | `{"wave_id": 42, "stage_id": "1-3", "outcome": "win", "temple_hp": 17, "gold": 140, "mvp": {"id": "mina", "display_name": "ミナ"}, "next_stage_id": "1-4", "represent_opened": false, "cleared": false}` |
| `announce` | `{"kind": "weekly_top_item", "title_ja": "今週いちばん買われたアイテム", "body_ja": "疾風の靴（作：ケン）18個", "until": "…"}` (kinds: `weekly_top_item`, `represent`, `info`, `cleared`) |
| `vote_show` / `vote_hide` | `{"session_id": 3, "item_id": 51, "subject": "ミナ", "measure": "cooldown", "card_text": "…", "votes_cast": 17, "eligible": 24, "phase": "open", "result_level": null}` |
| `opening_play` | `{"roster_url": "/api/cabinet/roster", "voice_base_url": "/api/cabinet/voice/"}` |
| `ending_play` | `{"ending_url": "/api/cabinet/ending"}` |
| `replay_play` | `{"wave_id": 17, "from_tick": 3200, "bundle_url": "…"}` |
| `error_show` / `error_clear` | `{"code": "VISION_DOWN", "message_ja": "カメラに接続できません"}` |

| Type (Unity → server) | `data` |
|---|---|
| `hello` | `{"client": "unity", "version": "1.0.0", "core_commit": "4ffdee3", "library_hash": "3f9a…", "screen": [3840, 2160]}` |
| `display_ready` | `{"scan_id": "…"}` — after the first presented frame of the scan screen (vision-interface §5) |
| `wave_progress` | `{"wave_id": 42, "checkpoint": 12, "hash": "…"}` (each checkpoint) |
| `wave_played` | `{"wave_id": 42, "final_hash": "…", "hash_ok": true, "text_ok": true, "first_mismatch": null, "fallback_used": false}` (`text_ok` since REQ-0031) |
| `opening_done` / `ending_done` / `replay_done` | `{}` |
| `log` | `{"level": "info|warn|error", "message": "…"}` |

### 12.2 REST (cabinet token)
`GET /api/cabinet/waves/{id}/bundle` (bundle JSON) · `/waves/{id}/checkpoints` (array of hex) ·
`/waves/{id}/frames` (fallback frames, gz JSON) · `/roster` · `/avatars/{id}.vrm` · `/faces/{id}.png` ·
`/voice/{id}.wav` · `/voice/king/{line}.wav` · `/ending` (§14) · `/photos/classroom.jpg`.

### 12.3 Additive fields and the fallback-frames format (proposed, REQ-0010)
Additive only (old clients/servers ignore them):
- `wave_play.resume_tick` (int, default 0): resume a wave after a cabinet restart. Unity verifies as usual,
  fast-forwards headless to that tick and continues in real time. The server sends it when a cabinet (re)connects while
  a wave is `playing` and no `wave_played` arrived (tick ≈ seconds since `wave_play` × 20). A `wave_play` for the wave
  Unity is already showing is ignored.
- `wave_play.frames_url` (optional; default `/api/cabinet/waves/{id}/frames`).
- `wave_play.text_digest` (REQ-0031; string or null): first 16 hex of SHA-256 over the wave's log and error lines
  (`WaveResult.TextDigest`, stored as `text_digest` in `result.json`). Unity verifies the state hash **and** this digest;
  a text mismatch plays the fallback frames (which carry the server's texts) and reports `hash_ok: false`,
  `text_ok: false` in `wave_played`. Null for results recorded before REQ-0031 (and the stub engine): the state hash alone
  is checked, so old recorded waves still verify.
- `preview_show.placements[]`: optional `snapped_x`, `snapped_y` (lu, the core's snapped position; Unity draws the arrow
  from `x,y` to it) and `range` (lu, basic-attack range for the dashed ring).
- `scan_end.unexpected[]`: ints (marker ids) or objects `{"marker_id", "display_name"}` — both accepted.
- `hello.autotest`: scenario name or null (dev only, see §12.4).
- Unity sends `wave_played` reliably: it is queued while offline and flushed after the next `hello_ack`.

`/waves/{id}/frames` (gz JSON) is the CoreWaveEngine output: `{"wave_id", "every": 2, "end_tick", "units": [{"slot","id","misplaced"}],
"frames": [{"t", "temple", "u": [[x,y,hp,max_hp,shield,down,cd_remaining,cooldown_ticks]…], "e": [[spawn_id,type,x,y,hp,max_hp,boss]…]}],
"events": [SimEvent JSON as in 10-game-rules §18, refs "u3"/"e17"]}`; optional `outcome`, `temple_max`, and per frame
`spawned`/`killed`/`leaked`/`pending`. Unity takes enemy radii/names and facings from the bundle when it has one.

### 12.4 Dev-only autotest messages (proposed, REQ-0010)
Honoured only when the player runs with `--tensei-autotest <scenario>` (never in production): server → Unity
`autotest_capture {"name"}` (screenshot of the presented frame to `--tensei-artifacts`), `autotest_state {}`,
`autotest_quit {"code"}`; Unity → server `autotest_captured {name, path, width, height, sha256, mode, banner, panel, log,
layout:{board,pane,header,temple,roster,log: [x,y,w,h] screen px}, metrics}` and `autotest_state {…same without the shot…}`.
Used by `tools/unity/protocol_double.py` (protocol test double) and available to the dev server for e2e runs.

## 13. Other endpoints
`GET /healthz` · `POST /api/hooks/forgejo` · `GET /api/vote/state` · `POST /api/vote/{itemId}` ·
`POST /api/vote/calibration` · `POST /api/test/runs` · `GET /api/test/runs/{id}` · `POST /api/preview`.
Admin JSON for automation and the semester simulation (teacher auth or the `sim` token in dev only):
`POST /api/admin/clock` (dev-only fake clock), `POST /api/admin/game/{start|scan|wave|skip|pause}`,
`POST /api/admin/sessions`, `POST /api/admin/sessions/{id}/items/{itemId}/{open|close|revote}`,
`POST /api/admin/sessions/{id}/apply`.

## 14. End-roll statistics (spec 3.10, 4.7 「Git とログから集計」)
`GET /api/cabinet/ending` (cached after clear):
```json
{"cleared_at": "…", "school_days": 63, "waves": 71, "wins": 15, "losses": 56,
 "stages": [{"id": "1-1", "name": "…", "attempts": 1, "cleared_at": "…", "mvp": {"id": "mina", "display_name": "ミナ"}}],
 "mvp_wave": {"wave_id": 70, "stage_id": "3-5", "temple_hp": 1, "highlight_from_tick": 3600},
 "popular_items": [{"id": "ken", "name": "疾風の靴", "author": "ケン", "purchases": 18}],
 "students": [{"id": "mina", "display_name": "ミナ", "unit_name": "…", "item_name": "…", "commits": 14,
               "library_prs": 1, "mvp_count": 5, "seat": {"label": "B-3", "x": 2.1, "y": 4.4}}],
 "teacher": "…"}
```
- **MVP wave** (proposed): the winning wave with the lowest final temple HP (the closest victory); ties → later
  stage, then later date; highlight = its last 30 s. Per-stage MVP = `mvp` of the winning wave of that stage.
- **Popular items**: top 5 by total purchases.
- **Git**: `git log` on the content mirror per `content/students/<id>/` (commit count, author = Forgejo login);
  library PRs = merged PRs touching `core/Tensei.Library/Extensions/<id>/` (Forgejo API).

## 15. Implementation notes (proposed, REQ-0006 / REQ-0007)

Additive refinements made while implementing; none changes I5 (§12) message names or fields.

| Topic | As implemented |
|---|---|
| Login slips (§2) | Codes exist only as hashes, so slips cannot be produced later: issuing codes (create / regenerate / regenerate all) shows a printable A4 HTML page **once** (`/admin/students/codes?batch=…`, held in memory 15 min). Replaces `codes.pdf` (no CJK font embedding; the teacher prints to PDF from the browser). |
| Sessions (§2) | `auth_epoch` column on `students`: regenerating a code or deactivating a student invalidates every cookie of that student on the next request. Teacher cookie: 12 h, not persistent. |
| Additive columns (§3) | `students.auth_epoch`; `revisions.spec_json` (parsed yaml + lua + card of the revision, so bundles and pages never need git at scan time); `days.phase, attempts, first_attempt_at, next_attempt_at, deadline, scan_id, error_code, updated_at` (persisted state machine); `scans.scan_id`. |
| Lock (§7) | Also during `needs_teacher` (the scan has started and nothing is published yet); `skipped` unlocks. |
| Start gold (§8.3) | Granted when the account is created (10-game-rules §13), not again at 「ゲーム開始」. |
| Day machine (§8.2) | A restart while the scan screen is up starts a fresh scan attempt; a restart while `playing` re-sends `wave_play` after the cabinet's next `hello`. Retries stop when the next retry would fall after `first_attempt + retry_window_min` → `needs_teacher`. A further loss while a represent request is still open does not open a second one. |
| Ending (§14) | Clearing 3-5 sends `result_show`, then `ending_play` automatically. |
| Bundles | Stored and served as the core's canonical text (`BundleJson.Write`), so `bundle_sha256` = SHA-256 of the served bytes; an additive top-level `content_commit` records the shared-content commit. |
| Fallback frames (§12.2 `/frames`) | gzip JSON `{"wave_id", "every": 2, "end_tick", "units": [{"slot","id","misplaced"}], "frames": [{"t","temple","u": [[x,y,hp,max_hp,shield,down,cd_remaining,cooldown_ticks]], "e": [[spawn_id,type,x,y,hp,max_hp,boss]]}], "events": [SimEvent…]}`. Cabinet token only (contains cooldown ticks). |
| Test environment (§9) | Every run executes **out of process** (`Tensei.Server.dll test-run <id>`) with a GC heap hard limit (512 MB) and a wall-clock kill (60 s); the child gets no path to the private repo. Only `content/test` map/wave names (`^[a-z][a-z0-9_]*$`) are accepted; a branch source must be the student's own `refs/heads/<id>/*`. |
| Voting (§6) | Normalisation in thousandths, integer, round half up; one item open at a time; a rejected rework keeps the old revision **and its old level**; 「票不足」 keeps the previous level; the calibration skip is remembered by the browser only. |
| Dev instance | `server/deploy.sh` publishes into `~/class_tensei_state/server/app`; until the real services exist it uses a provisional private repo (`~/class_tensei_state/server/dev-private`, made by `tools/Tensei.StageGen/make_dev_private.sh`), the monorepo as content source and the real vision service on **127.0.0.1:8931** (`class-tensei-vision.service`, deployed by `vision/deploy.sh --dev`) with a synthetic placement-driven camera of the class ids 0–24 that renders only while a scan runs; the fake vision service (`tools/Tensei.FakeVision`, :8932) is kept for tests only (retired as a unit in REQ-0001). A preview/scan needs a connected cabinet (the Unity player, or `tools/Tensei.FakeCabinet` for a check). |
