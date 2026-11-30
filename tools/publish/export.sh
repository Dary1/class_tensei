#!/usr/bin/env bash
# Open-source export with a FRESH history (REQ-0017; docs/guides/publishing-ja.md §2):
#   tools/publish/export.sh <dest dir> [check_export.py options…]
# Writes the tracked files of HEAD (git archive — no .git, no history) to <dest>, makes ONE new commit with a neutral
# identity, then runs tools/publish/check_export.py on it. The work repository is never pushed anywhere: its commit
# metadata carries the maintainer's e-mail address. Removing private things (student folders without consent, etc.,
# guide §2) is done in <dest> before the check passes; re-run the check after every change.
set -euo pipefail
here="$(cd "$(dirname "$0")/../.." && pwd)"
dest="${1:?usage: export.sh <dest dir> [check options]}"; shift
[ -e "$dest" ] && { echo "refusing: $dest exists" >&2; exit 2; }
mkdir -p "$dest"
git -C "$here" archive --format=tar HEAD | tar -x -C "$dest"
rm -f "$dest/docs/ORCHESTRATION.md"   # internal agent brief: server access and work hostnames
git -C "$dest" init -q -b main
git -C "$dest" add -A
git -C "$dest" -c user.name="class_tensei" -c user.email="publisher@class-tensei.invalid" \
  commit -q -m "class_tensei: initial public release"
python3 "$here/tools/publish/check_export.py" "$dest" "$@"
