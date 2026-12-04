#!/usr/bin/env bash
# Simulation instance for the whole-semester run and the hardware-chain simulation (REQ-0012, DF-2):
# the REAL game server (published from this checkout), the REAL vision service (replay source fed by vision's
# placement renderer) and optionally the headless Linux Unity player — all on their own ports and state, so the shared
# dev instance (:8920) is never touched.
#   tools/semester/instance.sh publish <run_dir>
#   tools/semester/instance.sh start <run_dir> [--unity] | stop <run_dir> | status <run_dir> | verify <run_dir>
#   tools/semester/instance.sh start-{server,vision,unity,xvfb,fakecab} | stop-{server,vision,unity,xvfb,fakecab} <run_dir>
# Without --unity the cabinet is tools/Tensei.FakeCabinet (80-test-strategy §4; REQ-0026): it answers the scan
# handshake and verifies each wave like the player, so the daily sequence runs without a display.
# Env: SIM_PORT (8962), VISION_PORT (8933), DISPLAY_NUM (91), WAVE_SPEED (8), CONTENT_REPO (Forgejo sandbox repo URL),
#      VISION_DIR (default: main's vision/, else the vision REQ worktree, used read-only), BUILD (unity-latest), SEASON (2027a)
#
# Teardown (REQ-0025): the instance must be started by a SUPERVISED driver (tools/proc/supervise.py; semester.py,
# chain.py and library_change.py supervise themselves), so every component lives in the driver's systemd unit and is
# killed with it however the driver ends. Every component carries CT_SIM_INSTANCE=<run dir> in its environment and runs
# in its own process group; <run>/instance.json records what was started. `stop` is idempotent and verifies: it exits 1
# and lists the survivors if any process of the instance is left. CT_UNSUPERVISED=1 allows an unsupervised start (no
# leak guarantee; e.g. a host without a systemd user manager).
set -uo pipefail
here="$(cd "$(dirname "$0")/../.." && pwd)"
. "$here/tools/env.sh"
cmd="${1:?start|stop|status|verify}"; run="${2:?run dir}"; shift 2
mkdir -p "$run"; run="$(cd "$run" && pwd)"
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
export CT_SIM_INSTANCE="$run"   # the tag every component inherits (verify / leftover check)
COMPONENTS="unity xvfb fakecab server vision"
pidf() { echo "$run/pids/$1.pid"; }
alive() { [ -f "$(pidf "$1")" ] && kill -0 "$(cat "$(pidf "$1")")" 2>/dev/null; }
# processes of this instance (tag in /proc/<pid>/environ), excluding this script and its children
members() {
  local p
  for p in /proc/[0-9]*; do
    p="${p#/proc/}"
    [ "$p" = "$$" ] || [ "$p" = "$BASHPID" ] && continue
    [ -r "/proc/$p/environ" ] || continue
    grep -qzxF "CT_SIM_INSTANCE=$run" "/proc/$p/environ" 2>/dev/null || continue
    [ "$(awk '{print $3}' "/proc/$p/stat" 2>/dev/null)" = Z ] && continue
    case "$(tr '\0' ' ' < "/proc/$p/cmdline" 2>/dev/null)" in *"tools/semester/instance.sh"*) continue ;; esac
    echo "$p"
  done
}
record() {   # <run>/instance.json: unit, ports, components (pid or null)
  local c comps="" sep=""
  for c in $COMPONENTS; do
    comps="$comps$sep\"$c\": $(alive "$c" && cat "$(pidf "$c")" || echo null)"; sep=", "
  done
  printf '{"run": "%s", "unit": "%s", "sim_port": %s, "vision_port": %s, "display": %s, "updated": "%s", "components": {%s}}\n' \
    "$run" "${CT_SUPERVISED_UNIT:-}" "$SIM_PORT" "$VISION_PORT" "$DNUM" "$(date -Iseconds)" "$comps" > "$run/instance.json.tmp"
  mv -f "$run/instance.json.tmp" "$run/instance.json"
}
need_supervision() {
  [ -n "${CT_SUPERVISED_UNIT:-}" ] || [ "${CT_UNSUPERVISED:-}" = 1 ] && return 0
  echo "instance.sh: refusing to start an unsupervised instance — run the driver under tools/proc/supervise.py run" \
       "(semester.py/chain.py do this themselves) or set CT_UNSUPERVISED=1 (REQ-0025)" >&2
  return 3
}
port_free() {   # $1 port: fail when something already listens there (e.g. a leftover of another run)
  if ss -ltnH "sport = :$1" 2>/dev/null | grep -q .; then echo "port $1 is in use (leftover of another run?)" >&2; return 1; fi
}
stop_one() {   # TERM the component's process group, KILL after 10 s; idempotent
  local f p i
  f="$(pidf "$1")"
  if [ -f "$f" ]; then
    p="$(cat "$f")"
    if kill -0 "$p" 2>/dev/null; then
      kill -TERM -- "-$p" 2>/dev/null || kill -TERM "$p" 2>/dev/null
      for i in $(seq 1 20); do kill -0 "$p" 2>/dev/null || break; sleep 0.5; done
      kill -0 "$p" 2>/dev/null && { kill -KILL -- "-$p" 2>/dev/null || kill -KILL "$p" 2>/dev/null; }
    fi
    rm -f "$f"
  fi
  record
}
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
  need_supervision || return 3
  port_free "$SIM_PORT" || return 1
  server_env
  (cd "$run/app" && exec setsid dotnet Tensei.Server.dll >> "$run/logs/server.log" 2>&1) & echo $! > "$(pidf server)"
  record
  for i in $(seq 1 60); do curl -fsS -m 2 "http://127.0.0.1:$SIM_PORT/healthz" >/dev/null 2>&1 && return 0; alive server || break; sleep 1; done
  echo "server did not start" >&2; return 1
}
start_vision() {
  alive vision && return 0
  need_supervision || return 3
  port_free "$VISION_PORT" || return 1
  (cd "$VISION_DIR" && TENSEI_VISION_STATE="$run/vision" TENSEI_VISION_SIM_CALIB="$run/vision/sim_calib" \
     exec setsid "$VPY" -m tensei_vision serve --port "$VISION_PORT" --state "$run/vision" >> "$run/logs/vision.log" 2>&1) &
  echo $! > "$(pidf vision)"
  record
  for i in $(seq 1 60); do curl -fsS -m 2 "http://127.0.0.1:$VISION_PORT/health" >/dev/null 2>&1 && return 0; alive vision || break; sleep 1; done
  echo "vision did not start" >&2; return 1
}
start_xvfb() {
  alive xvfb && return 0
  need_supervision || return 3
  local lp
  lp="$(tr -dc '0-9' < "/tmp/.X$DNUM-lock" 2>/dev/null)"
  [ -n "$lp" ] && [ -d "/proc/$lp" ] && { echo "display :$DNUM is in use (pid $lp)" >&2; return 1; }   # a stale lock is fine
  (exec setsid Xvfb ":$DNUM" -screen 0 3840x2160x24 -nolisten tcp -noreset >> "$run/logs/xvfb.log" 2>&1) & echo $! > "$(pidf xvfb)"
  record
  for i in $(seq 1 20); do   # ready once the lock names our Xvfb and its socket exists
    [ "$(tr -dc '0-9' < "/tmp/.X$DNUM-lock" 2>/dev/null)" = "$(cat "$(pidf xvfb)")" ] && [ -e "/tmp/.X11-unix/X$DNUM" ] && return 0
    alive xvfb || break; sleep 0.5
  done
  echo "Xvfb :$DNUM did not start" >&2; return 1
}
start_fakecab() {
  alive fakecab && return 0
  need_supervision || return 3
  [ -f "$run/fakecabinet/Tensei.FakeCabinet.dll" ] || { echo "no FakeCabinet in $run (run publish)" >&2; return 1; }
  (cd "$run/fakecabinet" && exec setsid dotnet Tensei.FakeCabinet.dll --server "http://127.0.0.1:$SIM_PORT"      --token-file "$run/secrets/cabinet_token" >> "$run/logs/fakecabinet.log" 2>&1) & echo $! > "$(pidf fakecab)"
  record
  sleep 1; alive fakecab || { echo "FakeCabinet did not start" >&2; return 1; }
}
start_unity() {
  alive unity && return 0
  need_supervision || return 3
  start_xvfb || return 1
  chmod +x "$BUILD/Tensei.x86_64"
  (export DISPLAY=":$DNUM"; exec setsid "$BUILD/Tensei.x86_64" -force-vulkan -screen-fullscreen 0 -screen-width 3840 -screen-height 2160 \
     -logFile "$run/logs/player.log" --tensei-server "ws://127.0.0.1:$SIM_PORT/ws/cabinet" \
     --tensei-token-file "$run/secrets/cabinet_token" --tensei-autotest semester --tensei-artifacts "$run/unity" \
     >/dev/null 2>&1) & echo $! > "$(pidf unity)"
  record
}
stop_all() {   # every component, then everything else that carries the instance tag; verify
  local c p left i
  for c in $COMPONENTS; do stop_one "$c"; done
  left="$(members)"
  if [ -n "$left" ]; then   # tagged processes outside the recorded groups (e.g. children that left the group)
    for p in $left; do kill -TERM "$p" 2>/dev/null; done
    for i in $(seq 1 20); do left="$(members)"; [ -z "$left" ] && break; sleep 0.5; done
    for p in $left; do kill -KILL "$p" 2>/dev/null; done
    sleep 0.5
  fi
  verify_none
}
verify_none() {
  local left p
  left="$(members)"
  if [ -n "$left" ]; then
    echo "instance $run: SURVIVORS:" >&2
    for p in $left; do echo "  pid $p: $(tr '\0' ' ' < "/proc/$p/cmdline" 2>/dev/null | cut -c1-200)" >&2; done
    return 1
  fi
  echo "instance $run: nothing running"
}
case "$cmd" in
  publish)   # build the server from this checkout into the run dir
    dotnet publish "$here/server/Tensei.Server/Tensei.Server.csproj" -c Release -o "$run/app" -v q --nologo > "$run/logs/publish.log" 2>&1 \
      || { tail -20 "$run/logs/publish.log"; exit 1; }
    dotnet publish "$here/tools/Tensei.FakeCabinet/Tensei.FakeCabinet.csproj" -c Release -o "$run/fakecabinet" -v q --nologo >> "$run/logs/publish.log" 2>&1       || { tail -20 "$run/logs/publish.log"; exit 1; }
    for f in cabinet_token sim_token teacher_password; do
      [ -s "$run/secrets/$f" ] || (umask 077; head -c 48 /dev/urandom | base64 | tr -dc 'A-Za-z0-9' | head -c 40 > "$run/secrets/$f")
    done
    server_env; (cd "$run/app" && dotnet Tensei.Server.dll migrate >> "$run/logs/setup.log" 2>&1 \
      && dotnet Tensei.Server.dll admin set-password < "$run/secrets/teacher_password" >> "$run/logs/setup.log" 2>&1) ;;
  start)
    start_vision || exit $?; start_server || exit $?
    if [ "${1:-}" = "--unity" ]; then start_unity || exit $?; else start_fakecab || exit $?; fi
    echo "server http://127.0.0.1:$SIM_PORT vision http://127.0.0.1:$VISION_PORT unity $(alive unity && echo up || echo off) fakecab $(alive fakecab && echo up || echo off)" ;;
  start-server) start_server ;;
  stop-server) stop_one server ;;
  start-vision) start_vision ;;
  stop-vision) stop_one vision ;;
  start-xvfb) start_xvfb ;;
  stop-xvfb) stop_one xvfb ;;
  start-unity) start_unity ;;
  stop-unity) stop_one unity ;;
  start-fakecab) start_fakecab ;;
  stop-fakecab) stop_one fakecab ;;
  stop) stop_all ;;
  verify) verify_none ;;
  status) for p in server vision unity xvfb fakecab; do echo "$p $(alive $p && echo up || echo down)"; done
          echo "members: $(members | tr '\n' ' ')" ;;
  *) echo "unknown command" >&2; exit 2 ;;
esac
