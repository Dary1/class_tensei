#!/usr/bin/env bash
# Lesson-1 media for a class list (REQ-0012): the king's voice (tools/voice/gen_voice.py, Style-Bert-VITS2 read-only) and
# the avatar bake (Unity --tensei-bake-avatars: faces + piece side art, format tensei-piece-art/1). Idempotent.
#   tools/semester/media.sh [roster.yaml] [out_dir]   (default: the class25 fixture → ~/class_tensei_state/media/class25)
set -euo pipefail
here="$(cd "$(dirname "$0")/../.." && pwd)"
. "$here/tools/proc/supervised.sh" "media" "$@"   # REQ-0025: the bake's Xvfb and player end with it
. "$here/tools/env.sh"
roster="${1:-$here/tests/fixtures/class25/roster.yaml}"; out="${2:-$CLASS_TENSEI_STATE/media/class25}"
BUILD="${BUILD:-$CLASS_TENSEI_STATE/builds/unity-latest}"
mkdir -p "$out/in/avatars" "$out/voice" "$out/bake"
"$CLASS_TENSEI_VENVS/tools/bin/python" - "$roster" "$out/in/roster.json" <<'PY'
import json, sys, yaml
r = yaml.safe_load(open(sys.argv[1], encoding="utf-8"))["students"]
units = [{"id": s["id"], "display_name": s["nickname"] if s.get("name_public", True) else s["id"], "reading": s["kana"],
          "unit_name": s["nickname"], "marker_id": s["marker"], "avatar_ok": s.get("avatar_ok", True),
          "avatar_url": None, "face_url": None, "equipped": []} for s in r]
json.dump({"units": units}, open(sys.argv[2], "w", encoding="utf-8"), ensure_ascii=False, indent=1)
PY
if [ "$(ls "$out/voice"/*.wav 2>/dev/null | wc -l)" -lt 25 ]; then
  python3 "$here/tools/voice/gen_voice.py" --class-list "$out/in/roster.json" --out "$out/voice" > "$out/voice.log" 2>&1 \
    || "$CLASS_TENSEI_VENVS/voice/bin/python" "$here/tools/voice/gen_voice.py" --class-list "$out/in/roster.json" --out "$out/voice" --engine openjtalk >> "$out/voice.log" 2>&1
fi
if [ "$(ls "$out/bake/faces"/*.png 2>/dev/null | wc -l)" -lt 25 ]; then
  DNUM=93; Xvfb ":$DNUM" -screen 0 1920x1080x24 -nolisten tcp >/dev/null 2>&1 & XP=$!; sleep 2
  brc=0
  DISPLAY=":$DNUM" timeout 900 "$BUILD/Tensei.x86_64" -force-vulkan -screen-fullscreen 0 -logFile "$out/bake.log" \
    --tensei-bake-avatars "$out/in/roster.json" "$out/bake" >/dev/null 2>&1 || brc=$?
  kill $XP 2>/dev/null || true
  [ "$brc" = 0 ] || { echo "avatar bake failed (player exit $brc, see $out/bake.log)"; exit 1; }   # REQ-0023
fi
echo "voice $(ls "$out/voice"/*.wav 2>/dev/null | wc -l) faces $(ls "$out/bake/faces"/*.png 2>/dev/null | wc -l) art $(ls -d "$out/bake/art"/*/ 2>/dev/null | wc -l)"
