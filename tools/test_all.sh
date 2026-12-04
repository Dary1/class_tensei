#!/usr/bin/env bash
# Build and test EVERYTHING from this checkout (all tracks), e.g. on a fresh clone:
#   git clone ~/class_tensei /tmp/x && cd /tmp/x && tools/test_all.sh [--e2e] [--unity] [--publish]
# Steps: .NET solution (core, library, content, gates, stage generator) · server suites (server/ci.sh) · AI-review pytest ·
# gates over every student folder · vision suites (unit, e2e, printables, quick sim) · prism nets (REQ-0018) · secrecy red-team (all 11 probes
# against a throwaway simulation instance with a production wave) ·
# GitHub snapshot scan (REQ-0020) · docs link + named-path check · optional: Playwright web E2E (--e2e), headless Linux Unity suites (--unity, needs a player build),
# semester smoke without Unity (--e2e), player against a private server instance (--unity --e2e) ·
# leftover check (REQ-0025, last): no class_tensei simulation process older than CT_LEFTOVER_HOURS (6) outside the
# project's systemd services, and nothing left behind by this run — reported (never killed); any finding fails the step.
# Exit code = number of failed steps. --publish writes the summary as dashboard suite `all-suites`.
set -uo pipefail
here="$(cd "$(dirname "$0")/.." && pwd)"
cd "$here"
. tools/env.sh
e2e=0; unity=0; publish=0
for a in "$@"; do case "$a" in --e2e) e2e=1;; --unity) unity=1;; --publish) publish=1;; *) echo "unknown $a"; exit 2;; esac; done
out="${TEST_ALL_OUT:-/tmp/ct_test_all_$$}"; mkdir -p "$out"
export CT_TEST_ALL_RUN="$$"   # REQ-0025: every process this run starts carries it (the leftover check finds what it left)
PY="$CLASS_TENSEI_VENVS/tools/bin/python"
pass=0; fail=0; skip=0; lines=()
step() {  # name command...
  local name="$1"; shift; local t0=$(date +%s)
  if "$@" > "$out/$name.log" 2>&1; then pass=$((pass+1)); lines+=("PASS $name ($(( $(date +%s)-t0 ))s)")
  else fail=$((fail+1)); lines+=("FAIL $name ($(( $(date +%s)-t0 ))s) → $out/$name.log"); fi
  echo "${lines[-1]}"
}
skipstep() { skip=$((skip+1)); lines+=("SKIP $1 — $2"); echo "SKIP $1 — $2"; }

step dotnet-build   dotnet build Tensei.sln -c Release --nologo -warnaserror
step dotnet-test    dotnet test Tensei.sln -c Release --nologo --no-build --filter "Category!=Perf"
# REQ-0029: the performance checks alone (relative bound + generous floor; absolute numbers -> dashboard trend core-perf)
perf_args=(--no-build); [ "$publish" = 1 ] && perf_args+=(--publish)
step perf           bash tools/perf/core_perf.sh "${perf_args[@]}"
if [ "$e2e" = 1 ]; then step server-suites bash server/ci.sh --e2e; else step server-suites bash server/ci.sh; fi
if [ -d tools/ai_review/tests ]; then step ai-review-pytest "$CLASS_TENSEI_VENVS/gates/bin/python" -m pytest -q tools/ai_review/tests; else skipstep ai-review-pytest "no tests"; fi
# REQ-0024: every other Python test file, discovered (a file without a result fails; skips are listed with reasons).
# The vision venv has every test dependency except the Anthropic SDK, which only the ai-review step above needs.
step tools-pytest "$CLASS_TENSEI_VENVS/vision/bin/python" tools/py_tests.py --elsewhere vision/tests=vision --elsewhere tools/ai_review/tests=ai-review-pytest
step gates-all-students bash tools/gates/check_all.sh
step vision bash vision/ci.sh   # vision-unit, vision-e2e, printables, vision-sim-ci (quick subset)
# REQ-0018 character prism nets: fold simulation, packer proof, PDF checks, raster + physical round trips (placeholder
# renderer); with --unity also the Linux player's prism bake of 4 fictional units through the same checks
prism_args=(); [ "$unity" = 1 ] && prism_args+=(--unity); [ "$publish" = 1 ] && prism_args+=(--publish)
step prism bash tools/prism/ci.sh "${prism_args[@]}"
# Secrecy red-team, ALL 11 probes: a throwaway simulation instance (server from this checkout, fake vision/cabinet, the
# 25-student fixture, one production wave) is brought up and torn down by full_run.py; any skipped probe fails the step.
if [ -d "$CLASS_TENSEI_STATE/private" ]; then
  step secrecy-redteam "$PY" tools/secrecy/full_run.py --out "$out/redteam-instance" --junit "$out/secrecy.xml"
else skipstep secrecy-redteam "no private repo on this host (the probes need its needles)"; fi
# REQ-0020: a fresh GitHub snapshot of HEAD (exclusions, replacements) through every pre-publication scanner
step publish-scan bash tools/publish/github_publish.sh scan-head
# REQ-0021: what students can read is the whole history — no live hidden value in any commit of this checkout
if [ -d "$CLASS_TENSEI_STATE/private/balance" ]; then
  step history-leak "$CLASS_TENSEI_VENVS/gates/bin/python" tools/gates/check_history_leak.py --repo . --secrets-dir "$HOME/secrets/class_tensei"
else skipstep history-leak "no private repo on this host"; fi
step timing-scan "$PY" tools/perf/check_timing_asserts.py   # REQ-0029: no unmarked clock read in test code (80-test-strategy §8)
step docs-links bash -c '"$0" tools/docs/check_links.py && "$0" tools/docs/check_paths.py' "$PY"   # links + every named repo path exists
# REQ-0023: no PC user name, PC profile path or server home path in any file of the player (values from the environment
# and the state dir at run time; build_linux.sh stores the PC's values there)
if [ "$unity" = 1 ]; then step unity-player-paths "$PY" tools/unity/scan_player_paths.py "$CLASS_TENSEI_STATE/builds/unity-latest" --pc-file "$CLASS_TENSEI_STATE/pc_identity"; else skipstep unity-player-paths "use --unity"; fi
if [ "$unity" = 1 ]; then step unity-linux bash tools/unity/nightly_linux.sh daily resume offline; else skipstep unity-linux "use --unity"; fi
# REQ-0026: the semester driver without Unity (FakeCabinet) for one school day: first wave published and verified, 25
# pieces read through the real vision service, nothing left running (a skip — no sandbox repo — fails the step)
if [ "$e2e" = 1 ]; then
  step semester-smoke bash -c 'o=$(CT_SEMESTER_SMOKE=1 "$0" -m pytest -q -rs -p no:cacheprovider tools/semester/tests/test_no_unity.py 2>&1); r=$?; echo "$o"; [ $r = 0 ] && ! grep -q skipped <<<"$o"' "$CLASS_TENSEI_VENVS/vision/bin/python"
else skipstep semester-smoke "use --e2e"; fi
# REQ-0026: the Linux player against a private instance of the deployed game server (own_server_e2e.sh, which runs
# devserver_e2e.sh against that instance): opening, preview scan, daily wave verified by the player
if [ "$unity" = 1 ] && [ "$e2e" = 1 ]; then step unity-own-server bash tools/unity/own_server_e2e.sh "$out/own-server-e2e"
else skipstep unity-own-server "use --unity --e2e"; fi

# REQ-0025: leftovers — reported in the summary with PID, age and command line; the step fails while any exists (a known
# leftover is not hidden: stop it by hand after checking, then the step passes again)
step leftovers "$PY" tools/proc/supervise.py leftovers --run-tag "$CT_TEST_ALL_RUN" --json "$out/leftovers.json"
if [ "${lines[-1]#FAIL}" != "${lines[-1]}" ]; then
  while IFS= read -r l; do lines+=("    $l"); echo "    $l"; done < <(grep -E '^  pid ' "$out/leftovers.log")
fi

printf '%s\n' "${lines[@]}" > "$out/summary.txt"
echo "== $pass passed, $fail failed, $skip skipped (logs: $out)"
if [ "$publish" = 1 ]; then
  if [ -f "$out/secrecy.xml" ]; then
    ct_publish_test --suite secrecy-redteam --junit "$out/secrecy.xml"       --summary "秘密情報のレッドチーム：使い捨てのシミュレーション用サーバー（本番シーズンのウェーブ1回）を立てて全11項目を実行。省略があれば一括テストは失敗扱い" --artifact "$out/secrecy-redteam.log"
  fi
  ct_publish_test --suite all-suites --passed "$pass" --failed "$fail" --skipped "$skip" \
    --summary "全トラックの一括ビルド・テスト（新しいクローン）：成功 $pass、失敗 $fail、省略 $skip" --artifact "$out/summary.txt"
fi
exit "$fail"
