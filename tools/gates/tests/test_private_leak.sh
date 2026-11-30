#!/usr/bin/env bash
# The leak check finds a planted copy of the hidden table and of a production stage in a scratch repo (positive
# controls) and passes on the real class repo. Runs on devserver (needs the private repo). REQ-0008.
set -euo pipefail
here="$(cd "$(dirname "$0")/.." && pwd)"
py="${CLASS_TENSEI_STATE:-$HOME/class_tensei_state}/venvs/gates/bin/python"
priv="$HOME/class_tensei_state/private"
t="$(mktemp -d)"
trap 'rm -rf "$t"' EXIT
commit() { git -C "$t" add -A && git -C "$t" -c user.name=t -c user.email=t@x commit -qm "$1"; }
git -C "$t" init -q
echo "nothing here" >"$t/a.md"
commit clean
"$py" "$here/check_private_leak.py" --repo "$t" --private "$priv" >/dev/null && echo "OK clean scratch repo passes"
"$py" -c "import sys,yaml,pathlib; t=yaml.safe_load(pathlib.Path(sys.argv[1],'balance','cooldown_seconds.yaml').read_text())['levels']; pathlib.Path(sys.argv[2]).write_text('Lv: '+' / '.join(str(v)+'s' for v in t)+chr(10))" "$priv" "$t/leak.md"
commit table
if "$py" "$here/check_private_leak.py" --repo "$t" --private "$priv" >/dev/null; then echo "FAIL planted table not found"; exit 1; fi
echo "OK planted table is detected"
git -C "$t" rm -q leak.md
st="$(ls "$priv"/stages/*/1-1.yaml | head -n 1)"
cp "$st" "$t/copied_stage.yaml"
commit stage
if "$py" "$here/check_private_leak.py" --repo "$t" --private "$priv" >/dev/null; then echo "FAIL planted stage not found"; exit 1; fi
echo "OK planted production stage is detected"
"$py" "$here/check_private_leak.py" --private "$priv" >/dev/null && echo "OK class repo is clean"
