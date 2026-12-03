#!/usr/bin/env bash
# History audit of everything students can read on Forgejo (REQ-0021): mirror-clone every repository of the class
# organisation (all refs: branches, tags, refs/pull/*) and run tools/gates/check_history_leak.py over the full history.
#   tools/gates/audit_forgejo_history.sh [OUT_DIR]          exit 1 = a live hidden value is readable by students
# Credentials: GIT_ASKPASS / curl header file built from the secret file (never on argv, never printed).
set -uo pipefail
here="$(cd "$(dirname "$0")/../.." && pwd)"
. "$here/tools/env.sh"
out="${1:-$(mktemp -d /tmp/ct_fjaudit.XXXXXX)}"; mkdir -p "$out"; chmod 700 "$out"
url="${FORGEJO_URL:-http://127.0.0.1:8940}"; org="${FORGEJO_ORG:-class}"
secret="$HOME/secrets/class_tensei/forgejo_admin_token"
tmp="$(mktemp -d)"; trap 'rm -rf "$tmp"' EXIT
(umask 077; printf 'Authorization: token %s\n' "$(cat "$secret")" > "$tmp/h")
cat > "$tmp/askpass" <<EOF
#!/bin/sh
case "\$1" in Username*) echo teacher ;; *) cat "$secret" ;; esac
EOF
chmod 700 "$tmp/askpass"; export GIT_ASKPASS="$tmp/askpass" GIT_TERMINAL_PROMPT=0
repos="$(curl -fsS -H @"$tmp/h" "$url/api/v1/orgs/$org/repos?limit=50" | python3 -c 'import json,sys; print(" ".join(r["name"] for r in json.load(sys.stdin)))')"
rc=0
for r in $repos; do
  rm -rf "$out/$r.git"
  git clone -q --mirror "$url/$org/$r.git" "$out/$r.git" || { echo "clone failed: $r"; rc=1; continue; }
  echo "== $org/$r: $(git -C "$out/$r.git" for-each-ref | wc -l) refs, $(git -C "$out/$r.git" rev-list --all --count) commits"
  "$CLASS_TENSEI_VENVS/gates/bin/python" "$here/tools/gates/check_history_leak.py" --repo "$out/$r.git" \
    --secrets-dir "$HOME/secrets/class_tensei" --report "$out/$r.json" || rc=1
done
exit "$rc"
