#!/usr/bin/env bash
# Character prism nets (REQ-0018): unit ids -> print-ready A4 PDF. Thin wrapper around `python -m tensei_vision.prism`
# with the vision venv. Used by the game server's admin page (/admin/prism), the tests and by hand.
#   tools/prism/prism.sh fixture-units --roster tests/fixtures/class25/roster.yaml --content content/students --out /tmp/u.json
#   tools/prism/prism.sh plan --units /tmp/u.json --ids "0,2-3"
#   tools/prism/prism.sh make --units /tmp/u.json --ids all --out /tmp/class.pdf --previews /tmp/prev --verify
#   tools/prism/prism.sh verify /tmp/class.pdf --raster --physical --out /tmp/check
set -euo pipefail
here="$(cd "$(dirname "$0")/../.." && pwd)"
PY="${PRISM_PY:-${VISION_PY:-$HOME/class_tensei_state/venvs/vision/bin/python}}"
export PYTHONPATH="$here/vision${PYTHONPATH:+:$PYTHONPATH}" PYTHONDONTWRITEBYTECODE=1
umask 077
exec "$PY" -m tensei_vision.prism "$@"
