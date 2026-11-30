#!/usr/bin/env bash
# Publish the game server from the main checkout into ~/class_tensei_state/server/app and restart the user unit.
# Refuses while a daily sequence is between scan start and publication (60-pr-gates §6).
# First run also: dev private repo, cabinet/sim tokens, teacher password, 25 provisional students (codes → secrets, 0600).
# Usage: server/deploy.sh [--seed]
set -euo pipefail
. "${CLASS_TENSEI_MAIN:-$HOME/class_tensei}/tools/env.sh"
here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/.." && pwd)"
state="$CLASS_TENSEI_STATE/server"
sec="$HOME/secrets/class_tensei"
mkdir -p "$state" "$sec"; chmod 700 "$state" "$sec"
umask 077

if curl -fsS --max-time 3 http://127.0.0.1:8920/healthz >/dev/null 2>&1; then
  if [[ -f "$sec/sim_token" ]]; then
    st="$(curl -fsS --max-time 5 -H "Authorization: Bearer $(cat "$sec/sim_token")" http://127.0.0.1:8920/api/admin/state || true)"
    if grep -Eq '"status":"(scanning|scan_failed|simulating|playing)"' <<<"$st"; then
      echo "refusing to deploy: a wave is in progress" >&2; exit 3
    fi
  fi
fi

commit="$(git -C "$repo" rev-parse --short HEAD)"
tmp="$(mktemp -d /tmp/tensei-publish.XXXXXX)"
dotnet publish "$here/Tensei.Server/Tensei.Server.csproj" -c Release -o "$tmp/app" -nologo -v q -p:SourceRevisionId="$commit" >/dev/null
rm -rf "$state/app.new" "$state/fakevision.new" "$state/fakevision.old"
mv "$tmp/app" "$state/app.new"
rm -rf "$state/app.old"
[[ -d "$state/app" ]] && mv "$state/app" "$state/app.old"
mv "$state/app.new" "$state/app"
rm -rf "$tmp"

for f in cabinet_token sim_token; do
  [[ -s "$sec/$f" ]] || { head -c 32 /dev/urandom | base64 | tr -dc 'A-Za-z0-9' | head -c 40 > "$sec/$f"; chmod 600 "$sec/$f"; echo "created $f"; }
done

export Tensei__StateDir="$state" Tensei__PrivateRepoPath="$state/dev-private" Tensei__DevMode=true Tensei__ContentRepoUrl="http://127.0.0.1:8940/class/tensei.git"
srv() { (cd "$state/app" && dotnet Tensei.Server.dll "$@"); }
srv migrate
# DEV private repo = the stage pipeline output for the PUBLIC dev season (tools/Tensei.StageGen/dev-config.yaml):
# the dev instance is reachable via game.example.jp, so it never sees the production stages or the hidden table.
[[ -d "$state/dev-private/stages/s1" ]] || "$repo/tools/Tensei.StageGen/make_dev_private.sh" "$state/dev-private"
if [[ ! -s "$sec/teacher_admin_password" ]]; then
  head -c 32 /dev/urandom | base64 | tr -dc 'A-Za-z0-9' | head -c 20 > "$sec/teacher_admin_password"; chmod 600 "$sec/teacher_admin_password"
  srv admin set-password < "$sec/teacher_admin_password"
  echo "teacher password set (stored in the secrets dir)"
fi
if [[ "${1:-}" == "--seed" ]]; then
  srv seed-dev --codes-out "$sec/dev_student_codes.tsv" --demo-content
  chmod 600 "$sec/dev_student_codes.tsv"
fi

# the fake vision unit was retired in REQ-0001 (the dev instance uses the real vision service); REQ-0017 removed it here
"$repo/tools/systemd/install.sh" class-tensei-server.service
for i in $(seq 1 30); do curl -fsS --max-time 2 http://127.0.0.1:8920/healthz >/dev/null 2>&1 && break; sleep 1; done
curl -fsS http://127.0.0.1:8920/healthz && echo && echo "deployed $commit"
