#!/usr/bin/env bash
# Install / update this project's systemd user units (only class-tensei-* files are touched).
# Usage: tools/systemd/install.sh [unit-name ...]   (default: every class-tensei-*.service/.timer here)
# Copies (not symlinks) the unit files so a checked-out branch never changes a running unit.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
dest="$HOME/.config/systemd/user"
mkdir -p "$dest"
units=("$@")
if [[ ${#units[@]} -eq 0 ]]; then
  for f in "$here"/class-tensei-*.service "$here"/class-tensei-*.timer; do
    [[ -e "$f" ]] && units+=("$(basename "$f")")
  done
fi
for u in "${units[@]}"; do
  [[ "$u" == class-tensei-* ]] || { echo "refusing to install non-project unit: $u" >&2; exit 2; }
  install -m 644 "$here/$u" "$dest/$u"
  echo "installed $u"
done
systemctl --user daemon-reload
for u in "${units[@]}"; do
  systemctl --user enable "$u" >/dev/null 2>&1
  systemctl --user restart "$u"
  echo "restarted $u: $(systemctl --user is-active "$u")"
done
