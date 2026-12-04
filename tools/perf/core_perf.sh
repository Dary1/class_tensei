#!/usr/bin/env bash
# Performance run of the core and the Lua sandbox (REQ-0029; 80-test-strategy §8). NOT a gate: student PR gates,
# main-ci and the dotnet-test step exclude Category=Perf. This runs the Perf tests alone, after a Release build:
#   - relative bound (pass/fail): a hook call costs at most 50 Lua loop iterations (measured together, minima; ~13);
#   - generous floor (pass/fail): the 25-unit 3-minute wave runs at least 100x faster than real time (~1 000x+ normal);
#   - the absolute numbers (µs per hook, ms per wave, speedup) go to the dashboard as a trend (suite core-perf) with
#     --publish, never as a pass/fail budget.
#   tools/perf/core_perf.sh [--publish] [--no-build]      exit 0 = both bounds held
set -uo pipefail
here="$(cd "$(dirname "$0")/../.." && pwd)"
cd "$here"
. tools/env.sh
publish=0; build=1
for a in "$@"; do case "$a" in --publish) publish=1 ;; --no-build) build=0 ;; *) echo "unknown $a" >&2; exit 2 ;; esac; done
out="$(mktemp -d /tmp/ct_core_perf.XXXXXX)"
trap 'rm -rf "$out"' EXIT
if [ "$build" = 1 ]; then
  dotnet build Tensei.sln -c Release --nologo -v q > "$out/build.log" 2>&1 || { tail -20 "$out/build.log"; exit 1; }
fi
rc=0
TENSEI_HOOK_PERF_OUT="$out/hook.json" dotnet test core/tests~/Tensei.Library.Tests -c Release --no-build --nologo \
  --filter "Category=Perf" --logger "trx;LogFileName=$out/library.trx" --logger "console;verbosity=normal" || rc=1
TENSEI_PERF_OUT="$out/wave.json" dotnet test core/tests~/Tensei.Core.Tests -c Release --no-build --nologo \
  --filter "Category=Perf" --logger "trx;LogFileName=$out/core.trx" --logger "console;verbosity=normal" || rc=1
read -r metrics summary < <(python3 - "$out/hook.json" "$out/wave.json" <<'PY'
import json, sys
def load(p):
    try:
        return json.load(open(p))
    except (OSError, ValueError):
        return {}
h, w = load(sys.argv[1]), load(sys.argv[2])
m = {"hook_us": h.get("hook_us"), "hook_overhead_iters": h.get("hook_overhead_iters"),
     "wave_best_ms": w.get("best_ms"), "wave_speedup": w.get("speedup")}
args = " ".join("--metric %s=%s" % (k, v) for k, v in m.items() if v is not None)
s = ("性能（ゲートではなく傾向）：フック1回 %s µs（Luaのループ %s 回分）、25体3分ウェーブ %s ms（実時間の %s 倍）"
     % (m["hook_us"], m["hook_overhead_iters"], m["wave_best_ms"], m["wave_speedup"]))
print(args.replace(" ", ",") or "-", s)
PY
)
echo "$summary"
if [ "$publish" = 1 ]; then
  margs=(); [ "$metrics" != "-" ] && IFS=, read -r -a margs <<< "$metrics"
  python3 tools/dash/publish_test.py --suite core-perf --trx "$out/library.trx" --trx "$out/core.trx" "${margs[@]}" \
    --summary "$summary" || true
fi
exit $rc
