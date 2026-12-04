#!/usr/bin/env bash
# Vision CI on devserver: unit tests, printables, simulation accuracy (CI subset), optional Blender
# validation report; publishes every suite to the dashboard (tools/dash/publish_test.py).
#
#   vision/ci.sh                 # unit + printables + sim CI subset (~5 min, 3 workers, nice)
#   SIM=full SEEDS=1,2,3 vision/ci.sh    # full sweep (on demand, long)
#   BLENDER_REPORT=<dir> vision/ci.sh    # also publish an evaluated Blender validation report dir
#   SKIP_SIM=1 vision/ci.sh
set -uo pipefail
cd "$(dirname "$0")"
PY=${VISION_PY:-$HOME/class_tensei_state/venvs/vision/bin/python}
STAMP=$(date +%Y%m%dT%H%M%S)
OUT=${VISION_OUT:-$HOME/class_tensei_state/vision_runs/ci-$STAMP}
WORKERS=${WORKERS:-3}
SIM=${SIM:-ci}
SEEDS=${SEEDS:-1}
PUB=(python3 "$HOME/class_tensei/tools/dash/publish_test.py")
mkdir -p "$OUT"
export PYTHONDONTWRITEBYTECODE=1
rc=0

# 1) unit tests (everything except the PDF geometry and the service end-to-end suites)
nice -n 10 "$PY" -m pytest -q -p no:cacheprovider -m "not printables and not e2e and not prism and not longidle" --junitxml "$OUT/unit.xml" > "$OUT/unit.log" 2>&1 || rc=1
tail -3 "$OUT/unit.log"
"${PUB[@]}" --suite vision-unit --junit "$OUT/unit.xml" --req REQ-0001 --agent vision \
  --summary "ビジョンの単体テスト（座標の約束・基準マーカー・位置計算・判定・倒れた駒・校正・合成カメラ・配置ファイル）" || true

# 1b) FastAPI service end to end against a live synthetic camera (scan handshake and failure cases)
nice -n 10 "$PY" -m pytest -q -p no:cacheprovider -m e2e --junitxml "$OUT/e2e.xml" > "$OUT/e2e.log" 2>&1 || rc=1
tail -1 "$OUT/e2e.log"
"${PUB[@]}" --suite vision-e2e --junit "$OUT/e2e.xml" --req REQ-0001 --agent vision   --summary "ビジョンサービスのAPI結合テスト：合成カメラでスキャン手順（画面切替の遅れ・成功・不足/余分・同時スキャン・未校正・入力エラー）" || true

# 2) printables: regenerate the PDFs and verify the physical dimensions inside them
"$PY" -m tensei_vision printables --out "$OUT/printables" > /dev/null
"$PY" -m tensei_vision calib-target --out "$OUT/printables" > /dev/null
nice -n 10 "$PY" -m pytest -q -p no:cacheprovider -m printables --junitxml "$OUT/printables.xml" > "$OUT/printables.log" 2>&1 || rc=1
tail -1 "$OUT/printables.log"
"${PUB[@]}" --suite printables --junit "$OUT/printables.xml" --req REQ-0001 --agent vision \
  --summary "実寸A4の印刷物（マーカーシート ID0〜49・駒の展開図・校正用ChArUco）の寸法をPDFから検証" \
  --artifact "$OUT/printables/marker_sheets_ids_0-49.pdf" --artifact "$OUT/printables/piece_net_template.pdf" \
  --artifact "$OUT/printables/calibration_target_charuco_a4.pdf" || true

# 3) simulation accuracy
if [[ -z "${SKIP_SIM:-}" ]]; then
  nice -n 10 "$PY" -u -m tensei_vision sim-eval --subset "$SIM" --seeds "$SEEDS" --workers "$WORKERS" --out "$OUT/sim" > "$OUT/sim.log" 2>&1 || rc=1
  tail -12 "$OUT/sim.log"
  read -r P F SUM < <("$PY" - "$OUT/sim/accuracy_report.json" <<'PY'
import json, sys
r = json.load(open(sys.argv[1]))
o = r["overall"]
t = o["targets"]
met = sum(1 for v in t.values() if v["met"])
dec = [s for s in r["scenarios"].values()]
ok_dec = sum(s["decision_correct"] for s in dec)
n_dec = sum(s["scans"] for s in dec)
p = met + ok_dec
f = (len(t) - met) + (n_dec - ok_dec) + len(r.get("exceptions", []))
pr = o["pos_4k"]["ray_plane"]
s = (f"4K位置誤差 p95 {pr.get('p95')}mm・最大 {pr.get('max')}mm、向き p95 {o['heading_4k_deg'].get('p95')}°、"
     f"標準条件のID正解率 {o['nominal_id_accuracy']*100:.0f}%、誤ったOK判定 {o['false_ok_total']} 件"
     f"（目標 {met}/{len(t)} 達成、判定 {ok_dec}/{n_dec} 正しい）")
print(p, f, s)
PY
)
  arts=(--artifact "$OUT/sim/accuracy_report.md" --artifact "$OUT/sim/accuracy_report.json")
  for f in nominal_95_s1 edges_corners_s1 hands_s1 glare_s1 spec_height_95_edges_s1 bright_board_auto_s1 phone_1080p_s1; do
    [[ -f "$OUT/sim/frames/$f.jpg" ]] && arts+=(--artifact "$OUT/sim/frames/$f.jpg")
  done
  DUR=$(grep -o '"elapsed_s": [0-9.]*' "$OUT/sim/accuracy_report.json" 2>/dev/null | tail -1 | awk '{print $2}')
  # the full sweep is the accuracy suite; the quick CI subset (tools/test_all.sh) publishes as its own suite
  SUITE=vision-sim-accuracy; [[ "$SIM" == full ]] || SUITE=vision-sim-ci
  "${PUB[@]}" --suite "$SUITE" --passed "${P:-0}" --failed "${F:-1}" --duration "${DUR:-0}" \
    --summary "${SUM:-シミュレーション評価に失敗}" --req REQ-0001 --agent vision "${arts[@]}" || true
fi

# 4) Blender validation (renders are made on the Windows machine; this only publishes the evaluation)
if [[ -n "${BLENDER_REPORT:-}" && -f "$BLENDER_REPORT/blender_report.json" ]]; then
  read -r P F SUM < <("$PY" - "$BLENDER_REPORT/blender_report.json" <<'PY'
import json, sys
r = json.load(open(sys.argv[1]))
o = r["overall"]
ok = sum(s["decision_correct"] for s in r["scans"])
n = len(r["scans"])
pr = o["pos"]["ray_plane"]
print(ok, n - ok + o["false_ok_total"], f"Blender（Cycles）{o['frames_rendered']}枚で独立検証：位置 p95 {pr.get('p95')}mm・最大 {pr.get('max')}mm、"
      f"判定 {ok}/{n} 正しい、誤ったOK判定 {o['false_ok_total']} 件")
PY
)
  arts=(--artifact "$BLENDER_REPORT/blender_report.md" --artifact "$BLENDER_REPORT/blender_report.json")
  for f in "$BLENDER_REPORT"/frames/bl_nominal_a.jpg "$BLENDER_REPORT"/frames/bl_glare.jpg "$BLENDER_REPORT"/frames/bl_hands.jpg "$BLENDER_REPORT"/frames/bl_edges_corners.jpg; do
    [[ -f "$f" ]] && arts+=(--artifact "$f")
  done
  "${PUB[@]}" --suite vision-blender-validation --passed "$P" --failed "$F" --summary "$SUM" --req REQ-0001 --agent vision "${arts[@]}" || true
fi
echo "vision CI output: $OUT (rc=$rc)"
exit $rc
