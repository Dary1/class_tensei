#!/usr/bin/env bash
# PR gates, runnable locally and in the Forgejo runner (60-pr-gates §3; REQ-0009).
#
#   tools/gates/run.sh <ownership|build|card|tests|ai-review|all> --base SHA --head SHA --author LOGIN
#       [--repo DIR]   PR head checkout (default: this repo)
#       [--tools DIR]  checkout whose tools/rules/catalogue are trusted (default: this repo; CI: the base commit)
#       [--out DIR]    where gate-<name>.json/.md go (default: gate-out)
#       [--labels a,b] [--branch NAME]
#
# Examples (a student before pushing):  tools/gates/run.sh all --base origin/main --head HEAD --author mina
# `all` = gates 0, 1, 3, 4; `ai-review` asks the reviewer locally (live only if the key file exists, else a notice).
# Exit 0 = passed (or skipped), 1 = a gate failed, 2 = usage error.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
gate="${1:-}"; shift || true
repo="$(cd "$here/../.." && pwd)"; tools="$repo"; out="gate-out"; base=""; head="HEAD"; author=""; labels=""; branch=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --repo) repo="$(cd "$2" && pwd)"; shift 2 ;;
    --tools) tools="$(cd "$2" && pwd)"; shift 2 ;;
    --out) out="$2"; shift 2 ;;
    --base) base="$2"; shift 2 ;;
    --head) head="$2"; shift 2 ;;
    --author) author="$2"; shift 2 ;;
    --labels) labels="$2"; shift 2 ;;
    --branch) branch="$2"; shift 2 ;;
    *) echo "unknown arg: $1" >&2; exit 2 ;;
  esac
done
[[ -n "$gate" && -n "$base" && -n "$author" ]] || { sed -n '2,12p' "$0" >&2; exit 2; }
base_sha=$(git -C "$repo" rev-parse "$base^{commit}")
head_sha=$(git -C "$repo" rev-parse "$head^{commit}")
mkdir -p "$out"

if [[ "$gate" == ai-review ]]; then
  py=python3
  [[ -x "${CLASS_TENSEI_STATE:-$HOME/class_tensei_state}/venvs/gates/bin/python" ]] && py="${CLASS_TENSEI_STATE:-$HOME/class_tensei_state}/venvs/gates/bin/python"
  exec "$py" "$tools/tools/ai_review/local_review.py" --repo "$repo" --base "$base_sha" --head "$head_sha" \
       --author "$author" --out "$out"
fi

# Build the gate tool from the trusted checkout once per tools tree (cached by tree id).
tree=$(git -C "$tools" rev-parse HEAD:tools/Tensei.Gates 2>/dev/null || echo worktree)
bin="${TMPDIR:-/tmp}/tensei-gates-$tree"
if [[ "$tree" == worktree || ! -f "$bin/tensei-gates.dll" ]]; then
  dotnet build "$tools/tools/Tensei.Gates/Tensei.Gates.csproj" -c Release -o "$bin" -nologo -v q >"$bin.log" 2>&1 \
    || { cat "$bin.log" >&2; echo "tensei-gates のビルドに失敗しました" >&2; exit 2; }
fi
args=(--repo "$repo" --tools "$tools" --base "$base_sha" --head "$head_sha" --author "$author" --out "$out")
[[ -n "$labels" ]] && args+=(--labels "$labels")
[[ -n "$branch" ]] && args+=(--branch "$branch")
# Student code (Lua via tensei-cli) runs inside this process tree: never hand it a token.
exec env -u GITHUB_TOKEN -u FORGEJO_TOKEN -u GATES_TOKEN dotnet "$bin/tensei-gates.dll" "$gate" "${args[@]}"
