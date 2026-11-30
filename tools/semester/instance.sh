#!/usr/bin/env bash
# Simulation instance for the whole-semester run and the hardware-chain simulation (REQ-0012, DF-2):
# the REAL game server (published from this checkout), the REAL vision service (replay source fed by vision's
# placement renderer) and optionally the headless Linux Unity player — all on their own ports and state, so the shared
# dev instance (:8920) is never touched.
#   tools/semester/instance.sh start <run_dir> [--unity] | stop <run_dir> | status <run_dir>
# Env: SIM_PORT (8962), VISION_PORT (8933), DISPLAY_NUM (91), WAVE_SPEED (8), CONTENT_REPO (Forgejo sandbox repo URL),
#      VISION_DIR (default: main's vision/, else the vision REQ worktree, used read-only), BUILD (unity-latest), SEASON (2027a)
set -uo pipefail
here="$(cd "$(dirname "$0")/../.." && pwd)"
. "$here/tools/env.sh"
cmd="${1:?start|stop|status}"; run="${2:?run dir}"; shift 2
SIM_PORT="${SIM_PORT:-8962}"; VISION_PORT="${VISION_PORT:-8933}"; DNUM="${DISPLAY_NUM:-91}"
WAVE_SPEED="${WAVE_SPEED:-8}"; SEASON="${SEASON:-2027a}"
CONTENT_REPO="${CONTENT_REPO:-http://127.0.0.1:8940/class/tensei-sim.git}"
BUILD="${BUILD:-$CLASS_TENSEI_STATE/builds/unity-latest}"
if [ -z "${VISION_DIR:-}" ]; then
  if [ -d "$CLASS_TENSEI_MAIN/vision/tensei_vision" ]; then VISION_DIR="$CLASS_TENSEI_MAIN/vision"
  else VISION_DIR="$HOME/class_tensei_worktrees/req-0001-vision-marker-recognition/vision"; fi
fi
VPY="$CLASS_TENSEI_STATE/venvs/vision/bin/python"
mkdir -p "$run"/{state,vision,secrets,logs,pids,unity}; chmod 700 "$run" "$run/secrets"
pidf() { echo "$run/pids/$1.pid"; }
alive() { [ -f "$(pidf "$1")" ] && kill -0 "$(cat "$(pidf "$1")")" 2>/dev/null; }
stop_one() { if alive "$1"; then kill "$(cat "$(pidf "$1")")" 2>/dev/null; sleep 1; alive "$1" && kill -9 "$(cat "$(pidf "$1")")" 2>/dev/null; fi; rm -f "$(pidf "$1")"; }
server_env() {
  export Tensei__StateDir="$run/state" Tensei__PrivateRepoPath="$CLASS_TENSEI_STATE/private" Tensei__Season="$SEASON" \
    Tensei__DevMode=true Tensei__DevWaveSpeed="$WAVE_SPEED" Tensei__ContentRepoUrl="$CONTENT_REPO" \
    Tensei__VisionUrl="http://127.0.0.1:$VISION_PORT" Tensei__PublicBaseUrl="http://127.0.0.1:$SIM_PORT" \
    Tensei__CabinetTokenFile="$run/secrets/cabinet_token" Tensei__SimTokenFile="$run/secrets/sim_token" \
    Tensei__Engine=core ASPNETCORE_ENVIRONMENT=Production DOTNET_gcServer=0 \
    Tensei__LoginPerIpPerMinute=200 Tensei__LoginGlobalPerMinute=400 \
    Kestrel__Endpoints__Http__Url="http://127.0.0.1:$SIM_PORT"
}
start_server() {
  alive server && return 0
  server_env
  (cd "$run/app" && exec setsid dotnet Tensei.Server.dll >> "$run/logs/server.log" 2>&1) & echo $! > "$(pidf server)"
  for i in $(seq 1 60); do curl -fsS -m 2 "http://127.0.0.1:$SIM_PORT/healthz" >/dev/null 2>&1 && return 0; sleep 1; done
  echo "server did not start" >&2; return 1
}
start_vision() {
  alive vision && return 0
  (cd "$VISION_DIR" && TENSEI_VISION_STATE="$run/vision" TENSEI_VISION_SIM_CALIB="$run/vision/sim_calib" \
     exec setsid "$VPY" -m tensei_vision serve --port "$VISION_PORT" --state "$run/vision" >> "$run/logs/vision.log" 2>&1) &
  echo $! > "$(pidf vision)"
  for i in $(seq 1 60); do curl -fsS -m 2 "http://127.0.0.1:$VISION_PORT/health" >/dev/null 2>&1 && return 0; sleep 1; done
  echo "vision did not start" >&2; return 1
}
start_unity() {
  alive unity && return 0
  if ! alive xvfb; then
    Xvfb ":$DNUM" -screen 0 3840x2160x24 -nolisten tcp -noreset >> "$run/logs/xvfb.log" 2>&1 & echo $! > "$(pidf xvfb)"; sleep 2
  fi
  chmod +x "$BUILD/Tensei.x86_64"
  (export DISPLAY=":$DNUM"; exec setsid "$BUILD/Tensei.x86_64" -force-vulkan -screen-fullscreen 0 -screen-width 3840 -screen-height 2160 \
     -logFile "$run/logs/player.log" --tensei-server "ws://127.0.0.1:$SIM_PORT/ws/cabinet" \
     --tensei-token-file "$run/secrets/cabinet_token" --tensei-autotest semester --tensei-artifacts "$run/unity" \
     >/dev/null 2>&1) & echo $! > "$(pidf unity)"
}
case "$cmd" in
  publish)   # build the server from this checkout into the run dir
    dotnet publish "$here/server/Tensei.Server/Tensei.Server.csproj" -c Release -o "$run/app" -v q --nologo > "$run/logs/publish.log" 2>&1 \
      || { tail -20 "$run/logs/publish.log"; exit 1; }
    for f in cabinet_token sim_token teacher_password; do
      [ -s "$run/secrets/$f" ] || (umask 077; head -c 48 /dev/urandom | base64 | tr -dc 'A-Za-z0-9' | head -c 40 > "$run/secrets/$f")
    done
    server_env; (cd "$run/app" && dotnet Tensei.Server.dll migrate >> "$run/logs/setup.log" 2>&1 \
      && dotnet Tensei.Server.dll admin set-password < "$run/secrets/teacher_password" >> "$run/logs/setup.log" 2>&1) ;;
  start)
    start_vision || exit 1; start_server || exit 1
    [ "${1:-}" = "--unity" ] && start_unity
    echo "server http://127.0.0.1:$SIM_PORT vision http://127.0.0.1:$VISION_PORT unity $(alive unity && echo up || echo off)" ;;
  start-server) start_server ;;
  stop-server) stop_one server ;;
  start-vision) start_vision ;;
  stop-vision) stop_one vision ;;
  start-unity) start_unity ;;
  stop-unity) stop_one unity ;;
  stop) stop_one unity; stop_one xvfb; stop_one server; stop_one vision ;;
  status) for p in server vision unity xvfb; do echo "$p $(alive $p && echo up || echo down)"; done ;;
  *) echo "unknown command" >&2; exit 2 ;;
esac
