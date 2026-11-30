#!/usr/bin/env bash
# Allocate the next REQ number and create docs/REQ/todo/REQ-NNNN-<slug>.md.
# The counter lives outside the repo in ~/class_tensei_state/req/ (flock; monotonic).
# Usage: tools/new_req.sh <slug>
set -euo pipefail

slug="${1:-}"
if [[ ! "$slug" =~ ^[a-z0-9][a-z0-9-]*$ ]]; then
  echo "usage: $0 <slug>  (lowercase letters, digits, hyphens)" >&2
  exit 2
fi

state="${CLASS_TENSEI_STATE:-$HOME/class_tensei_state}/req"
mkdir -p "$state"
chmod 700 "${state%/req}" 2>/dev/null || true

repo="$(git -C "$(dirname "$0")" rev-parse --show-toplevel)"

exec 9>"$state/counter.lock"
flock 9
last=0
[[ -s "$state/counter" ]] && last="$(cat "$state/counter")"
next=$((last + 1))
echo "$next" > "$state/counter.tmp"
mv -f "$state/counter.tmp" "$state/counter"
flock -u 9

id="$(printf 'REQ-%04d' "$next")"
file="$repo/docs/REQ/todo/$id-$slug.md"
cat > "$file" <<EOF
# $id — $slug

Track: 

## Goal

## Spec

## Decisions

## Open questions

## Verification

## Commits

## Outcome
EOF
echo "$file"
