#!/usr/bin/env bash
# Run gates 1, 3, 4 on every student folder of the current checkout (main CI, fixture class checks; REQ-0009/0008).
# Usage: tools/gates/check_all.sh [--out DIR] [students...]     exit 1 if any student fails
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"
out="${TMPDIR:-/tmp}/gates-all-$$"
if [[ "${1:-}" == --out ]]; then out="$2"; shift 2; fi
students=("$@")
if [[ ${#students[@]} -eq 0 ]]; then
  for d in "$root"/content/students/*/; do [[ -d "$d" ]] && students+=("$(basename "$d")"); done
fi
[[ ${#students[@]} -gt 0 ]] || { echo "no student folders"; exit 0; }
head=$(git -C "$root" rev-parse HEAD)
fail=0
for s in "${students[@]}"; do
  mkdir -p "$out/$s"
  # The author's folder is checked as a content PR against itself (ownership is not meaningful on main).
  echo '{"gate":"ownership","ok":true,"kind":"content","errors":[],"warnings":[]}' >"$out/$s/gate-ownership.json"
  ok=1
  for g in build card tests; do
    if ! bash "$root/tools/gates/run.sh" "$g" --base "$head" --head "$head" --author "$s" --out "$out/$s" >"$out/$s/$g.log" 2>&1; then
      ok=0
    fi
  done
  if [[ $ok == 1 ]]; then echo "OK   $s"; else echo "FAIL $s"; fail=1; grep -h '^- ' "$out/$s"/gate-*.md | head -n 8 || true; fi
done
echo "reports: $out"
exit $fail
