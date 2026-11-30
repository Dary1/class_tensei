#!/usr/bin/env bash
# Write the usage gauges shown on the dashboard (usage.json, atomic .tmp + mv).
#
# Usage: tools/dash/usage.sh <five_hour%> <weekly_all%> <weekly_fable%> [running|paused]
# Without the 4th argument the state is derived: paused when five_hour or weekly_all >= 93.
set -euo pipefail

if [[ $# -lt 3 || $# -gt 4 ]]; then
  echo "usage: $0 <five_hour> <weekly_all> <weekly_fable> [running|paused]" >&2
  exit 2
fi
for v in "$1" "$2" "$3"; do
  [[ "$v" =~ ^[0-9]{1,3}$ ]] || { echo "usage.sh: percentages must be integers 0-100" >&2; exit 2; }
done
state=${4:-}
if [[ -z "$state" ]]; then
  if (( $1 >= 93 || $2 >= 93 )); then state=paused; else state=running; fi
fi
[[ "$state" == running || "$state" == paused ]] || { echo "usage.sh: state must be running|paused" >&2; exit 2; }

data="${CLASS_TENSEI_DASH_DATA:-$HOME/class_tensei_state/dashboard/data}"
mkdir -p "$data"
ts=$(date -u +%Y-%m-%dT%H:%M:%SZ)
tmp="$data/usage.json.tmp.$$"
jq -n --arg ts "$ts" --argjson a "$1" --argjson b "$2" --argjson c "$3" --arg s "$state" \
  '{ts:$ts,five_hour:$a,weekly_all:$b,weekly_fable:$c,state:$s}' > "$tmp"
mv -f "$tmp" "$data/usage.json"
