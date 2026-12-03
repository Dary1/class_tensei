#!/usr/bin/env bash
# Run the Unity EditMode/PlayMode test suites of this checkout in the Windows editor (batch mode). REQ-0022.
#   tools/unity/editor_tests.sh [EditMode] [PlayMode]      (default: both)
# Env: UNITY_EDITOR (see tools/unity/editor.sh), TEST_FILTER (Unity -testFilter, default: all tests),
#      TENSEI_SAMPLE_VRM / TENSEI_SAMPLE_VRM0 / TENSEI_PRIVATE_VRM (VRM files outside the repo; tests that need a missing
#      one are skipped by the suites themselves).
# Writes unity/Artifacts/results-<mode>.xml (NUnit 3) and unity/Logs/test-<mode>.log; prints one RESULT line per mode
# and every test that did not pass. Exit 1 if a mode failed or produced no results.
set -uo pipefail
here="$(cd "$(dirname "$0")/../.." && pwd)"
P="$here/unity"
UNITY_NEED_LINUX=0 . "$here/tools/unity/editor.sh" || exit 2
echo "editor: $UNITY_EXE"
modes=("$@"); [ ${#modes[@]} -gt 0 ] || modes=(EditMode PlayMode)
py="$(command -v python || command -v python3)"
filter=(); [ -n "${TEST_FILTER:-}" ] && filter=(-testFilter "$TEST_FILTER")
mkdir -p "$P/Artifacts" "$P/Logs"
rc=0
for mode in "${modes[@]}"; do
  res="$P/Artifacts/results-$mode.xml"; rm -f "$res"
  t0=$(date +%s)
  "$UNITY_EXE" -batchmode -projectPath "$(cygpath -w "$P")" -runTests -testPlatform "$mode" "${filter[@]}" \
    -testResults "$(cygpath -w "$res")" -logFile "$(cygpath -w "$P/Logs/test-$mode.log")"
  echo "$mode exit $? ($(( $(date +%s)-t0 ))s)"
  "$py" - "$res" <<'PY' || rc=1
import sys, xml.etree.ElementTree as ET
try:
    r = ET.parse(sys.argv[1]).getroot()
except Exception as e:
    print("RESULT none", e); sys.exit(1)
print("RESULT", {k: r.get(k) for k in ("total", "passed", "failed", "skipped", "duration")})
for tc in r.iter("test-case"):
    if tc.get("result") != "Passed":
        m = tc.find(".//message")
        print(tc.get("result"), tc.get("fullname"), (m.text or "")[:600] if m is not None else "")
sys.exit(0 if r.get("failed") == "0" and r.get("total") not in (None, "0") else 1)
PY
done
exit $rc
