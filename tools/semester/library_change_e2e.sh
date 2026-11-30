#!/usr/bin/env bash
# Suite library-change-e2e (REQ-0015; spec 4.1, 4.5): a student's C# library PR end to end on the simulation instance.
#   tools/semester/library_change_e2e.sh run [run_dir]      server stages (long; waits for the Windows build stage)
#   tools/semester/library_change_e2e.sh publish run_dir    publish the suite to the dashboard from <run>/report.json
# The Unity rebuild is a separate stage on the Windows machine: tools/semester/library_change_build.sh <run_dir>
# (it reads <run>/build_request.json, builds the player from <run>/sandbox.git and writes <run>/new_build).
# Ports: SIM_PORT 8963, VISION_PORT 8934, DISPLAY_NUM 92 — never the dev instance (8920) or the semester run (8962).
set -uo pipefail
here="$(cd "$(dirname "$0")/../.." && pwd)"
. "$here/tools/env.sh"
cmd="${1:?run|publish}"
run="${2:-$CLASS_TENSEI_STATE/sim/lce-$(date +%Y%m%dT%H%M%S)}"
export SIM_PORT="${SIM_PORT:-8963}" VISION_PORT="${VISION_PORT:-8934}" DISPLAY_NUM="${DISPLAY_NUM:-92}" SIM_REPO="${SIM_REPO:-class/tensei-lce}"
PY="$CLASS_TENSEI_STATE/venvs/vision/bin/python"
case "$cmd" in
  run)
    mkdir -p "$run"
    export PATH="$CLASS_TENSEI_STATE/toolchains/dotnet:$PATH" DOTNET_ROOT="$CLASS_TENSEI_STATE/toolchains/dotnet"
    "$PY" "$here/tools/semester/library_change.py" --run "$run"
    rc=$?
    bash "$0" publish "$run"
    exit $rc ;;
  publish)
    "$PY" - "$run" > "$run/publish.env" <<'EOF'
import json, sys, shlex
r = json.load(open(sys.argv[1] + "/report.json", encoding="utf-8"))
ok = sum(1 for c in r["checks"] if c["ok"]); bad = [c for c in r["checks"] if not c["ok"]]
l = r.get("lce", {})
d1, d2, d3 = l.get("day1", {}), l.get("day2", {}), l.get("day3", {})
done = bool(d3.get("wave_id")) and not bad
s = (f"生徒（モカ）のC#ライブラリ拡張PR「連鎖スパーク」を通しで検証：ラベルなしではテストを実行せず、生徒が自分で付けたラベルも無効、"
     f"講師の library-run で全ゲート合格→マージ→スキル（Lua）のPR→サーバー更新でライブラリのハッシュ {d1.get('library_hash')}→{d2.get('library_hash')}。"
     f"古い筐体プレイヤーは2日目（ウェーブ{d2.get('wave_id')}）を代替フレームで表示（結果は再計算と一致）、"
     f"作り直したプレイヤーは3日目（ウェーブ{d3.get('wave_id')}）を自分で検証（ハッシュ一致={d3.get('unity_hash_ok') == 1}）。"
     f"コアに触れるPRと決定性を壊すPR（TENSEI001〜003）は不合格。確認 {ok} 件合格・{len(bad)} 件不合格。")
if not d3.get("wave_id"):
    s = f"ライブラリ拡張PRの通し検証は途中で止まりました（{r.get('phases', [{}])[-1].get('title', '')}）。確認 {ok} 件合格・{len(bad)} 件不合格。"
if bad:
    s += " 不合格：" + "、".join(c["name"] for c in bad[:5])
print("PASSED=%d" % ok); print("FAILED=%d" % len(bad)); print("SUMMARY=" + shlex.quote(s))
EOF
    . "$run/publish.env"
    arts=()
    for f in wave_d2 wave_d3 result_d2 result_d3; do [ -f "$run/shots/$f.jpg" ] && arts+=(--artifact "$run/shots/$f.jpg"); done
    cp "$run/report.json" "$run/library_change_report.json" && arts+=(--artifact "$run/library_change_report.json")
    t0=$(stat -c %Y "$run/report.json"); t1=$(stat -c %W "$run" 2>/dev/null || echo "$t0")
    ct_publish_test --suite library-change-e2e --passed "$PASSED" --failed "$FAILED" --skipped 0 --duration $(( t0 - t1 > 0 ? t0 - t1 : 0 )) \
      --commit "$(git -C "$here" rev-parse --short HEAD)" --req REQ-0015 --agent library-e2e --summary "$SUMMARY" "${arts[@]}" ;;
  *) echo "unknown command" >&2; exit 2 ;;
esac
