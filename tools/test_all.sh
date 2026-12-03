#!/usr/bin/env bash
# Build and test EVERYTHING from this checkout (all tracks), e.g. on a fresh clone:
#   git clone ~/class_tensei /tmp/x && cd /tmp/x && tools/test_all.sh [--e2e] [--unity] [--publish]
# Steps: .NET solution (core, library, content, gates, stage generator) · server suites (server/ci.sh) · AI-review pytest ·
# gates over every student folder · vision suites (unit, e2e, printables, quick sim) · prism nets (REQ-0018) · secrecy red-team (all 11 probes
# against a throwaway simulation instance with a production wave) ·
# GitHub snapshot scan (REQ-0020) · docs link + named-path check · optional: Playwright web E2E (--e2e), headless Linux Unity suites (--unity, needs a player build).
# Exit code = number of failed steps. --publish writes the summary as dashboard suite `all-suites`.
set -uo pipefail
here="$(cd "$(dirname "$0")/.." && pwd)"
cd "$here"
. tools/env.sh
e2e=0; unity=0; publish=0
for a in "$@"; do case "$a" in --e2e) e2e=1;; --unity) unity=1;; --publish) publish=1;; *) echo "unknown $a"; exit 2;; esac; done
out="${TEST_ALL_OUT:-/tmp/ct_test_all_$$}"; mkdir -p "$out"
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
step dotnet-test    dotnet test Tensei.sln -c Release --nologo --no-build
if [ "$e2e" = 1 ]; then step server-suites bash server/ci.sh --e2e; else step server-suites bash server/ci.sh; fi
if [ -d tools/ai_review/tests ]; then step ai-review-pytest "$CLASS_TENSEI_VENVS/gates/bin/python" -m pytest -q tools/ai_review/tests; else skipstep ai-review-pytest "no tests"; fi
step tools-pytest "$CLASS_TENSEI_VENVS/gates/bin/python" -m pytest -q -p no:cacheprovider tools/secrecy/test_redteam_login.py tools/secrecy/test_full_run.py tools/secrecy/test_avatar_leaks.py tools/docs/test_check_paths.py tools/publish/test_check_export.py tools/publish/test_github_publish.py tools/gates/tests/test_history_leak.py tools/dash/test_mini_md.py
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
step docs-links bash -c '"$0" tools/docs/check_links.py && "$0" tools/docs/check_paths.py' "$PY"   # links + every named repo path exists
# REQ-0023: no PC user name, PC profile path or server home path in any file of the player (values from the environment
# and the state dir at run time; build_linux.sh stores the PC's values there)
if [ "$unity" = 1 ]; then step unity-player-paths "$PY" tools/unity/scan_player_paths.py "$CLASS_TENSEI_STATE/builds/unity-latest" --pc-file "$CLASS_TENSEI_STATE/pc_identity"; else skipstep unity-player-paths "use --unity"; fi
if [ "$unity" = 1 ]; then step unity-linux bash tools/unity/nightly_linux.sh daily resume offline; else skipstep unity-linux "use --unity"; fi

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
