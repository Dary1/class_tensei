#!/usr/bin/env bash
# REQ-0018 character prism pipeline checks (used by tools/test_all.sh, stage `prism`).
#   tools/prism/ci.sh [--unity] [--publish]
# 1. pytest -m prism (net + fold simulation, packer incl. the 4-per-sheet impossibility proof, ids/poses, PDF checks,
#    raster and physical round trips with the placeholder renderer)
# 2. --unity: the fictional class's stand-ins rendered by the Linux player (PRISM_PLAYER, default builds/unity-latest)
#    for 4 units -> PDF -> PDF checks + raster + physical round trip (80 cm / 95°, 86 cm / 88°)
# --publish: dashboard suite `prism-pipeline` with a sample sheet, the guide and a camera frame (fictional class only).
set -uo pipefail
here="$(cd "$(dirname "$0")/../.." && pwd)"
. "$here/tools/env.sh"
unity=0; publish=0
for a in "$@"; do case "$a" in --unity) unity=1;; --publish) publish=1;; *) echo "unknown $a"; exit 2;; esac; done
PY="${VISION_PY:-$CLASS_TENSEI_STATE/venvs/vision/bin/python}"
out="${PRISM_OUT:-/tmp/ct_prism_ci_$$}"; mkdir -p "$out"; chmod 700 "$out"
rc=0; t0=$(date +%s)
(cd "$here/vision" && nice -n 10 "$PY" -m pytest -q -p no:cacheprovider -m prism --junitxml "$out/pytest.xml" tests/test_prism.py) > "$out/pytest.log" 2>&1 || rc=1
tail -2 "$out/pytest.log"
read -r P F S < <("$PY" - "$out/pytest.xml" <<'PY'
import sys, xml.etree.ElementTree as ET
try:
    r = ET.parse(sys.argv[1]).getroot(); r = r if r.tag == "testsuite" else r.find("testsuite")
    t, f, e, s = (int(r.get(k, 0)) for k in ("tests", "failures", "errors", "skipped")); print(t - f - e - s, f + e, s)
except Exception: print(0, 1, 0)
PY
)
arts=()
if [ "$unity" = 1 ]; then
  P2="$here/tools/prism/prism.sh"
  player="${PRISM_PLAYER:-$CLASS_TENSEI_STATE/builds/unity-latest/Tensei.x86_64}"
  "$P2" fixture-units --roster "$here/tests/fixtures/class25/roster.yaml" --content "$here/content/students" --out "$out/units.json" > "$out/unity.log" 2>&1
  if "$P2" make --units "$out/units.json" --ids "0-3" --out "$out/sample.pdf" --renderer unity --player "$player" \
        --cache "$CLASS_TENSEI_STATE/cache/prism" --previews "$out/prev" --verify >> "$out/unity.log" 2>&1 \
     && "$P2" verify "$out/sample.pdf" --raster --physical --out "$out/check" >> "$out/unity.log" 2>&1; then
    P=$((P + 1)); echo "unity bake + checks: ok"
  else
    F=$((F + 1)); rc=1; echo "unity bake + checks: FAILED (see $out/unity.log)"; tail -5 "$out/unity.log"
  fi
  for f in "$out/prev/sample-1.png" "$out/prev/sample-2.png" "$out"/check/physical/frame_cam95_800.jpg; do [ -f "$f" ] && arts+=(--artifact "$f"); done
fi
echo "prism: passed $P failed $F skipped $S ($(( $(date +%s) - t0 ))s, logs $out)"
if [ "$publish" = 1 ]; then
  sum="キャラ角柱（駒の展開図）：展開図と仮想の折りたたみ（全配置の向き）、A4に3個（4個は不可能を証明）、ID指定、PDFの寸法検査（マーカー20.0mm・余白5.0mm±0.1）、印刷物を300dpiで読み取り、組み立てた駒を80cm/95°・86cm/88°のカメラで読む往復テスト"
  [ "$unity" = 1 ] && sum="$sum。Unityで架空クラスの代わりの人形4体を描画したPDFでも同じ検査"
  ct_publish_test --suite prism-pipeline --passed "$P" --failed "$F" --skipped "$S" --duration $(( $(date +%s) - t0 )) \
    --summary "$sum" --req REQ-0018 --agent prism "${arts[@]}" || true
fi
exit "$rc"
