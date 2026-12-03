#!/usr/bin/env bash
# Windows stage of library-change-e2e (REQ-0015): rebuild the Linux cabinet player with the merged student library and
# deploy it to the waiting simulation run (60-pr-gates §6 「teacher builds the Unity Linux player」).
#   tools/semester/library_change_build.sh <run_dir on devserver>
# Reads <run>/build_request.json, clones <run>/sandbox.git (the sandbox main after the merge) into a disposable local
# clone, builds with tools/unity/build_linux.sh into ~/class_tensei_state/builds/unity-<sha>-lce WITHOUT moving
# unity-latest (other tracks use it), writes <run>/new_build and removes the local clone.
# Env: SSH_CONFIG, CT_SSH_HOST, UNITY_EDITOR (see tools/unity/editor.sh), LCE_CLONE (local clone dir), LIBRARY_FROM (a warm unity/Library
#      to copy as import cache; optional), LCE_KEEP=1 keeps the clone.
set -euo pipefail
run="${1:?run dir on devserver}"
SSHCFG="${SSH_CONFIG:-$HOME/.ssh/class_tensei.config}"
work="${LCE_CLONE:-$HOME/class_tensei/_work/clones/req-0015-lce}"
H="${CT_SSH_HOST:-devserver}"
cache="${LIBRARY_FROM:-$HOME/class_tensei/_work/clones/req-0012-fresh/unity/Library}"
sha="$(ssh -F "$SSHCFG" "$H" "cat '$run/build_request.json'" | sed -n 's/.*"sha": *"\([0-9a-f]*\)".*/\1/p')"
[ -n "$sha" ] || { echo "no build request in $run"; exit 2; }
rm -rf "$work"
GIT_SSH_COMMAND="ssh -F $SSHCFG" git clone -q "$H:$run/sandbox.git" "$work"
[ "$(git -C "$work" rev-parse HEAD)" = "$sha" ] || { echo "sandbox mirror is not at $sha"; exit 2; }
[ -f "$work/core/Tensei.Library/Extensions/moka/SparkChain.cs" ] || { echo "the merged extension is missing"; exit 2; }
if [ -d "$cache" ] && [ ! -d "$work/unity/Library" ]; then cp -r "$cache" "$work/unity/Library"; fi
BUILD_SUFFIX="-lce" LINK_LATEST=0 bash "$work/tools/unity/build_linux.sh"
dest="class_tensei_state/builds/unity-$(git -C "$work" rev-parse --short=10 HEAD)-lce"
ssh -F "$SSHCFG" "$H" "test -x ~/$dest/Tensei.x86_64 && echo \$HOME/$dest > '$run/new_build.tmp' && mv '$run/new_build.tmp' '$run/new_build' && cat '$run/new_build'"
[ "${LCE_KEEP:-0}" = 1 ] || rm -rf "$work"
