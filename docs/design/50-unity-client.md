# 50 — Unity cabinet client (`unity/`)

Status: design v1 (REQ-0002). Track E implements. Consumes I1 (bundle), I5 (cabinet protocol, 40-server §12),
I6 (vision contract §2 and §5). Unity 6000.6.7f1, URP, **Linux x86_64 player, Mono scripting backend**
(proposed: MoonSharp relies on reflection; Mono avoids IL2CPP stripping issues; the cabinet CPU is ample).
Development in the Windows editor. Everything is (proposed) unless it quotes 仕様書.

## 1. Project structure

| Item | Choice |
|---|---|
| Core code | local UPM package `jp.class-tensei.core` = `file:../../core` (D2: the same source tree as dotnet). `core/package.json`; asmdefs `Tensei.Core`, `Tensei.Library`; `core/Plugins/MoonSharp.Interpreter.dll` (NuGet 2.0.0, netstandard1.6) used by both builds. .NET-only projects live in folders ending in `~` (Unity ignores them): `core/Tensei.Content~`, `core/Tensei.Analyzers~`, `core/tests~/…`; `core/Directory.Build.props` puts `bin/obj` under `core/artifacts~/`. `.meta` files under `core/` are committed (Track E creates them, Track A keeps them). |
| Packages | UniVRM `com.vrmc.vrm` (VRM 1.0 + 0.x import, v0.131.4 via git URL), Cinemachine 3 (shipped as `com.unity.cinemachine` 6.6.0 with this editor), Timeline 6.6.0, `com.unity.nuget.newtonsoft-json` 3.2.2 (the version bundled with 6000.6.7f1; core asks ≥ 3.2.1), uGUI + TextMeshPro, Noto Sans JP (OFL) font asset (JIS level 1+2 + all nickname characters, dynamic fallback) |
| Scenes | `Cabinet` (args, config, connect, board + data pane, all runtime modes — the planned `Boot` scene is merged into it, proposed REQ-0010: the whole layout is built in code by `CabinetApp`, so a separate boot scene added nothing), `Opening`, `Ending` (loaded additively, fullscreen) |
| Color space | Linear; the scan screen bypasses tonemapping/post (§4) |
| CLI args | `--tensei-server <ws url>` · `--tensei-token-file <path>` · `--tensei-autotest <scenario>` · `--tensei-hashcheck <bundle.json>` · `--tensei-bake-avatars <in> <out>` · `--output-scale 0.5` (prototype on a 1080p display: render 3840×2160, point-sample down by exactly 2) |

## 2. Modes (state machine in `Cabinet`)

| Mode | Entered on | Board | Data pane |
|---|---|---|---|
| `Offline` | no WS | last map, dimmed | 「サーバーに接続できません」, reconnect backoff 1/2/5/10 s |
| `Idle` | `board_map` | next stage map, lane arrows, entrance pulse, wall badge; units' rings at last known positions (if any) | header + next wave time, roster, announcements in log |
| `Preview` | `preview_show` | range rings + skill preview shapes for every unit, misplaced pieces flagged, 60 s | 「配置の確認」 + list of misplaced |
| `Scan` | `scan_begin` | **scan screen** (§4) | dark; optional 「スキャン中」 |
| `Wave` | `wave_play` | playback (§5) | live roster, temple HP, boss HP, log |
| `Result` | `result_show` | last frame frozen 10 s, then `Idle` with the next map | 「勝利！」/「敗北…」, gold, MVP, next stage, represent/cleared banners |
| `Vote` | `vote_show` | map dimmed | presenter's card text, votes cast / eligible, result level (never seconds) |
| `Opening` / `Ending` / `Replay` | `opening_play` / `ending_play` / `replay_play` | fullscreen scenes (§6, §7) | — |
| Error overlay | `error_show` | unchanged | red banner in the header with `message_ja` (e.g. missing nicknames) |

## 3. Screen layout (pixel exact, spec 4.2, 5.1, 5.2)

Window 3840×2160 fullscreen, origin top-left. **Board** = x 0–2159 (orthographic camera, viewport
rect (0, 0, 0.5625, 1); world: 1 unit = 1 cell, board spans (0..18, 0..−18)). **Data pane** = x 2160–3839
(uGUI canvas, reference 3840×2160, scale 1).

### 3.1 Board (pieces stand on it and hide ~105 px squares; spec 4.2 「駒が画面を隠しても遊びに支障がない」)
Rule: nothing essential is drawn only under a piece; no orientation-dependent text on the board (players stand
on all sides); all numbers go to the data pane.

| Element | Geometry (px) |
|---|---|
| Terrain | 120×120 tiles per cell (theme), keep-out ring drawn as a dark frame |
| Path / lanes | 100 px wide road centred on lane cells; chevrons 48 px every 4 cells, pointing to the temple |
| Entrance / temple | 240×240 portal at `E`; 240×240 temple on the `T` block with an HP ring r = 170 |
| Unit ring | centred on the unit position: HP arc r = 88, 12 px wide (green → red); cooldown arc r = 104, 8 px (fills; no numbers); down = grey ring + 12 pips draining; misplaced = red pulse + arrow from scanned to snapped point |
| Status icons | 32 px at radius 128 (N, E, S, W) |
| Range / skill preview | dashed 4 px ring at range; skill shape at 20 % alpha (Idle/Preview only) |
| Enemies | diameter = 2 × hit radius × 0.12 (grunt 60, brute 84, boss 168); HP bar 64×8 px 40 px above centre |
| Attacks | 0.2 s projectile from the ring edge to the target; skill shapes drawn with the exact geometry of the `skill_cast` event (35 % alpha, 0.6 s fade) |
| Effects | slow = blue tint + ice particles; stun = stars; shield = bubble; heal = green sparks; knockback = slide |

### 3.2 Data pane (local coordinates, origin at x = 2160)

| Region | Rect (x, y, w, h) | Content |
|---|---|---|
| Header | 0, 0, 1680, 200 | 「第1幕 第3ステージ　霧の街道」, wall badge 「壁」, date/time, next wave countdown or wave timer, error banner |
| Temple | 0, 200, 1680, 220 | temple HP bar 1520×64 + 「神殿 17/20」, enemies left, leaks; boss name + HP bar while a boss lives |
| Roster | 0, 420, 1680, 1300 | 2 columns × 13 rows of 840×100 cards (3 × 560 when > 26 units): face 88×88, display name 40 px, unit name 28 px, HP bar 360×20, cooldown ring 64 px (no numbers), status icons 32 px, 3 equipped item icons 40 px with author initials, ⚠ when the skill stopped (Lua error) |
| Log | 0, 1720, 1680, 440 | last 8 lines, 40 px: `lua_log` 「ミナ：氷の輪！」, downs/revives, boss kills, 「〇〇のスキルが止まった」, announcements |

## 4. Scan screen (vision-interface §2.1, §5; spec 4.4)
- On `scan_begin`: cut (no fade) to a dedicated camera that blits `vision/reference/scan_board_2160.png`
  (committed as a byte-exact copy at `unity/Assets/Tensei/Resources/Scan/scan_board_2160.png`, loaded with `Resources.Load`; an EditMode test compares it with the vision reference) at 1:1 into x 0–2159, fills the rest with SCAN_BG
  (16,16,16) — unlit shader, point filtering, no mipmaps, no post-processing, no tonemapping, sRGB-exact output;
  `fid_white` from `hello_ack` re-renders the tiles if ≠ 128. Cursor hidden.
- Send `display_ready` after the first presented frame (`WaitForEndOfFrame` + one extra frame).
- Keep until `scan_end` or a 20 s safety timeout, then return to the previous mode (or show the error banner).
- Acceptance: a headless screenshot cropped to x 0–2159 equals `scan_board_2160.png` byte for byte.
- Implementation (REQ-0010): the reference PNG is committed at `unity/Assets/Tensei/Resources/Scan/` (import settings
  forced by an `AssetPostprocessor`: sRGB, point, no mips, uncompressed); `display_ready` is sent after the scan camera's
  `RenderPipelineManager.endCameraRendering` fired and two more frames passed (WaitForEndOfFrame never resumes in
  batch-mode editors). Verified byte-exact in the editor (render to an sRGB target) and on the Linux player (back-buffer
  capture) by the suites `unity-playmode`, `unity-scan-visuals`, `unity-linux-headless`.

## 5. Wave playback
1. `wave_play` → GET bundle, check `bundle_sha256` and `library_hash`.
2. **Verify first**: `Simulation.RunToEnd(bundle)` headless (< 1 s) and compare the final hash with `final_hash`. Since REQ-0031 also the digest of the log/error texts with `text_digest` when the server sends one (a text-only difference would otherwise be shown silently); either mismatch → fallback frames.
3. Match → realtime playback: a fresh `Simulation`, `Step()` at exactly 20 ticks/s (fixed accumulator on
   `Time.unscaledDeltaTime`), render by interpolating between the previous and current `View`; `DrainEvents()` →
   effects/log. Send `wave_progress` per checkpoint and `wave_played` at the end.
4. Mismatch or different `library_hash` → **fallback**: play `/waves/{id}/frames` (server-made positions/HP/status
   every 2 ticks + events), `fallback_used: true`. The displayed outcome is therefore always the server's.
5. 3 s 「ウェーブ開始」 banner before tick 0; 1× speed (a 3–5 min wave).

## 6. Opening (spec 3.10, 4.7)
Scene `Opening`, `PlayableDirector` with a template `TimelineAsset` + Cinemachine 3 cameras; the per-student part is a
custom `NameCallTrack` whose clips are generated at runtime from `roster` (order: marker id).
| Part | Duration | Content |
|---|---|---|
| Summoning | ~15 s | light burst, throne room establishing dolly; king line `king/intro.wav` |
| Kneeling | — | all avatars kneel in rows before the throne (humanoid pose clip shared by all VRMs) |
| Name call ×N | 3.5 s each | camera cut to the student's avatar; king calls the nickname (`voice/<id>.wav`); caption with display name; the avatar raises its head |
| Finale | ~10 s | king line `king/outro.wav` 「神殿を守るのだ」; fade to the first map |
25 students ≈ 2 min. Students without consent/avatar get the neutral silhouette (40-server §2).

## 7. Ending (spec 3.10, 4.7)
Scene `Ending`, Timeline, data from `GET /api/cabinet/ending` (40-server §14):
1. **End roll**: credits scroll — title, stages with attempts and MVP, popular items (with signature), every
   student (display name, unit, item, commits, library PRs), teacher; the **MVP wave** highlight plays on the board
   area (re-simulated from its stored bundle, fast-forwarded headless to `highlight_from_tick`, then 30 s realtime).
2. **Gate of light**: avatars walk through a glowing gate one by one (3 s each, caption).
3. **Return**: the 3D-scanned classroom (`Classroom` prefab, replaceable); avatars appear at their **first-day
   seats** (seat label/x/y from the ending data mapped to the prefab's `SeatAnchors`); slow camera pan.
4. **Cut to the real classroom photo** (`/api/cabinet/photos/classroom.jpg`; the teacher's photo shows the
   powered-off cabinet in a corner), hold 10 s, end → `ending_done`.

Implementation notes (REQ-0011, proposed): opening and ending are built at runtime by `Tensei.Cinematics`
(TimelineAsset with CinemachineTrack/AudioTrack/NameCallTrack/CueTrack) inside the `Cabinet` scene instead of separate
`Opening`/`Ending` scenes; the dev-only field `max_students` shortens them for headless renders; see REQ-0011.

## 8. VRM pipeline (spec 2.2 avatar lesson)
| Step | Who / how |
|---|---|
| Source | `student.yaml` `avatar.source`: `vroid_hub` (model id; the student permitted the teacher's use, spec 2.2) → downloaded by the teacher through the VRoid Hub API with the teacher's registered application, or manually from VRoid Hub if the API does not allow it; `vrm_file` → from the repo (Git LFS) or uploaded by the teacher in `/admin/students/{id}` (drive submissions) |
| Store | server state `avatars/<id>.vrm` + `<id>.report.json` (mode 600, ≤ 60 MB, VRM 1.0 or 0.x, licence meta recorded) — never the class repo unless the student declared publication (REQ-0014, see below) |
| Bake | `--tensei-bake-avatars` (player under Xvfb) renders `faces/<id>.png` 256×256 and piece side art `art/<id>/{front,back,left,right}.png` at 300 dpi for 3×10 cm (354×1181 px) → used by the piece-net generator (Track F, spec 5.4 「側面…立ち絵を貼る」) unless the student supplied `art/`. **Prism mode (REQ-0018)**: roster `options {mode: prism, dpi, supersample, light: camera}` and per unit `vrm` (path), `slot` (stand-in colours), `pose` (`avatar.pose`: preset stand/wave/point/cheer on the normalized rig, bone overrides, VRM expression; mapped onto stand-ins) — frozen (no breathing/blink/swing), 2× supersampled, the key light turns with the camera; the applied pose is echoed in the manifest. View frames (camera right of front/right/back/left = the avatar's left/front/right/back) are tested in `PrismBakeTests` and used by the fold simulation |
| Runtime | UniVRM `Vrm10.LoadBytesAsync(bytes, canLoadVrm0X: true, ControlRigGenerationOption.Generate)`, MToon10 URP shader; authored height kept; poses on the normalized control rig (REQ-0014, below) |

### 8.1 Real VRoid models (REQ-0014, proposed)
- **Ingestion.** `student.yaml` `avatar.source`: `vroid_hub` (teacher's VRoid Hub app, `tools/avatars/import_vrm.sh vroid-fetch`),
  `vrm_private` (VRM handed to the teacher by drive/private channel, `import_vrm.sh import|batch`), `vrm_file` (in the class repo, LFS,
  only with `public: true` — the PR gate rejects it otherwise, spec 1.5), `none`. The server's `avatar` CLI validates
  (`Tensei.Server.Avatars.VrmInspector`: GLB, VRM 1.0 / 0.x, size, triangles ≤ 300 k (warn 100 k), textures ≤ 8192 px, the 15 required
  humanoid bones (+ chest/neck/toes for poses), blink, meta present) with Japanese messages and stores only valid files.
- **VRM 0.x is supported** (UniVRM migration); the report warns and recommends a 1.0 re-export; 0.x licence fields are mapped
  conservatively (`commercialUssageName: Allow` → personalProfit, licence `Other` → no redistribution/modification).
- **Licence policy** (`AvatarPolicy`): uses class display / piece print / public video → allowed / warn / blocked. No consent → blocked
  (stand-in). Self-made (default; the teacher confirms) → class display and print allowed by consent, public video only with
  `--public-consent`. Third-party (`--third-party`) → its meta governs (onlyAuthor/onlySeparatelyLicensed → blocked; public video needs
  `everyone` + `corporation`). The cabinet roster carries `avatar_url` only when class display is allowed now (consent re-checked on
  every request); `/api/cabinet/avatars/{id}.vrm` refuses otherwise. Meta authors are shown to the teacher only (may be a real name,
  spec 1.4); the end roll (`avatar_credits` in the ending JSON) credits a self-made avatar as 「アバター：<表示名>（VRoid Studio）」.
- **Runtime** (`VrmAvatar`, `VrmPoser`, `SpringDriver`): authored height kept (rescaled to 1.6 m only outside 0.9–2.3 m); poses are
  normalized-rig rotations + a per-body solve (ground contact on the skinned soles/knee, two-bone IK for the kneeling front leg, the
  hand on the raised knee, feet on the floor and hands on the desk when seated); `Vrm10Instance` applies rig, look-at (target = the
  king / the gate), blink and expressions; spring bones are stepped manually after the pose in ≤ 1/60 s sub-steps (capped) and settled
  for 2 s after every teleport; `firstPersonOnly` meshes are hidden; the meta thumbnail is dropped.
- **Budget** (`VrmLoadOptions`): up to 4 VRMs on screen keep full textures; more → the class policy (textures ≤ 1024 px, DXT5,
  no CPU copies of textures/meshes). Measured numbers: REQ-0014 Verification.
- **Bake**: standing pose with the arms closer (80°), springs settled, framing from the skinned vertices: feet on a baseline 3 % above
  the bottom, 3 % top margin, one scale for all four sides (height fit, or width fit for wide skirts/hair — never cropped); PNGs carry a
  300 dpi pHYs chunk.
- **VRoid Hub** (`VroidHubClient`, API v11): OAuth 2.0 authorization code + PKCE (S256) + state, scope `default`, refresh; model
  detail (`is_other_users_available`, VRM meta) → `POST /api/download_licenses` → `GET …/download` (302 to a presigned S3 URL, fetched
  without the bearer token) → licence revoked → import. Off until the teacher stores the application credentials (REQ-0014 Outcome).

## 9. King's voice (spec 4.7; D10)
Tool `tools/voice/` (Track E2): for each student 「<reading>よ、前へ」 and fixed king lines → HTTP API of the
a locally running Style-Bert-VITS2 server (read-only HTTP use) → `voice/<id>.wav`,
`voice/king/*.wav` in the server state; generated **offline** when a student is added or the reading changes.
Only the reading is sent, to a local service; nothing goes to video-generation AI (spec 4.7). Fallback: Open JTalk
under `~/class_tensei_state/toolchains/`.

## 10. Headless verification of the Linux player (D5)
- Build: Windows editor `-batchmode -executeMethod Tensei.Cabinet.Editor.Ci.BuildLinux -quit` (Linux Build Support,
  Mono) via `tools/unity/build_linux.sh` → tar → `~/class_tensei_state/builds/unity-<sha>/` on devserver, symlink
  `unity-latest` (proposed path, the brief's `builds/` dir). Editor: the Unity Hub install of the project's version with
  the Linux Build Support (Mono) module, resolved by `tools/unity/editor.sh` (`UNITY_EDITOR` overrides; the script
  refuses an editor without the Linux Mono playback engine). Until REQ-0022 the dev PC used a hand-made editor copy with
  the module unpacked from Unity's Mac target-support package (the official install needed elevation); REQ-0022 switched
  to the official install and showed that the two playback engines are byte-identical apart from the Authenticode
  signature of `LinuxPlayerBuildProgram.exe`.
- Neutral build path (REQ-0023): Unity's IL post-processing writes the absolute PDB path into the post-processed
  assemblies (Tensei.Cabinet, Tensei.Cinematics), out of reach of compiler options such as `-pathmap`; `build_linux.sh`
  therefore builds from a free drive letter mapped onto the checkout with `subst` (`T:\unity`, removed on exit), so no
  assembly — the core package's included — can carry the PC user's path. Before the upload
  `tools/unity/scan_player_paths.py` searches every shipped file (UTF-8 and UTF-16LE) for the PC user name, the PC
  profile path and the server's home path (values from the environment at run time, never in the repo) and stops the
  build on a hit; `tools/test_all.sh --unity` repeats the scan on `unity-latest` (step `unity-player-paths`, the PC's
  values from the state dir file `pc_identity` that the build script writes).
- Run: `tools/unity/run_linux_headless.sh <scenario>`: `Xvfb :87 -screen 0 3840x2160x24` (display and double port are
  the first free ones from :87 / 8925, `tools/proc/free.py`, REQ-0028), player windowed 3840×2160 with
  `-force-vulkan`, which renders on the server's NVIDIA GPU through the Vulkan ICD even under Xvfb;
  `GFX=glcore` falls back to Mesa llvmpipe. The protocol test double `tools/unity/protocol_double.py` (aiohttp, same
  WS + REST surface as the server) plays the scenario and drives screenshots with the §12.4 autotest messages; the dev
  server can do the same once it implements §12.4.
- Scenarios: `daily` (idle map, scan screen, missing/extra pieces, vision down, preview, verified wave, result, vote,
  wall stage with boss, hash mismatch → fallback frames), `resume` (player killed mid-wave, restarted, resumes with
  `resume_tick`), `offline` (no server: offline screen, then reconnect), `soak` (100+ consecutive waves, memory/frame
  time per wave). Checks: `tools/unity/check_artifacts.py` (byte-exact scan crop vs the vision reference, layout
  rectangles, sizes) and `tools/unity/soak_report.py`; all published by `tools/unity/nightly_linux.sh`.
- Determinism across runtimes: `--tensei-hashcheck <bundle.json|dir> [--tensei-hash-out f] [--tensei-frames-out dir]`
  (`-batchmode -nographics`) prints `TENSEI_HASH <file> <final_hash> <outcome> <end_tick>`; the edit-mode test
  `MonoReproducesDotnetGoldenHashes` runs every `tests/golden` bundle under Unity Mono against the CoreCLR expectations.
- Exit codes are results (REQ-0023): headless runs (`--tensei-hashcheck`, `--tensei-bake-avatars`) end through
  `HeadlessExit` — `Application.Quit(code)` from an `Update` a few frames after the first scene, never from the
  `BeforeSceneLoad` hook (quitting there crashed the Linux player at exit in about half of the runs). hashcheck: 0 = all
  bundles ran, 3 = a bundle failed; bake: 0, or 4 on an exception. `run_linux_headless.sh`, the prism renderer,
  `media.sh` and `nightly_linux.sh` fail on a non-zero exit or a failed check.
- Results: suites `unity-editmode`, `unity-playmode`, `unity-scan-visuals`, `unity-linux-headless`, `unity-soak`.

## 11. Asset and placeholder policy
- Every visual/audio asset starts as a placeholder: procedural or CC0 (Kenney, Quaternius, ambientCG); each listed in
  `unity/Assets/ThirdParty/LICENSES.md`. Replaceable prefabs: `ThroneRoom`, `King`, `GateOfLight`, `Classroom`
  (3D scan, spec 4.7), `ClassroomPhoto`, theme tile sets, enemy sprites.
- Placeholder classroom = procedural room with a desk grid; placeholder photo = generated card 「教室の写真（差し替え）」.
- No student data is passed to generative video/image services (spec 4.7). Large assets (scan, VRMs) are not in git
  history except via LFS; the 3D scan will live in `unity/Assets/External~/` (planned; created when the scan arrives) until imported by the teacher.
- Teacher keys (optional wireless keyboard, spec 5.3): F1 status overlay, F5 reconnect, F9 replay last wave, Ctrl+Shift+Q quit.
