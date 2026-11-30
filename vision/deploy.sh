#!/usr/bin/env bash
# Deploy the vision service package into ~/class_tensei_state/vision/app (what class-tensei-vision.service runs).
#   vision/deploy.sh            # copy + restart the unit if it is installed
#   vision/deploy.sh --dev      # also (re)write the dev-instance synthetic camera config (placement of ids 0-24)
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
PY=${VISION_PY:-$HOME/class_tensei_state/venvs/vision/bin/python}
STATE=${TENSEI_VISION_STATE:-$HOME/class_tensei_state/vision}
APP="$STATE/app"
mkdir -p "$APP.new"
rm -rf "$APP.new"/*
cp -r "$here/tensei_vision" "$here/reference" "$APP.new/"
find "$APP.new" -name __pycache__ -prune -exec rm -rf {} +
git -C "$here" rev-parse --short=12 HEAD > "$APP.new/COMMIT" 2>/dev/null || true
rm -rf "$APP.old"; [[ -d "$APP" ]] && mv "$APP" "$APP.old"; mv "$APP.new" "$APP"
if [[ "${1:-}" == "--dev" ]]; then
  (cd "$APP" && "$PY" -m tensei_vision dev-setup --state "$STATE" --ids "${DEV_IDS:-0-24}")
fi
if systemctl --user cat class-tensei-vision.service >/dev/null 2>&1; then
  systemctl --user restart class-tensei-vision.service
  echo "class-tensei-vision: $(systemctl --user is-active class-tensei-vision.service)"
fi
echo "deployed $(cat "$APP/COMMIT" 2>/dev/null) to $APP"
