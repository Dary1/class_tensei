#!/usr/bin/env bash
# Build and test the game server; publish suites to the dashboard (80-test-strategy §1).
# Usage: server/ci.sh [--publish] [--e2e] [--req REQ-NNNN]
#   suites: server-unit (Category=Unit), server-integration (Integration), server-security (Security), server-e2e-web (--e2e)
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/.." && pwd)"
. "${CLASS_TENSEI_MAIN:-$HOME/class_tensei}/tools/env.sh"
publish=0; e2e=0; req=REQ-0006
while [[ $# -gt 0 ]]; do
  case "$1" in
    --publish) publish=1 ;;
    --e2e) e2e=1 ;;
    --req) req="$2"; shift ;;
  esac
  shift
done
out="$(mktemp -d /tmp/tensei-server-ci.XXXXXX)"
commit="$(git -C "$repo" rev-parse --short HEAD)"
cd "$here"
dotnet build Tensei.Server.sln -nologo -v q -c Release 2>&1 | tail -3
rc=0
declare -A sum=(
  [Unit]="サーバー単体テスト：ログインコード、報酬計算、座標変換、JST（夏時間なし）、設定検証、スキャン結果の解析など"
  [Integration]="サーバー結合テスト：偽カメラ＋偽筐体で正午のスキャン→ウェーブ→結果公開を全失敗パターン込みで実行（偽の時計で数秒）"
  [Security]="セキュリティテスト：個人データはニックネームまで、総当たり制限、Cookie、CSRF、権限（他人・先生・筐体のデータに届かない）、秘密の秒数が漏れない"
)
declare -A suite=([Unit]=server-unit [Integration]=server-integration [Security]=server-security)
for cat in Unit Integration Security; do
  trx="$out/$cat.trx"
  set +e
  timeout 1200 dotnet test tests/Tensei.Server.Tests -c Release --no-build -nologo -v q --filter "Category=$cat" \
    --logger "trx;LogFileName=$trx" -- RunConfiguration.MaxCpuCount=1 >"$out/$cat.log" 2>&1
  r=$?
  set -e
  tail -3 "$out/$cat.log"
  [[ $r -ne 0 ]] && rc=1
  if [[ $publish -eq 1 && -f "$trx" ]]; then
    ct_publish_test --suite "${suite[$cat]}" --trx "$trx" --summary "${sum[$cat]}（commit $commit）" --req "$req" --agent server
  fi
done
if [[ $e2e -eq 1 ]]; then
  export PLAYWRIGHT_BROWSERS_PATH="$CLASS_TENSEI_STATE/cache/ms-playwright"
  shots="$out/shots"; mkdir -p "$shots"
  export TENSEI_E2E_SHOTS="$shots"
  set +e
  timeout 1800 dotnet test tests/Tensei.Server.E2E -c Release --no-build -nologo -v q --logger "trx;LogFileName=$out/e2e.trx" >"$out/e2e.log" 2>&1
  r=$?
  set -e
  tail -3 "$out/e2e.log"
  [[ $r -ne 0 ]] && rc=1
  if [[ $publish -eq 1 && -f "$out/e2e.trx" ]]; then
    arts=(); for f in "$shots"/*.png; do [[ -e "$f" ]] && arts+=(--artifact "$f"); done
    ct_publish_test --suite server-e2e-web --trx "$out/e2e.trx" --req "$req" --agent server \
      --summary "ブラウザE2E（Playwright・スマホ画面390×844）：ログイン、ショップ購入と装備、スキャン〜結果までのロック、25人のスマホで投票（基準カードで正規化・作者は投票不可・中央値・再投票・仮の値・調整パッチ回・再発表の承認）、テスト環境（commit $commit）" "${arts[@]}"
  fi
fi
echo "results in $out"
exit $rc
