#!/usr/bin/env bash
# All headless Linux-player suites on devserver, published to the dashboard.
#   tools/unity/nightly_linux.sh [daily resume offline soak]
# Suites: unity-linux-headless (daily + resume + offline), unity-soak.
set -uo pipefail
here="$(cd "$(dirname "$0")/../.." && pwd)"
. "$here/tools/proc/supervised.sh" "unity-nightly" "$@"   # REQ-0025: its scenario runs end with it
. "$here/tools/env.sh"
PY="$HOME/class_tensei_state/venvs/unity-double/bin/python"
stamp="$(date +%Y%m%dT%H%M%S)"
base="$HOME/class_tensei_state/unity_runs/nightly-$stamp"
mkdir -p "$base"
REF="$here/vision/reference/scan_board_2160.png"
[ -f "$REF" ] || REF="$HOME/class_tensei_worktrees/req-0001-vision-marker-recognition/vision/reference/scan_board_2160.png"
[ -f "$REF" ] || REF="$here/unity/Assets/Tensei/Resources/Scan/scan_board_2160.png"
sha="$(git -C "$here" rev-parse --short HEAD)"
build="$(readlink -f "${BUILD:-$HOME/class_tensei_state/builds/unity-latest}")"
scen="${*:-daily resume offline soak}"

nfail=0   # REQ-0023: the exit code is the result (test_all's unity-linux step used to pass whatever the checks said)
for s in $scen; do
  t0=$(date +%s)
  bash "$here/tools/unity/run_linux_headless.sh" "$s" "$base/$s" > "$base/$s.out" 2>&1
  rc=$?
  [ "$rc" = 0 ] || nfail=$((nfail + 1))
  echo "$s rc=$rc $(( $(date +%s) - t0 ))s" | tee -a "$base/summary.txt"
done

# headless functional suite
junits=()
for s in daily resume offline; do
  [ -d "$base/$s" ] || continue
  "$PY" "$here/tools/unity/check_artifacts.py" "$base/$s" --suite "unity-linux-headless" --reference "$REF" \
    --junit "$base/$s/junit.xml" --sheet "$base/$s/sheet.jpg" > "$base/$s/check.txt" 2>&1 || nfail=$((nfail + 1))
  { [ -s "$base/$s/junit.xml" ] && ! grep -q '<failure' "$base/$s/junit.xml"; } || nfail=$((nfail + 1))
  junits+=(--junit "$base/$s/junit.xml")
done
if [ ${#junits[@]} -gt 0 ]; then
  arts=()
  for s in daily resume offline; do [ -f "$base/$s/sheet.jpg" ] && cp "$base/$s/sheet.jpg" "$base/sheet_$s.jpg" && arts+=(--artifact "$base/sheet_$s.jpg"); done
  [ -f "$base/daily/scan_screen.png" ] && arts+=(--artifact "$base/daily/scan_screen.png")
  gfx="ソフトウェア描画（llvmpipe）"
  grep -q "NVIDIA" "$base/daily/gfx.txt" 2>/dev/null && gfx="GPU描画（Vulkan）"
  ct_publish_test --suite unity-linux-headless "${junits[@]}" --commit "$sha" --req REQ-0010 --agent unity \
    --summary "Linux版プレイヤー（ビルド $(basename "$build")）をサーバーで3840×2160・${gfx:-GPU}で実行：日次の全状態と失敗画面、スキャン画面の画素完全一致、ウェーブ途中のクラッシュからの再開、サーバー未接続画面と再接続を検証しました。" \
    "${arts[@]}" || true
fi

# soak suite
if [ -f "$base/soak/scenario.json" ]; then
  "$PY" "$here/tools/unity/soak_report.py" "$base/soak" > "$base/soak/report.txt" 2>&1
  n=$(python3 -c "import json;print(json.load(open('$base/soak/soak_summary.json'))['waves'])" 2>/dev/null || echo 0)
  sm=$(python3 -c "import json;d=json.load(open('$base/soak/soak_summary.json'));print(f\"マネージド {d['slope_mono_mb_per_wave']:+.3f} MB/ウェーブ、ネイティブ {d['slope_reserved_mb_per_wave']:+.3f} MB/ウェーブ、平均フレーム {d['avg_frame_ms']} ms\")" 2>/dev/null)
  ct_publish_test --suite unity-soak --junit "$base/soak/soak_junit.xml" --commit "$sha" --req REQ-0010 --agent unity \
    --summary "Linuxプレイヤーで${n}ウェーブを連続再生（24時間稼働の想定）。メモリの増加傾向：${sm}。" \
    --artifact "$base/soak/soak.png" --artifact "$base/soak/metrics.csv" --artifact "$base/soak/soak_summary.json" || true
fi
[ -f "$base/soak/soak_junit.xml" ] && grep -q "<failure" "$base/soak/soak_junit.xml" && nfail=$((nfail + 1))
echo "done: $base ($nfail failed)"
exit $(( nfail > 0 ))
