# Resolve the Windows Unity editor for the PC-side scripts (sourced, not executed). REQ-0022.
#   . tools/unity/editor.sh     → sets UNITY_EXE (POSIX path of Unity.exe) or returns 2 with a message
# Order: $UNITY_EDITOR (any path to Unity.exe, e.g. from a PC-side env file) → the standard Unity Hub install of the
# project's own editor version (unity/ProjectSettings/ProjectVersion.txt) under "Program Files". No PC-specific path
# lives in the repo. The editor must have Linux Build Support (Mono) installed (Unity Hub → Installs → Add modules);
# UNITY_NEED_LINUX=0 skips that check (editor-only use, e.g. the EditMode/PlayMode tests).
_ct_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
_ct_ver="$(sed -n 's/^m_EditorVersion: *//p' "$_ct_root/unity/ProjectSettings/ProjectVersion.txt" | tr -d '\r')"
if [ -n "${UNITY_EDITOR:-}" ]; then
  UNITY_EXE="$UNITY_EDITOR"
else
  _ct_pf="${PROGRAMFILES:-C:\\Program Files}"
  UNITY_EXE="$_ct_pf\\Unity\\Hub\\Editor\\$_ct_ver\\Editor\\Unity.exe"
fi
UNITY_EXE="$(cygpath -u "$UNITY_EXE")"   # Git Bash on Windows (the scripts that source this call cygpath anyway)
if [ ! -f "$UNITY_EXE" ]; then
  echo "Unity editor $_ct_ver not found at $UNITY_EXE — install it with Unity Hub or set UNITY_EDITOR" >&2
  return 2
fi
_ct_lss="$(dirname "$UNITY_EXE")/Data/PlaybackEngines/LinuxStandaloneSupport/Variations"
if [ "${UNITY_NEED_LINUX:-1}" = 1 ] && [ ! -d "$_ct_lss/linux64_player_nondevelopment_mono" ]; then
  echo "the editor at $UNITY_EXE has no Linux Build Support (Mono) — add the module in Unity Hub (Installs → Add modules)" >&2
  return 2
fi
export UNITY_EXE
unset _ct_root _ct_ver _ct_pf _ct_lss
