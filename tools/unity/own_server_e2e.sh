#!/usr/bin/env bash
# The Linux cabinet player against a PRIVATE instance of the real game server (REQ-0006 binaries as deployed under
# ~/class_tensei_state/server/{app,fakevision}), with its own state dir, SQLite DB, tokens and FakeVision — so the
# shared dev instance on :8920 is never touched. Runs: game start (opening), preview scan, daily wave, result.
#   tools/unity/own_server_e2e.sh [out_dir]
set -uo pipefail
here="$(cd "$(dirname "$0")/../.." && pwd)"
. "$here/tools/env.sh"
out="${1:-$HOME/class_tensei_state/unity_runs/ownserver-$(date +%Y%m%dT%H%M%S)}"
base="$HOME/class_tensei_state/unity-e2e"; st="$base/state"; mkdir -p "$out"
rm -rf "$st"; mkdir -p "$st" "$base/secrets"; chmod 700 "$base" "$base/secrets"
umask 077
for f in cabinet_token sim_token; do head -c 32 /dev/urandom | base64 | tr -dc 'A-Za-z0-9' | head -c 40 > "$base/secrets/$f"; done
APP="$HOME/class_tensei_state/server/app"; FV="$HOME/class_tensei_state/server/fakevision"
export Tensei__StateDir="$st" Tensei__PrivateRepoPath="$st/dev-private" Tensei__DevMode=true Tensei__ContentRepoUrl="$HOME/class_tensei" \
       Tensei__VisionUrl=http://127.0.0.1:8936 Tensei__CabinetTokenFile="$base/secrets/cabinet_token" Tensei__SimTokenFile="$base/secrets/sim_token" \
       Tensei__Engine=core ASPNETCORE_ENVIRONMENT=Production DOTNET_gcServer=0
srv() { (cd "$APP" && dotnet Tensei.Server.dll "$@"); }
srv migrate > "$out/server_setup.log" 2>&1
srv dev-private --out "$st/dev-private" >> "$out/server_setup.log" 2>&1
srv seed-dev --codes-out "$base/secrets/codes.tsv" --demo-content >> "$out/server_setup.log" 2>&1
(cd "$FV" && Kestrel__Endpoints__Http__Url=http://127.0.0.1:8936 exec dotnet Tensei.FakeVision.dll --urls http://127.0.0.1:8936 > "$out/fakevision.log" 2>&1) & FVPID=$!
(cd "$APP" && Kestrel__Endpoints__Http__Url=http://127.0.0.1:8961 exec dotnet Tensei.Server.dll > "$out/server.log" 2>&1) & SPID=$!
for i in $(seq 1 40); do curl -fsS -m 2 http://127.0.0.1:8961/healthz >/dev/null 2>&1 && break; sleep 1; done
echo "server: $(curl -fsS -m 2 http://127.0.0.1:8961/healthz)" > "$out/health.txt"
SRV=http://127.0.0.1:8961 SIM_FILE="$base/secrets/sim_token" CAB_FILE="$base/secrets/cabinet_token" DISPLAY_NUM=90 \
  bash "$here/tools/unity/devserver_e2e.sh" "$out"
kill $SPID $FVPID 2>/dev/null   # our own PIDs only — never the shared dev units
echo "done: $out"
