#!/usr/bin/env bash
# End-to-end: the Linux cabinet player against the real dev game server (REQ-0006, :8920) on devserver.
#   tools/unity/devserver_e2e.sh [out_dir]
# The server drives everything through I5 (board_map, scan_begin/end with FakeVision, wave_play, result_show); this
# script only presses the teacher's automation buttons (sim token, dev mode) and records the X display with ffmpeg.
# Secrets are passed as files/headers and never printed.
# Automation must use its OWN server instance (tools/unity/own_server_e2e.sh); the shared dev instance (:8920) is
# for read-only/demonstration use only (orchestrator rule after REQ-0010 moved its stage once).
set -uo pipefail
here="$(cd "$(dirname "$0")/../.." && pwd)"
. "$here/tools/proc/supervised.sh" "unity-devserver" "$@"   # REQ-0025: Xvfb, player, ffmpeg end with it
out="${1:-$HOME/class_tensei_state/unity_runs/devserver-$(date +%Y%m%dT%H%M%S)}"
BUILD="${BUILD:-$HOME/class_tensei_state/builds/unity-latest}"
SRV="${SRV:-http://127.0.0.1:8920}"
DNUM="$(python3 "$here/tools/proc/free.py" display "${DISPLAY_NUM:-88}")"   # REQ-0028: a free display
SIM="${SIM_FILE:-$HOME/secrets/class_tensei/sim_token}"
CAB="${CAB_FILE:-$HOME/secrets/class_tensei/cabinet_token}"
WS="ws://${SRV#http://}/ws/cabinet"
mkdir -p "$out"
api() { curl -s -m 60 -X "$1" -H "Authorization: Bearer $(cat "$SIM")" -H 'Content-Type: application/json' "$SRV$2" ${3:+-d "$3"}; echo; }
shot() { ffmpeg -loglevel error -y -f x11grab -video_size 3840x2160 -i ":$DNUM" -frames:v 1 "$out/$1.png"; }

echo "state before: $(api GET /api/admin/state | head -c 600)" > "$out/steps.log"
Xvfb ":$DNUM" -screen 0 3840x2160x24 -nolisten tcp -noreset >"$out/xvfb.log" 2>&1 & XPID=$!
sleep 1.5
DISPLAY=":$DNUM" "$BUILD/Tensei.x86_64" -force-vulkan -screen-fullscreen 0 -screen-width 3840 -screen-height 2160 \
  -logFile "$out/player.log" --tensei-server "$WS" --tensei-token-file "$CAB" \
  --tensei-metrics "$out/metrics.csv" >/dev/null 2>&1 & PID=$!
con=0
for i in $(seq 1 60); do api GET /api/admin/state | grep -q '"cabinet":true' && { con=1; break; }; sleep 1; done
if [ "$con" = 1 ]; then echo "cabinet connected after ${i}s"; else echo "cabinet NOT connected after 60s"; fi >> "$out/steps.log"
sleep 3; shot 01_connected_idle
# a video of the whole run (2 fps, scaled to 1920×1080 to keep it small)
ffmpeg -loglevel error -y -f x11grab -framerate 2 -video_size 3840x2160 -i ":$DNUM" -vf scale=1920:1080 -c:v libx264 -preset veryfast -crf 30 -t 420 "$out/run.mp4" & FPID=$!
st="$(api GET /api/admin/state)"
if echo "$st" | grep -q -E '"started(At|_at)":null'; then
  echo "start: $(api POST /api/admin/game/start)" >> "$out/steps.log"     # → opening_play (full opening, ~2 min)
  for i in $(seq 1 30); do sleep 5; [ $i = 3 ] && shot 02_opening_name_call; done
fi
sleep 3; shot 02_after_start
# dev only: move the server's fake clock to the next day so that a fresh wave can run (reset at the end)
[ -n "${CLOCK_SET:-}" ] && echo "clock: $(api POST /api/admin/clock "{\"set\":\"$CLOCK_SET\"}")" >> "$out/steps.log"
echo "scan: $(api POST /api/admin/game/scan)" >> "$out/steps.log"
for i in 1 2 3 4 5 6; do sleep 1; shot "03_scan_$i"; done
sleep 6; shot 04_after_scan
echo "wave: $(api POST /api/admin/game/wave)" >> "$out/steps.log"
for i in $(seq 1 24); do sleep 10; shot "05_wave_$(printf %02d $i)"; api GET /api/admin/state | grep -q '"state":"published"\|"published"' && break; done
sleep 12; shot 06_result
[ -n "${CLOCK_SET:-}" ] && echo "clock reset: $(api POST /api/admin/clock '{"reset":true}')" >> "$out/steps.log"
echo "state after: $(api GET /api/admin/state | head -c 1200)" >> "$out/steps.log"
grep -h -E "\[tensei\]" "$out/player.log" | tail -40 > "$out/player_tensei.log"
kill $FPID 2>/dev/null; wait $FPID 2>/dev/null
kill $PID 2>/dev/null; sleep 2; kill $XPID 2>/dev/null
echo "artifacts: $out"
