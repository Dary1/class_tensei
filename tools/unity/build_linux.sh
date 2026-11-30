#!/usr/bin/env bash
# Build the Linux x86_64 cabinet player on the Windows dev machine and upload it to devserver.
#   tools/unity/build_linux.sh            → ~/class_tensei_state/builds/unity-<sha>/ on devserver (+ symlink unity-latest)
# Env: BUILD_SUFFIX (appended to the build dir name), LINK_LATEST=0 (do not move unity-latest),
#      UNITY_EDITOR (path to Unity.exe 6000.6.7f1 with Linux Build Support (Mono)), SSH_CONFIG (default ~/.ssh/class_tensei.config), CT_SSH_HOST (host alias in it)
set -euo pipefail
here="$(cd "$(dirname "$0")/../.." && pwd)"
proj="$here/unity"
E="${UNITY_EDITOR:-$HOME/class_tensei/_work/unity-editor/6000.6.7f1/Editor/Unity.exe}"
H="${CT_SSH_HOST:-devserver}"   # SSH host alias of the server in $SSHCFG
SSHCFG="${SSH_CONFIG:-$HOME/.ssh/class_tensei.config}"
sha="$(git -C "$here" rev-parse --short=10 HEAD)"
dirty=""; git -C "$here" diff --quiet || dirty="-dirty"
out="$proj/Builds/Linux"
rm -rf "$out"; mkdir -p "$proj/Logs"
"$E" -batchmode -nographics -quit -projectPath "$(cygpath -w "$proj")" -buildTarget Linux64 \
  -executeMethod Tensei.Cabinet.Editor.Ci.BuildLinux -tenseiOut "$(cygpath -w "$out")" -logFile "$(cygpath -w "$proj/Logs/build.log")"
grep -q "\[tensei\] build Succeeded" "$proj/Logs/build.log" || { echo "build failed, see unity/Logs/build.log"; exit 2; }
tarball="$proj/Builds/tensei-linux-$sha$dirty.tar.gz"
tar -C "$out" --exclude='*_BackUpThisFolder_ButDontShipItWithYourGame' -czf "$tarball" .
dest="class_tensei_state/builds/unity-$sha$dirty${BUILD_SUFFIX:-}"
ssh -F "$SSHCFG" "$H" "mkdir -p ~/$dest && rm -rf ~/$dest/*"
scp -q -F "$SSHCFG" "$tarball" "$H:$dest/player.tar.gz"
ssh -F "$SSHCFG" "$H" "cd ~/$dest && tar -xzf player.tar.gz && rm player.tar.gz && chmod +x Tensei.x86_64 && { [ "${LINK_LATEST:-1}" = 0 ] || ln -sfn ~/$dest ~/class_tensei_state/builds/unity-latest; } && du -sh . && ls ~/class_tensei_state/builds/ | tail -5"
echo "uploaded $dest"
