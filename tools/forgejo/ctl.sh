#!/usr/bin/env bash
# Control the class_tensei Forgejo compose project (Forgejo + AI reviewer). Used by class-tensei-forgejo.service.
# Usage: tools/forgejo/ctl.sh up|down|ps|logs [service]|stage-secrets
# Everything stays under ~/class_tensei_state/forgejo and $XDG_RUNTIME_DIR/class-tensei (tmpfs); nothing else is touched.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
export CT_STATE="${CLASS_TENSEI_STATE:-$HOME/class_tensei_state}"
export CT_REPO="${CLASS_TENSEI_MAIN:-$HOME/class_tensei}"
export CT_RUNTIME="${XDG_RUNTIME_DIR:-/run/user/$(id -u)}/class-tensei"
secrets="$HOME/secrets/class_tensei"
compose=(docker compose -f "$here/compose.yaml" -p class-tensei-forgejo)

stage_secrets() {
  # Copy only the reviewer's secrets into a tmpfs dir mounted read-only into the reviewer container.
  # Missing files are fine (the reviewer runs in mock mode without an Anthropic key).
  umask 077
  mkdir -p "$CT_RUNTIME/reviewer-secrets"
  chmod 700 "$CT_RUNTIME" "$CT_RUNTIME/reviewer-secrets"
  for f in forgejo_reviewer_token anthropic_api_key; do
    if [[ -f "$secrets/$f" ]]; then
      install -m 600 "$secrets/$f" "$CT_RUNTIME/reviewer-secrets/$f"
    else
      rm -f "$CT_RUNTIME/reviewer-secrets/$f"
    fi
  done
}

case "${1:-}" in
  up)
    mkdir -p "$CT_STATE/forgejo/data" "$CT_STATE/forgejo/config" "$CT_STATE/forgejo/reviewer"
    chmod 700 "$CT_STATE/forgejo"
    stage_secrets
    "${compose[@]}" up -d --build --remove-orphans
    ;;
  down) "${compose[@]}" down ;;
  ps) "${compose[@]}" ps ;;
  logs) shift; "${compose[@]}" logs --tail 200 "$@" ;;
  stage-secrets) stage_secrets ;;
  *) echo "usage: $0 up|down|ps|logs [service]|stage-secrets" >&2; exit 2 ;;
esac
