#!/usr/bin/env bash
# Append one event to the dashboard timeline (events.jsonl), atomically under flock.
#
# Usage: tools/dash/event.sh <REQ-NNNN|PROJECT> <agent> <kind> <msg>
#   agent: role name, e.g. infra, core, server, vision, unity, content, orchestrator
#   kind:  start | progress | decision | test | fix | merge | blocked | done
#   msg:   one Japanese sentence (shown to the user as-is)
#
# A `blocked` event stays on the "要確認 / ユーザー待ち" list until a later event of the same REQ
# has kind `done` or a message starting with "解決".
set -euo pipefail

if [[ $# -ne 4 ]]; then
  echo "usage: $0 <REQ-NNNN|PROJECT> <agent> <kind> <msg>" >&2
  exit 2
fi
req=$1 agent=$2 kind=$3 msg=$4

[[ "$req" =~ ^(REQ-[0-9]{4}|PROJECT)$ ]] || { echo "event.sh: bad REQ id '$req' (want REQ-NNNN or PROJECT)" >&2; exit 2; }
[[ "$agent" =~ ^[a-z0-9][a-z0-9_-]{0,31}$ ]] || { echo "event.sh: bad agent '$agent' (lowercase role name)" >&2; exit 2; }
case "$kind" in
  start|progress|decision|test|fix|merge|blocked|done) ;;
  *) echo "event.sh: bad kind '$kind'" >&2; exit 2 ;;
esac
[[ -n "${msg// /}" ]] || { echo "event.sh: empty message" >&2; exit 2; }

data="${CLASS_TENSEI_DASH_DATA:-$HOME/class_tensei_state/dashboard/data}"
mkdir -p "$data"
ts=$(date -u +%Y-%m-%dT%H:%M:%SZ)
line=$(jq -nc --arg ts "$ts" --arg req "$req" --arg agent "$agent" --arg kind "$kind" --arg msg "$msg" \
  '{ts:$ts,req:$req,agent:$agent,kind:$kind,msg:$msg}')

# One line < PIPE_BUF appended with O_APPEND under an exclusive lock: readers never see half a line.
exec 9>>"$data/events.lock"
flock -w 30 9
printf '%s\n' "$line" >> "$data/events.jsonl"
