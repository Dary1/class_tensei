#!/usr/bin/env bash
# Teacher's VRM import for lesson 1 (spec 2.2, REQ-0014) — run on the machine that hosts the game server.
#   tools/avatars/import_vrm.sh check  <file.vrm>                       validate only (Japanese report)
#   tools/avatars/import_vrm.sh import <student_id> <file.vrm> [--third-party] [--public-consent]
#   tools/avatars/import_vrm.sh batch  <dir>                            every <student_id>.vrm in <dir> (drive download)
#   tools/avatars/import_vrm.sh report <student_id> | remove <student_id>
#   tools/avatars/import_vrm.sh vroid-login | vroid-code '<redirected URL>' | vroid-fetch <student_id> <model_id>
# Extra pieces outside the class roster (spare/test pieces for /admin/prism, REQ-0019):
#   tools/avatars/import_vrm.sh unit-add <id> <marker> <display name> [<file.vrm>] [--third-party]
#   tools/avatars/import_vrm.sh unit-avatar <id> <file.vrm> | unit-remove <id> | unit-list
# The VRM is stored only in the server state (avatars/<id>.vrm + <id>.report.json, mode 600) — never in the class repo.
# Exit: 0 ok, 3 rejected (fix and hand in again), 2 usage.
# Env: TENSEI_SERVER_DLL (default ~/class_tensei_state/server/app/Tensei.Server.dll)
set -uo pipefail
here="$(cd "$(dirname "$0")/../.." && pwd)"
[ -f "$here/tools/env.sh" ] && . "$here/tools/env.sh"
DLL="${TENSEI_SERVER_DLL:-$HOME/class_tensei_state/server/app/Tensei.Server.dll}"
[ -f "$DLL" ] || { echo "サーバーが見つかりません: $DLL（TENSEI_SERVER_DLL で指定）"; exit 2; }
cmd="${1:-}"; shift || true
case "$cmd" in
  batch)
    dir="${1:?フォルダを指定してください}"; rc=0
    for f in "$dir"/*.vrm; do
      [ -e "$f" ] || { echo "$dir に .vrm がありません"; exit 2; }
      id="$(basename "$f" .vrm)"
      echo "=== $id"
      dotnet "$DLL" avatar import "$id" "$f" || rc=3
    done
    exit $rc ;;
  check|import|report|remove|vroid-login|vroid-code|vroid-fetch)
    exec dotnet "$DLL" avatar "$cmd" "$@" ;;
  unit-add|unit-avatar|unit-remove|unit-list)
    exec dotnet "$DLL" prism-unit "${cmd#unit-}" "$@" ;;
  *) sed -n 2,13p "$0"; exit 2 ;;
esac
