#!/usr/bin/env bash
# Run the Linux cabinet player headlessly on devserver at 3840×2160 against the protocol test double (or a server).
#   tools/unity/run_linux_headless.sh <scenario> [out_dir]
# scenario: daily | resume | offline | soak
# Env: BUILD (player dir, default ~/class_tensei_state/builds/unity-latest), GFX (vulkan|glcore, default: try vulkan on
#      the GPU, fall back to glcore/llvmpipe), DISPLAY_NUM (preferred 87), PORT (preferred 8925; a busy one is skipped), SOAK_WAVES, SOAK_SPEED.
set -uo pipefail
scenario="${1:?scenario}"
here="$(cd "$(dirname "$0")/../.." && pwd)"
# REQ-0025: own supervised unit — Xvfb, the player and the protocol double die with this script, however it ends
. "$here/tools/proc/supervised.sh" "unity-$scenario" "$@"
out="${2:-$HOME/class_tensei_state/unity_runs/$scenario-$(date +%Y%m%dT%H%M%S)}"
BUILD="${BUILD:-$HOME/class_tensei_state/builds/unity-latest}"
# REQ-0028: a free display and port (preferred :87 / 8925) - other projects on the shared host may hold any port
DNUM="$(python3 "$here/tools/proc/free.py" display "${DISPLAY_NUM:-87}")"; PORT="$(python3 "$here/tools/proc/free.py" port "${PORT:-8925}")"
PY="$HOME/class_tensei_state/venvs/unity-double/bin/python"
DATA="$here/unity/Assets/Tensei/Tests/Data"
mkdir -p "$out"
echo "protocol double 127.0.0.1:$PORT, display :$DNUM" > "$out/ports.txt"
[ -x "$PY" ] || { . "$here/tools/env.sh"; uv venv -q "$HOME/class_tensei_state/venvs/unity-double" && uv pip install -q --python "$PY" aiohttp numpy pillow; }
chmod +x "$BUILD/Tensei.x86_64"

# 1. expected hashes from the same player build (Mono); the server/dotnet golden files replace this once core lands
"$BUILD/Tensei.x86_64" -batchmode -nographics -logFile "$out/hashcheck.log" --tensei-hashcheck "$DATA" --tensei-hash-out "$out/expected.json" --tensei-frames-out "$out/frames" >/dev/null 2>&1
hrc=$?   # REQ-0023: the exit code is the result (0 = every bundle ran and the player shut down cleanly)
[ "$hrc" = 0 ] && [ -s "$out/expected.json" ] || { echo "hashcheck failed (exit $hrc)"; exit 3; }

# 2. virtual display (software X server; GL through Mesa llvmpipe, Vulkan through the NVIDIA ICD if available)
Xvfb ":$DNUM" -screen 0 3840x2160x24 -nolisten tcp -noreset >"$out/xvfb.log" 2>&1 &
XPID=$!
sleep 1.5
export DISPLAY=":$DNUM"

gfx_args() {
  case "${GFX:-auto}" in
    vulkan) echo "-force-vulkan" ;;
    glcore) echo "-force-glcore" ;;
    *) echo "-force-vulkan" ;;
  esac
}

start_player() {   # $1 = log suffix, $2 = autotest name
  "$BUILD/Tensei.x86_64" $(gfx_args) -screen-fullscreen 0 -screen-width 3840 -screen-height 2160 \
    -logFile "$out/player$1.log" --tensei-server "ws://127.0.0.1:$PORT/ws/cabinet" --tensei-autotest "$2" \
    --tensei-artifacts "$out" --tensei-metrics "$out/metrics$1.csv" >/dev/null 2>&1 &
  echo $!
}

double() {
  "$PY" "$here/tools/unity/protocol_double.py" --port "$PORT" --data "$DATA" --expected "$out/expected.json" \
    --artifacts "$out" --scenario "$scenario" --frames "$out/frames" \
    --soak-waves "${SOAK_WAVES:-100}" --soak-speed "${SOAK_SPEED:-20}"     --voice "${VOICE_DIR:-$HOME/class_tensei_state/voice-fixture}" --cine-students "${CINE_STUDENTS:-3}"     ${VRM_SAMPLE:+--vrm-sample "$VRM_SAMPLE"} ${VRM_STUDENT:+--vrm-student "$VRM_STUDENT"} ${VRM_ALL:+--vrm-all "$VRM_ALL"} ${CINE_PERF:+--perf} ${VRM_POLICY:+--vrm-policy "$VRM_POLICY"} ${SKIP_ENDING:+--skip-ending} 2>&1 | tee -a "$out/double.log"
  return "${PIPESTATUS[0]}"
}

# (fallback frames for the double were recorded by the hashcheck run above into $out/frames — server-made in production)

rc=0
case "$scenario" in
  offline)
    PID=$(start_player "" offline)
    sleep 25                                  # the player shows the offline screen and captures it itself
    double; rc=$?
    ;;
  resume)
    PID=$(start_player "-1" resume)
    ( double ) & DPID=$!
    for i in $(seq 1 120); do [ -f "$out/resume_phase1" ] && break; sleep 1; done
    sleep 12
    kill -9 "$PID" 2>/dev/null                # crash mid-wave
    sleep 2
    PID=$(start_player "-2" resume)
    wait "$DPID"; rc=$?
    ;;
  *)
    PID=$(start_player "" "$scenario")
    double; rc=$?
    ;;
esac
for i in $(seq 1 20); do kill -0 "$PID" 2>/dev/null || break; sleep 0.5; done
kill "$PID" 2>/dev/null
kill "$XPID" 2>/dev/null
grep -h -E "GfxDevice|Renderer:|Vendor:|Version:  |OpenGL|Vulkan" "$out"/player*.log 2>/dev/null | sort -u | head -8 > "$out/gfx.txt"
echo "artifacts: $out  rc=$rc"
exit $rc
