#!/usr/bin/env bash
# Run a test command N times and count failures — the robustness numbers of a timing-sensitive test (REQ-0029).
#   tools/perf/repeat.sh --runs N [--spinners K] [--out DIR] [--label L] -- CMD [ARG …]
# --spinners K starts K busy loops for the duration (artificial CPU load INSIDE the caller's cgroup: run this under
#   `tools/proc/supervise.py run --cpu-quota 100% …` so the test and the load share one core and nothing else on the
#   shared host is loaded). Each failed run keeps its log (DIR/fail-<i>.log); DIR/summary.json has the counts and the
#   names of the failed tests (xUnit "Failed <name>" / pytest "FAILED <name>" lines).
set -uo pipefail
runs=10; spinners=0; out="/tmp/ct_repeat_$$"; label=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --runs) runs="$2"; shift 2 ;;
    --spinners) spinners="$2"; shift 2 ;;
    --out) out="$2"; shift 2 ;;
    --label) label="$2"; shift 2 ;;
    --) shift; break ;;
    *) echo "unknown arg: $1" >&2; exit 2 ;;
  esac
done
[[ $# -gt 0 ]] || { sed -n '2,7p' "$0" >&2; exit 2; }
(( spinners <= 2 )) || { echo "at most 2 spinners (the shared host)" >&2; exit 2; }
mkdir -p "$out"
spin=()
for ((k = 0; k < spinners; k++)); do bash -c 'while :; do :; done' & spin+=($!); done
trap '[[ ${#spin[@]} -gt 0 ]] && kill "${spin[@]}" 2>/dev/null' EXIT
pass=0; fail=0; t0=$(date +%s)
: > "$out/failed_tests.txt"
for ((i = 1; i <= runs; i++)); do
  if "$@" > "$out/run.log" 2>&1; then pass=$((pass + 1))
  else
    fail=$((fail + 1)); cp "$out/run.log" "$out/fail-$i.log"
    grep -hoE '^\s*Failed [^ ]+|^FAILED [^ ]+' "$out/run.log" | sed -E 's/^\s*(Failed|FAILED) //' | sed "s/^/$i /" >> "$out/failed_tests.txt"
  fi
  echo "run $i/$runs: pass $pass fail $fail ($(( $(date +%s) - t0 )) s)" > "$out/progress.txt"
done
python3 - "$out" "$label" "$runs" "$pass" "$fail" "$spinners" "$(( $(date +%s) - t0 ))" "$*" <<'PY'
import collections, json, sys
out, label, runs, ok, bad, spin, secs, cmd = sys.argv[1:9]
names = collections.Counter(l.split(" ", 1)[1].strip() for l in open(out + "/failed_tests.txt") if " " in l.strip())
json.dump({"label": label, "runs": int(runs), "passed": int(ok), "failed": int(bad), "spinners": int(spin),
           "seconds": int(secs), "cmd": cmd, "failed_tests": dict(names.most_common())},
          open(out + "/summary.json", "w"), ensure_ascii=False, indent=1)
print(json.dumps({"label": label, "runs": int(runs), "failed": int(bad), "failed_tests": dict(names.most_common())}, ensure_ascii=False))
PY
