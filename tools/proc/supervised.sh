# shellcheck shell=bash
# Source at the top of a runner that starts long-lived children (REQ-0025):
#   . "$here/tools/proc/supervised.sh" <name> "$@"
# Re-executes the script as the driver of its own supervised systemd user unit (tools/proc/supervise.py run), unless it
# already is one, so that every process it starts (Xvfb, player, services, helpers) is gone when the script ends — however
# it ends, including SIGKILL of the script or of the shell that launched it. CT_UNSUPERVISED=1 disables this.
if [ "${CT_UNSUPERVISED:-}" != 1 ] && [ "${CT_SUPERVISED_SHIM_PID:-}" != "$PPID" ]; then
  _ct_sup_name="$1"; shift
  exec python3 "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/supervise.py" run --name "$_ct_sup_name" -- bash "$(readlink -f "$0")" "$@"
fi
