#!/usr/bin/env bash
# Build the Linux x86_64 cabinet player on the Windows dev machine and upload it to devserver.
#   tools/unity/build_linux.sh            → ~/class_tensei_state/builds/unity-<sha>/ on devserver (+ symlink unity-latest)
# Env: BUILD_SUFFIX (appended to the build dir name), LINK_LATEST=0 (do not move unity-latest),
#      UNITY_EDITOR (path to Unity.exe; default: the Unity Hub install of the project's version, see tools/unity/editor.sh —
#      it needs Linux Build Support (Mono)), SSH_CONFIG (default ~/.ssh/class_tensei.config), CT_SSH_HOST (host alias in it),
#      CT_BUILD_DRIVES (drive letters to try for the neutral build path, default "T U V W X Y Z")
# REQ-0023: Unity's IL post-processing writes the absolute PDB path into some player DLLs, so the project is built from
# a drive letter mapped onto the checkout (`subst`, no admin rights, removed again on exit): the DLLs then carry
# "T:\unity\Library\…" instead of the PC user's profile path. Before the upload every shipped file is scanned for the PC
# user name, the profile path and the server's home path (tools/unity/scan_player_paths.py, values from the environment
# at run time); a hit stops the build. The PC's two values are also stored in the server's state dir (pc_identity, 600)
# so that the server-side check in tools/test_all.sh --unity knows them.
set -euo pipefail
here="$(cd "$(dirname "$0")/../.." && pwd)"
proj="$here/unity"
. "$here/tools/unity/editor.sh"   # → UNITY_EXE (official editor with the Linux Mono module, or $UNITY_EDITOR)
E="$UNITY_EXE"
echo "editor: $E"
H="${CT_SSH_HOST:-devserver}"   # SSH host alias of the server in $SSHCFG
SSHCFG="${SSH_CONFIG:-$HOME/.ssh/class_tensei.config}"
sha="$(git -C "$here" rev-parse --short=10 HEAD)"
dirty=""; git -C "$here" diff --quiet || dirty="-dirty"
out="$proj/Builds/Linux"
rm -rf "$out"; mkdir -p "$proj/Logs"

drv=""
for l in ${CT_BUILD_DRIVES:-T U V W X Y Z}; do
  [ -d "/${l,,}" ] && continue                         # letter in use (Git Bash mounts every drive as /<letter>)
  if cmd //c "subst $l: $(cygpath -w "$here")" >/dev/null 2>&1 && [ -d "/${l,,}/unity" ]; then drv="$l"; break; fi
done
[ -n "$drv" ] || { echo "no free drive letter for the neutral build path (CT_BUILD_DRIVES)"; exit 2; }
unmap() { cmd //c "subst $drv: /D" >/dev/null 2>&1 || true; }
trap unmap EXIT
P="${drv}:\\unity"
echo "neutral build path: $P"
"$E" -batchmode -nographics -quit -projectPath "$P" -buildTarget Linux64 \
  -executeMethod Tensei.Cabinet.Editor.Ci.BuildLinux -tenseiOut "$P\\Builds\\Linux" -logFile "$P\\Logs\\build.log"
unmap; trap - EXIT
grep -q "\[tensei\] build Succeeded" "$proj/Logs/build.log" || { echo "build failed, see unity/Logs/build.log"; exit 2; }

rhome="$(ssh -F "$SSHCFG" "$H" 'echo $HOME')"
py="$(command -v python || command -v python3)"
"$py" "$here/tools/unity/scan_player_paths.py" "$out" --remote-home "$rhome" \
  || { echo "the player contains a PC or server path (see above) — not uploaded"; exit 4; }
printf 'pc-user=%s\npc-profile=%s\n' "${USERNAME:-}" "${USERPROFILE:-}" \
  | ssh -F "$SSHCFG" "$H" 'umask 077; cat > ~/class_tensei_state/pc_identity.tmp && mv -f ~/class_tensei_state/pc_identity.tmp ~/class_tensei_state/pc_identity'

tarball="$proj/Builds/tensei-linux-$sha$dirty.tar.gz"
tar -C "$out" --exclude='*_BackUpThisFolder_ButDontShipItWithYourGame' -czf "$tarball" .
dest="class_tensei_state/builds/unity-$sha$dirty${BUILD_SUFFIX:-}"
ssh -F "$SSHCFG" "$H" "mkdir -p ~/$dest && rm -rf ~/$dest/*"
scp -q -F "$SSHCFG" "$tarball" "$H:$dest/player.tar.gz"
ssh -F "$SSHCFG" "$H" "cd ~/$dest && tar -xzf player.tar.gz && rm player.tar.gz && chmod +x Tensei.x86_64 && { [ "${LINK_LATEST:-1}" = 0 ] || ln -sfn ~/$dest ~/class_tensei_state/builds/unity-latest; } && du -sh . && ls ~/class_tensei_state/builds/ | tail -5"
echo "uploaded $dest"
