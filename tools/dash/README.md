# Progress dashboard (`tools/dash/`)

Public, read-only: https://dash.example.jp (served on 127.0.0.1:8910 by the user unit
`class-tensei-dashboard.service`, published by `class-tensei-tunnel.service`). The user follows the
whole project only through this page: log every notable step.

## For workers

```bash
. ~/class_tensei/tools/env.sh          # dotnet, uv, and the ct_* helpers below

# timeline event (kind: start|progress|decision|test|fix|merge|blocked|done; msg = one Japanese sentence)
ct_event REQ-0007 core progress "移動と攻撃の決定的シミュレーションが動きました。"
#   = ~/class_tensei/tools/dash/event.sh REQ-0007 core progress "…"

# test-suite run (counts from flags or result files; artifacts are copied and shown inline)
ct_publish_test --suite core-unit --trx TestResults/core.trx --summary "コアの単体テスト" \
    --req REQ-0007 --agent core --artifact out/wave.png
#   = python3 ~/class_tensei/tools/dash/publish_test.py …   (--junit FILE for pytest --junitxml)

# usage gauges (state derived: paused when five_hour or weekly_all >= 93)
ct_usage 24 63 92
```

- `blocked` events appear under "要確認 / ユーザー待ち" until a later event of the same REQ has kind
  `done` or a message starting with `解決`.
- Put `Track: <name>` under the title of a REQ (infra, core, server, vision, unity, content, design,
  hardware, gates, docs, lesson, e2e, …); per-track progress is grouped by it.
- Spec coverage: edit `docs/coverage.yaml` on `main` (status: not_started | in_progress | done |
  simulated_only | needs_hardware; `reqs: [REQ-0007, …]`).
- Never put secrets, tokens or other projects' hostnames into messages or artifacts.

## Data layout (`~/class_tensei_state/dashboard/`)

```
data/events.jsonl            one JSON object per line (append under flock: events.lock)
data/tests/<suite>.json      latest run per suite
data/tests/history/<suite>.jsonl   all runs (sparkline)
data/artifacts/<suite>/<run>/…     files referenced by tests (last 5 runs per suite kept)
data/usage.json              usage gauges
site/                        generated output (index.html, version.json, …; artifacts -> data/artifacts)
```

## Pieces

- `gen.py` — renders `site/` from the `main` ref (REQ board, `docs/coverage.yaml`, git log) and `data/`.
  Read-only; each section fails independently. `python3 tools/dash/gen.py --site /tmp/x` to try locally.
- `server.py` — stdlib HTTP server; runs `gen.py` from `~/class_tensei` every 30 s; `/healthz`;
  `noindex` headers, no directory listings. Clients poll `version.json` and reload on change.
- `event.sh`, `publish_test.py`, `usage.sh` — writers (atomic).
- Units: `tools/systemd/` (`tools/systemd/install.sh` installs only `class-tensei-*` units).
