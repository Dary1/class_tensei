#!/usr/bin/env bash
# The Linux cabinet player against a PRIVATE instance of the real game server (REQ-0006 binaries as deployed under
# ~/class_tensei_state/server/app; FakeVision built from this checkout into the e2e dir), with its own state dir, SQLite DB,
# tokens and FakeVision — so the shared dev instance on :8920 is never touched. Runs: game start (opening), preview scan,
# daily wave, result. Exit 0 only if the opening finished and the wave was published with the cabinet's hash verified
# (unity_hash_ok = 1) and no fallback frames; checks in <out>/checks.txt.
#   tools/unity/own_server_e2e.sh [out_dir]      Env: BUILD (player dir, default builds/unity-latest)
set -uo pipefail
here="$(cd "$(dirname "$0")/../.." && pwd)"
# REQ-0025: own supervised unit — the private server and FakeVision die with this script, however it ends
. "$here/tools/proc/supervised.sh" "unity-ownserver" "$@"
. "$here/tools/env.sh"
# REQ-0028: free ports and display (preferred 8961 / 8936 / :90) - other projects on the shared host may hold any port
FREE="$here/tools/proc/free.py"
SPORT="$(python3 "$FREE" port "${SERVER_PORT:-8961}")"; FVPORT="$(python3 "$FREE" port "${FAKEVISION_PORT:-8936}")"
[ "$FVPORT" = "$SPORT" ] && FVPORT="$(python3 "$FREE" port $((SPORT + 1)))"
DNUM="$(python3 "$FREE" display "${DISPLAY_NUM:-90}")"
out="${1:-$HOME/class_tensei_state/unity_runs/ownserver-$(date +%Y%m%dT%H%M%S)}"
base="$HOME/class_tensei_state/unity-e2e"; st="$base/state"; mkdir -p "$out"
rm -rf "$st"; mkdir -p "$st" "$base/secrets"; chmod 700 "$base" "$base/secrets"
echo "server 127.0.0.1:$SPORT, FakeVision 127.0.0.1:$FVPORT, display :$DNUM" > "$out/ports.txt"
umask 077
for f in cabinet_token sim_token; do head -c 32 /dev/urandom | base64 | tr -dc 'A-Za-z0-9' | head -c 40 > "$base/secrets/$f"; done
APP="$HOME/class_tensei_state/server/app"; FV="$base/fakevision"
# the deployed server no longer ships FakeVision (retired from deploy.sh in REQ-0017): build it from this checkout
rm -rf "$FV"
dotnet publish "$here/tools/Tensei.FakeVision/Tensei.FakeVision.csproj" -c Release -o "$FV" -nologo -v q > "$out/fakevision_build.log" 2>&1   || { echo "FakeVision build failed (see $out/fakevision_build.log)"; exit 3; }
export Tensei__StateDir="$st" Tensei__PrivateRepoPath="$st/dev-private" Tensei__DevMode=true Tensei__ContentRepoUrl="$HOME/class_tensei" \
       Tensei__VisionUrl="http://127.0.0.1:$FVPORT" Tensei__CabinetTokenFile="$base/secrets/cabinet_token" Tensei__SimTokenFile="$base/secrets/sim_token" \
       Tensei__Engine=core ASPNETCORE_ENVIRONMENT=Production DOTNET_gcServer=0
srv() { (cd "$APP" && dotnet Tensei.Server.dll "$@"); }
srv migrate > "$out/server_setup.log" 2>&1
srv dev-private --out "$st/dev-private" >> "$out/server_setup.log" 2>&1
srv seed-dev --codes-out "$base/secrets/codes.tsv" --demo-content >> "$out/server_setup.log" 2>&1
(cd "$FV" && Kestrel__Endpoints__Http__Url="http://127.0.0.1:$FVPORT" exec dotnet Tensei.FakeVision.dll --urls "http://127.0.0.1:$FVPORT" > "$out/fakevision.log" 2>&1) & FVPID=$!
(cd "$APP" && Kestrel__Endpoints__Http__Url="http://127.0.0.1:$SPORT" exec dotnet Tensei.Server.dll > "$out/server.log" 2>&1) & SPID=$!
# REQ-0028 health gate: both OUR processes alive and answering, else stop here (never run the player against
# whatever else answers on that port)
up=0
for i in $(seq 1 40); do
  kill -0 "$SPID" 2>/dev/null && kill -0 "$FVPID" 2>/dev/null || break
  curl -fsS -m 2 "http://127.0.0.1:$SPORT/healthz" >/dev/null 2>&1 && curl -fsS -m 2 "http://127.0.0.1:$FVPORT/health" >/dev/null 2>&1 \
    && { up=1; break; }
  sleep 1
done
echo "server: $(curl -fsS -m 2 "http://127.0.0.1:$SPORT/healthz")" > "$out/health.txt"
if [ "$up" != 1 ]; then
  echo "FAIL private server (127.0.0.1:$SPORT, $out/server.log) or FakeVision (127.0.0.1:$FVPORT, $out/fakevision.log)" \
       "not up within 40 s" | tee "$out/checks.txt"
  kill "$SPID" "$FVPID" 2>/dev/null
  exit 4
fi
SRV="http://127.0.0.1:$SPORT" SIM_FILE="$base/secrets/sim_token" CAB_FILE="$base/secrets/cabinet_token" DISPLAY_NUM="$DNUM" \
  bash "$here/tools/unity/devserver_e2e.sh" "$out"
kill $SPID $FVPID 2>/dev/null   # our own PIDs only — never the shared dev units
python3 - "$st/tensei.db" "$out/steps.log" > "$out/checks.txt" <<'EOF'
import json, re, sqlite3, sys
db, steps = sys.argv[1:3]
log = open(steps, encoding="utf-8").read()
m = re.search(r"^state after: (.*)$", log, re.M)
try:
    after = json.loads(m.group(1)) if m else {}
except ValueError:
    after = {}   # cut at 1200 characters by devserver_e2e.sh; the checks below fall back to the DB
waves = sqlite3.connect(f"file:{db}?mode=ro", uri=True).execute(
    "select stage_id, outcome, published_at is not null, unity_hash_ok, fallback_used from waves").fetchall()
checks = [
    ("cabinet connected", "cabinet connected after" in log),
    ("opening played to the end (opening_done)", '"opening_done":true' in log),
    ("preview scan started", "scan: " in log),
    ("daily wave published", any(w[2] for w in waves)),
    ("cabinet verified the wave hash (unity_hash_ok = 1)", any(w[2] and w[3] == 1 for w in waves)),
    ("no fallback frames (fallback_used = 0)", bool(waves) and all(w[4] == 0 for w in waves if w[2])),
]
for name, ok in checks:
    print(("PASS " if ok else "FAIL ") + name)
print("waves:", waves)
sys.exit(0 if all(ok for _, ok in checks) else 1)
EOF
rc=$?
cat "$out/checks.txt"
echo "done: $out"
exit $rc
