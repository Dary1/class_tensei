#!/usr/bin/env bash
# Remove class_tensei's OWN stale build/test outputs on devserver (REQ-0012). Dry run by default.
#   tools/cleanup.sh [--apply] [--keep-builds N] [--keep-runs N] [--tmp-age-h H]   (prints free space before/after)
# Never touches anything outside ~/class_tensei_state, ~/class_tensei_worktrees and /tmp/ct_* | /tmp/tensei-*
# owned by us; never prunes docker globally; keeps the REQ worktrees themselves (only bin/obj of REQs in done/),
# the Unity build `unity-latest` points at, the newest N other builds and the newest N runs of every kind.
set -uo pipefail
apply=0; keep_builds=1; keep_runs=1; tmp_age_h=12
while [ $# -gt 0 ]; do case "$1" in
  --apply) apply=1;; --keep-builds) keep_builds="$2"; shift;; --keep-runs) keep_runs="$2"; shift;;
  --tmp-age-h) tmp_age_h="$2"; shift;; *) echo "unknown arg $1" >&2; exit 2;; esac; shift; done
ST="${CLASS_TENSEI_STATE:-$HOME/class_tensei_state}"; WT="$HOME/class_tensei_worktrees"; MAIN="${CLASS_TENSEI_MAIN:-$HOME/class_tensei}"
total=0
rm_path() {  # path reason
  local p="$1" kb; [ -e "$p" ] || return 0
  kb=$(du -sk "$p" 2>/dev/null | cut -f1); total=$((total + ${kb:-0}))
  printf '%s %8d MB  %s  (%s)\n' "$([ $apply = 1 ] && echo DEL || echo dry)" $(( ${kb:-0} / 1024 )) "$p" "$2"
  [ $apply = 1 ] && rm -rf -- "$p"
}
free_before=$(df -Pk "$HOME" | awk 'NR==2{print $4}')
# 1. Unity player builds: keep the unity-latest target + newest N others.
latest=$(readlink -f "$ST/builds/unity-latest" 2>/dev/null || true)
n=0
for d in $(ls -1dt "$ST"/builds/unity-*/ 2>/dev/null); do
  d="${d%/}"; [ -L "$d" ] && continue; [ "$(readlink -f "$d")" = "$latest" ] && continue
  n=$((n+1)); [ $n -le "$keep_builds" ] && continue
  rm_path "$d" "old Unity build"
done
# 2. Unity run outputs: keep the newest N per kind (kind = name without a trailing -N / -timestamp).
declare -A seen
for d in $(ls -1dt "$ST"/unity_runs/*/ 2>/dev/null); do
  d="${d%/}"; k=$(basename "$d" | sed -E 's/-(try)?[0-9T]+$//; s/-full$//')
  seen[$k]=$(( ${seen[$k]:-0} + 1 )); [ "${seen[$k]}" -le "$keep_runs" ] && continue
  rm_path "$d" "old run of kind $k (results are on the dashboard)"
done
# 2b. Semester-simulation runs (REQ-0017): the newest N runs stay whole; a run still being written (any file changed in the
#     last 60 min) is never touched; every older run keeps its reports (report.json/.html, *.md, the run log) under
#     sim/_reports/<run>/ and loses the bulk (frames, vision/unity/server state, the published app, screenshots).
n=0
for d in $(ls -1dt "$ST"/sim/*/ 2>/dev/null); do
  d="${d%/}"; b=$(basename "$d"); [ "$b" = _reports ] && continue
  if [ -n "$(find "$d" -newermt '-60 minutes' -print -quit 2>/dev/null)" ]; then echo "keep $d (written in the last hour: in progress)"; continue; fi
  n=$((n+1)); [ $n -le "$keep_runs" ] && { echo "keep $d (newest run, whole)"; continue; }
  if [ $apply = 1 ]; then
    mkdir -p "$ST/sim/_reports/$b"
    for f in "$d"/report.json "$d"/report.html "$d"/*.md "$d.log" "$d.commit" "$d.exit"; do [ -f "$f" ] && cp -p "$f" "$ST/sim/_reports/$b/"; done
  fi
  rm_path "$d" "old semester-simulation run (reports kept in sim/_reports/$b)"; [ $apply = 1 ] && rm -f "$d.log" "$d.commit" "$d.exit"
done
# 2c. Caches (REQ-0017): only what the tools themselves call unused. uv: `uv cache prune`; Playwright: browser
#     revisions that no installed Playwright package (live .links target, or the NuGet package in our cache) needs, and
#     .links entries whose package is gone. NuGet packages stay (any build may restore them; re-download costs network).
if [ -d "$ST/cache/uv" ] && command -v uv >/dev/null 2>&1; then
  kb0=$(du -sk "$ST/cache/uv" | cut -f1)
  if [ $apply = 1 ]; then UV_CACHE_DIR="$ST/cache/uv" uv cache prune >/dev/null 2>&1 || true; fi
  kb1=$(du -sk "$ST/cache/uv" | cut -f1); total=$((total + kb0 - kb1))
  printf '%s %8s     %s  (%s)\n' "$([ $apply = 1 ] && echo DEL || echo dry)" "$(( (kb0 - kb1) / 1024 )) MB" "$ST/cache/uv" "uv cache prune (dry run: not measured)"
fi
PW="$ST/cache/ms-playwright"
if [ -d "$PW" ]; then
  need=$(mktemp)
  for l in "$PW"/.links/*; do
    [ -f "$l" ] || continue; tgt=$(cat "$l")
    if [ -f "$tgt/browsers.json" ]; then echo "$tgt/browsers.json" >> "$need.files"
    else [ $apply = 1 ] && rm -f "$l"; echo "$([ $apply = 1 ] && echo DEL || echo dry)        0 MB  $l  (Playwright link to a removed install)"; fi
  done
  for f in "$ST"/cache/nuget/microsoft.playwright/*/.playwright/package/browsers.json; do [ -f "$f" ] && echo "$f" >> "$need.files"; done
  [ -f "$need.files" ] && python3 - "$need.files" > "$need" <<'PY'
import json, sys
for f in open(sys.argv[1]).read().split():
    for b in json.load(open(f)).get("browsers", []):
        n = b["name"].replace("-", "_")
        print(f"{n}-{b['revision']}")
        if n == "chromium":   # chromium also needs the headless shell of the same revision
            print(f"chromium_headless_shell-{b['revision']}")
PY
  if [ -s "$need" ]; then
    for d in "$PW"/*-*/; do d="${d%/}"; grep -qx "$(basename "$d")" "$need" || rm_path "$d" "Playwright browser no installed package needs"; done
  fi
  rm -f "$need" "$need.files"
fi
# 3. bin/obj of REQ worktrees whose REQ is done (rebuildable; the worktrees stay).
for w in "$WT"/req-*/; do
  w="${w%/}"; num=$(basename "$w" | sed -E 's/^req-([0-9]+).*/\1/')
  git -C "$MAIN" ls-tree --name-only main "docs/REQ/done/" 2>/dev/null | grep -q "REQ-$num-" || continue
  while IFS= read -r p; do rm_path "$p" "build output of a done REQ worktree"; done < <(
    find "$w" -type d \( -name bin -o -name obj -o -name 'artifacts~' \) -prune -not -path '*/node_modules/*' \
      -not -path '*/unity/*' 2>/dev/null)
done
# 4. Our throwaway dirs in /tmp older than H hours (fresh clones, staged tarballs).
while IFS= read -r p; do rm_path "$p" "stale /tmp throwaway (> ${tmp_age_h} h)"; done < <(
  find /tmp -maxdepth 1 -user "$(id -un)" \( -name 'ct_*' -o -name 'ct-*' -o -name 'tensei-*' \) -mmin +$((tmp_age_h*60)) 2>/dev/null)
free_after=$(df -Pk "$HOME" | awk 'NR==2{print $4}')
echo "total $([ $apply = 1 ] && echo removed || echo removable): $((total/1024)) MB; free before $((free_before/1024/1024)) GB, after $((free_after/1024/1024)) GB"
echo "not touched (needed or shared): toolchains, venvs, NuGet packages, live uv/Playwright cache entries, forgejo data, docker images class-tensei-ci/-reviewer (in use), ~/.cache/*"
