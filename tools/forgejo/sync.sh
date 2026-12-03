#!/usr/bin/env bash
# Keep `main` of the source-of-truth repo (~/class_tensei) and Forgejo `class/tensei` equal (60-pr-gates §1).
# Never rewrites history: it only fast-forwards the side that is behind. If both sides have commits the other lacks
# (diverged), nothing is changed and a `blocked` dashboard event is emitted.
#
# Usage: tools/forgejo/sync.sh [--repo DIR] [--remote-repo class/tensei] [--mode push-only|both] [--dry-run]
#   push-only (default until the semester cut-over): devserver → Forgejo only; Forgejo ahead = reported, not pulled.
#   both (after cut-over, runbook Track F): also fast-forwards devserver from Forgejo (teacher merges of student PRs).
# The private repo (~/class_tensei_state/private) is never touched: it has no remote and is not an argument here.
set -euo pipefail
repo="${CLASS_TENSEI_MAIN:-$HOME/class_tensei}"
remote_repo="class/tensei"
mode="$(cat "${CLASS_TENSEI_STATE:-$HOME/class_tensei_state}/forgejo/sync.mode" 2>/dev/null || echo push-only)"
dry=0
while [[ $# -gt 0 ]]; do
  case "$1" in
    --repo) repo="$2"; shift 2 ;;
    --remote-repo) remote_repo="$2"; shift 2 ;;
    --mode) mode="$2"; shift 2 ;;
    --dry-run) dry=1; shift ;;
    *) echo "unknown arg $1" >&2; exit 2 ;;
  esac
done
case "$mode" in push-only|both) ;; *) echo "bad mode $mode" >&2; exit 2 ;; esac
url="${FORGEJO_URL:-http://127.0.0.1:8940}/${remote_repo}.git"
case "$(cd "$repo" && pwd -P)" in
  */class_tensei_state/private*) echo "refusing: the private repo is never synced" >&2; exit 2 ;;
esac

# Credentials via GIT_ASKPASS reading the secret file (never on argv, never printed).
askpass="$(mktemp)"; trap 'rm -f "$askpass"' EXIT
cat >"$askpass" <<'EOF'
#!/bin/sh
case "$1" in
  Username*) echo teacher ;;
  *) cat "$HOME/secrets/class_tensei/forgejo_admin_token" ;;
esac
EOF
chmod 700 "$askpass"
export GIT_ASKPASS="$askpass" GIT_TERMINAL_PROMPT=0

event() { # kind msg
  if [[ -x "${CLASS_TENSEI_MAIN:-$HOME/class_tensei}/tools/dash/event.sh" && "${SYNC_NO_EVENTS:-0}" != 1 ]]; then
    "${CLASS_TENSEI_MAIN:-$HOME/class_tensei}/tools/dash/event.sh" REQ-0009 gates "$1" "$2" || true
  fi
}

exec 9>"${CLASS_TENSEI_STATE:-$HOME/class_tensei_state}/forgejo/sync.lock"
flock -w 60 9

local_sha=$(git -C "$repo" rev-parse refs/heads/main)
remote_sha=$(git -C "$repo" ls-remote "$url" refs/heads/main | cut -f1)

# Never let hidden private data reach the class repo on Forgejo (spec 3.8/3.9; REQ-0008).
py="${CLASS_TENSEI_STATE:-$HOME/class_tensei_state}/venvs/gates/bin/python"
if [[ -x "$py" && -d "${CLASS_TENSEI_STATE:-$HOME/class_tensei_state}/private/balance" ]]; then
  if ! "$py" "$(dirname "$0")/../gates/check_private_leak.py" --repo "$repo" --rev refs/heads/main --private "${CLASS_TENSEI_STATE:-$HOME/class_tensei_state}/private" >/dev/null 2>&1; then
    event blocked "非公開のデータ（クールダウン秒数の表または本番ステージ）がクラスのリポジトリに入りかけたため、Forgejoへの同期を止めました"
    echo "LEAK: private data in class repo main — not pushed" >&2
    exit 4
  fi
  # REQ-0021: students can read the WHOLE history on Forgejo, so every commit Forgejo does not have yet is checked
  # (blobs and messages: hidden table, production stages, production seed, private files, secret values)
  nots=()
  if [[ -n "$remote_sha" ]] && git -C "$repo" fetch -q "$url" "+refs/heads/main:refs/forgejo/main" 2>/dev/null; then
    nots=(--not refs/forgejo/main)
  fi
  if ! "$py" "$(dirname "$0")/../gates/check_history_leak.py" --repo "$repo" --private "${CLASS_TENSEI_STATE:-$HOME/class_tensei_state}/private" refs/heads/main "${nots[@]}" \
       --secrets-dir "$HOME/secrets/class_tensei" >/dev/null 2>&1; then
    event blocked "生徒に見えない値（本番のシード・秘密の表・本番ステージ・パスワードなど）がまだForgejoにないコミットの履歴に入っていたため、同期を止めました"
    echo "LEAK: hidden value in the history to be pushed — not pushed" >&2
    exit 4
  fi
fi

if [[ -z "$remote_sha" ]]; then
  echo "forgejo main empty → push $local_sha"
  [[ $dry == 1 ]] || git -C "$repo" push -q "$url" "refs/heads/main:refs/heads/main"
  exit 0
fi
if [[ "$local_sha" == "$remote_sha" ]]; then
  echo "in sync at ${local_sha:0:12}"; exit 0
fi
git -C "$repo" fetch -q "$url" "+refs/heads/main:refs/forgejo/main"
if git -C "$repo" merge-base --is-ancestor "$remote_sha" "$local_sha"; then
  echo "devserver ahead → push ${remote_sha:0:12}..${local_sha:0:12}"
  [[ $dry == 1 ]] || git -C "$repo" push -q "$url" "refs/heads/main:refs/heads/main"
elif git -C "$repo" merge-base --is-ancestor "$local_sha" "$remote_sha"; then
  if [[ "$mode" != both ]]; then
    echo "forgejo ahead (mode push-only: not pulled)"; exit 0
  fi
  echo "forgejo ahead → fast-forward devserver ${local_sha:0:12}..${remote_sha:0:12}"
  if [[ $dry == 0 ]]; then
    if [[ "$(git -C "$repo" symbolic-ref -q HEAD)" == refs/heads/main ]]; then
      if [[ -n "$(git -C "$repo" status --porcelain --untracked-files=no)" ]]; then
        event blocked "Forgejoのmainを取り込めません：サーバー側の作業ツリーに未コミットの変更があります（同期は保留）"
        exit 1
      fi
      git -C "$repo" merge -q --ff-only "$remote_sha"
    else
      git -C "$repo" update-ref refs/heads/main "$remote_sha" "$local_sha"
    fi
  fi
else
  event blocked "サーバーのmainとForgejoのmainが分岐しました（自動同期は停止。片方のブランチをリベースしてください）"
  echo "DIVERGED: local ${local_sha:0:12} vs forgejo ${remote_sha:0:12}" >&2
  exit 3
fi
