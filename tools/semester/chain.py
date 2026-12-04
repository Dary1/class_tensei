#!/usr/bin/env python3
"""Hardware-chain simulation (REQ-0012, 80-test-strategy §5) on a running simulation instance:

  placement truth → vision's renderer (camera/lens/height variants) → REAL vision service → game server scan
  handshake with the headless Unity player (scan_begin → scan screen → display_ready → POST /scan) → stored result.

Asserts position error ≤ 5 mm, heading ≤ 3°, and the failure codes of the error scenarios.
  chain.py --run DIR [--junit OUT] [--no-unity]
The run dir is a finished semester run (report.json, state, secrets, app). chain.py starts the instance itself
(instance.sh start, ports SIM_PORT/VISION_PORT) and stops it at the end (REQ-0025: semester.py no longer leaves it running).
"""
from __future__ import annotations

import argparse
import datetime as dt
import json
import math
import os
import sqlite3
import subprocess
import sys
import time
from pathlib import Path
from xml.sax.saxutils import escape

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(HERE.parent / "proc"))
import supervise  # noqa: E402
from client import Http, Teacher, wait_until  # noqa: E402
from world import Renderer, load_map, placement_doc, plan_good  # noqa: E402
import yaml  # noqa: E402

STATE = Path.home() / "class_tensei_state"
REPO = HERE.parent.parent
RANGED = {"healer", "slow_area", "aoe", "boss_killer", "line", "poison", "buffer", "marker", "weaken", "regen", "reviver",
          "cone", "anti_ranged"}
PX_LU = 18000 / 2160

# (name, knobs, expected error code or None, Japanese label)
CASES = [
    ("cam95_rec", {"scenario": "nominal_95"}, None, "95°レンズ・推奨の高さ"),
    ("cam95_spec", {"scenario": "spec_height_95_buildable"}, "any", "95°レンズ・仕様の高さ62cm（端の駒は写らないことがある）"),
    ("cam88_rec", {"scenario": "nominal_95", "camera": "cam88", "height_mm": 840.0}, None, "88°レンズ・推奨の高さ"),
    ("phone_1080p", {"scenario": "phone_1080p"}, "any", "スマホ（1080p、試作 1.7）"),
    ("glare", {"scenario": "nominal_95", "glare": True}, "any", "照明の映り込み"),
    ("missing", {"scenario": "nominal_95"}, "MISSING_PIECES", "駒が1つ足りない"),
    ("extra", {"scenario": "nominal_95"}, "UNEXPECTED_PIECES", "余分な駒"),
    ("toppled", {"scenario": "nominal_95"}, "PIECE_NOT_UPRIGHT", "倒れた駒（マーカーが横を向いても、暗い盤の上の横たわった駒として見つける）"),
]


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--run", required=True)
    ap.add_argument("--junit", default="")
    ap.add_argument("--no-unity", action="store_true")
    a = ap.parse_args()
    run = Path(a.run).resolve()
    supervise.ensure_supervised("chain-" + run.name)   # REQ-0025: the instance ends with this run, however it ends
    supervise.raise_on_signals()
    inst = [str(HERE / "instance.sh")]
    r = subprocess.run([*inst, "start", str(run), *([] if a.no_unity else ["--unity"])], text=True, capture_output=True)
    print(r.stdout.strip(), r.stderr.strip()[-400:], flush=True)
    try:
        if r.returncode != 0:
            return 2
        return chain(a, run)
    finally:
        s = subprocess.run([*inst, "stop", str(run)], text=True, capture_output=True)
        print((s.stdout + s.stderr).strip(), flush=True)


def chain(a, run: Path) -> int:
    sim = f"http://127.0.0.1:{os.environ.get('SIM_PORT', '8962')}"
    roster = yaml.safe_load((REPO / "tests/fixtures/class25/roster.yaml").read_text(encoding="utf-8"))["students"]
    t = Teacher(sim, (run / "secrets/teacher_password").read_text().strip(), (run / "secrets/sim_token").read_text().strip())
    db = sqlite3.connect(f"file:{run}/state/tensei.db?mode=ro", uri=True)
    stage = db.execute("SELECT current_stage, season FROM game").fetchone()
    rows = load_map(STATE / "private" / "stages" / (stage[1] or "2027a") / f"{stage[0] or '3-5'}.yaml")
    plan = plan_good(rows, roster, RANGED)
    vdir = REPO / "vision" if (REPO / "vision/tensei_vision").exists() else Path.home() / "class_tensei_worktrees/req-0001-vision-marker-recognition/vision"
    rend = Renderer(vdir, STATE / "venvs/vision/bin/python", run / "frames-chain", run / "vision" / "sim_calib")
    v = Http(f"http://127.0.0.1:{os.environ.get('VISION_PORT', '8933')}")
    if not a.no_unity:
        wait_until(lambda: t.state().get("cabinet"), 180, 2, "Unity player connected")
    results = []
    for name, knobs, expect, label in CASES:
        pieces = [{"id": s["marker"], "x": plan[s["id"]]["x"], "y": plan[s["id"]]["y"], "heading_deg": plan[s["id"]]["heading_deg"]}
                  for s in roster]
        if name == "missing":
            pieces[12]["state"] = "absent"
        if name == "toppled":
            pieces[16]["state"] = "toppled"
        if name == "extra":
            pieces.append({"id": 31, "x": 9500, "y": 16500, "heading_deg": 0})
        k = {"seed": 3, "frames": 4, **knobs}
        doc = placement_doc(pieces, k)
        if name != "extra":
            doc["expected_ids"] = [s["marker"] for s in roster]
        out = rend.render(doc)
        cfg = json.loads((out / "vision_config.json").read_text())
        v.req("PUT", "/calibration/intrinsics", (out / "intrinsics.json").read_bytes(), {"Content-Type": "application/json"})
        v.req("PUT", "/config/geometry", json.dumps(cfg["geometry"]).encode(), {"Content-Type": "application/json"})
        v.req("PUT", "/config/source", json.dumps({"kind": "replay", "path": str(out), "fps": 8, "loop": True}).encode(),
              {"Content-Type": "application/json"})
        time.sleep(2)
        before = db.execute("SELECT COALESCE(MAX(id),0) FROM scans").fetchone()[0]
        t0 = time.time()
        msg = t.game("scan", ok=(200, 409))
        row = wait_until(lambda: db.execute("SELECT id, ok, error_code, result_json FROM scans WHERE id>? AND finished_at IS NOT NULL", (before,)).fetchone(),
                         90, 1, f"scan {name}")
        res = json.loads(row[3] or "{}")
        truth = {p["id"]: p for p in json.loads((out / "truth.json").read_text())["pieces"]}
        errs, herr = [], []
        for p in res.get("pieces", []):
            g = truth.get(p["id"])
            if g and g["state"] == "upright":
                errs.append(math.hypot(p["x_mm"] - g["x_mm"], p["y_mm"] - g["y_mm"]))
                herr.append(abs((p["heading_deg"] - g["heading_deg"] + 180) % 360 - 180))
        code = row[2]
        if expect is None:
            ok = bool(row[1]) and errs and max(errs) <= 5.0 and max(herr) <= 3.0
        elif expect == "any":
            ok = (bool(row[1]) and errs and max(errs) <= 5.0) or (not row[1] and code is not None)   # never a wrong "ok"
        else:
            ok = (not row[1]) and code in expect.split("|")   # never a false ok; the reported code may vary
        r = {"name": name, "label": label, "ok": bool(ok), "scan_ok": bool(row[1]), "error_code": code, "found": len(res.get("pieces", [])),
             "max_mm": round(max(errs), 2) if errs else None, "mean_mm": round(sum(errs) / len(errs), 2) if errs else None,
             "max_heading": round(max(herr), 2) if herr else None, "height_mm": cfg["geometry"]["camera_height_mm"],
             "wall_s": round(time.time() - t0, 1), "admin": msg}
        results.append(r)
        print(json.dumps(r, ensure_ascii=False), flush=True)
    # semester days: truth → vision → server bundle, from the run report
    rep = json.loads((run / "report.json").read_text(encoding="utf-8"))
    days = [d for d in rep["days"] if d.get("pos_err_mm")]
    worst = max((d["pos_err_mm"]["max"] for d in days), default=None)
    worst_h = max((d.get("heading_err_deg") or 0 for d in days), default=None)
    results.append({"name": "semester_days", "label": f"学期シミュレーションの全{len(days)}日（25駒×日数、サーバーのバンドルまで）",
                    "ok": worst is not None and worst <= 5.0 and worst_h <= 3.0, "max_mm": worst,
                    "max_heading": worst_h})
    unity_ok = [d for d in rep["days"] if d.get("unity_hash_ok") == 1]
    results.append({"name": "unity_hash", "label": f"Unityの検証ハッシュ一致 {len(unity_ok)}/{len([d for d in rep['days'] if d.get('wave_id')])} 日",
                    "ok": len(unity_ok) >= len([d for d in rep["days"] if d.get("wave_id") and not (d.get("injection") or {}).get("unity_crash_playing")])})
    (run / "chain.json").write_text(json.dumps(results, ensure_ascii=False, indent=1), encoding="utf-8")
    if a.junit:
        x = [f'<testsuite name="hardware-chain-sim" tests="{len(results)}" failures="{sum(not r["ok"] for r in results)}">']
        for r in results:
            x.append(f'<testcase name="{escape(r["name"])}">' + ("" if r["ok"] else f'<failure message="{escape(json.dumps(r, ensure_ascii=False))}"/>') + "</testcase>")
        x.append("</testsuite>")
        Path(a.junit).write_text("".join(x), encoding="utf-8")
    return 0 if all(r["ok"] for r in results) else 1


if __name__ == "__main__":
    sys.exit(main())
