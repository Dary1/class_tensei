#!/usr/bin/env python3
"""Export the real class's state for the stage pipeline's class validator V9 (REQ-0015, teacher balance lever).

Reads the game server's SQLite database (read-only) and writes `class_state.yaml` for the PRIVATE pipeline config:
the approved cooldown/price levels of every student, the stage the class is on and the median gold a student has
earned so far. Nothing here is shown to students; the file belongs in ~/class_tensei_state/private/pipeline/.

Usage: export_class_state.py --db <state>/tensei.db --out <private>/pipeline/class_state.yaml
"""
from __future__ import annotations

import argparse
import sqlite3
import statistics
from pathlib import Path


def export(db: Path) -> str:
    c = sqlite3.connect(f"file:{db}?mode=ro", uri=True)
    c.row_factory = sqlite3.Row
    cd, price = {}, {}
    for r in c.execute("SELECT student_id, measure, level FROM levels ORDER BY student_id, measure"):
        (cd if r["measure"] == "cooldown" else price)[r["student_id"]] = int(r["level"])
    g = c.execute("SELECT current_stage, season FROM game ORDER BY id DESC LIMIT 1").fetchone()
    earned = [int(r["s"]) for r in c.execute("SELECT student_id, SUM(delta) s FROM gold_ledger WHERE delta > 0 GROUP BY student_id")]
    gold = int(statistics.median(earned)) if earned else 100

    def inline(d: dict) -> str:
        return "{ " + ", ".join(f"{k}: {v}" for k, v in sorted(d.items())) + " }"
    cd.setdefault("default", 5)
    price.setdefault("default", 5)
    return ("# Class state exported from the game server (REQ-0015). PRIVATE — never copy into the class repo.\n"
            "schema: 1\n"
            f"source: server-export season {g['season'] if g else '?'}\n"
            f"current_stage: \"{g['current_stage'] if g else '1-1'}\"\n"
            f"gold_now: {gold}\n"
            f"cooldown_levels: {inline(cd)}\n"
            f"price_levels: {inline(price)}\n"
            "# optional: students who equip without thinking / never shop (the teacher knows the class)\n"
            "careless: []\nno_shopping: []\n")


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--db", required=True, type=Path)
    ap.add_argument("--out", required=True, type=Path)
    a = ap.parse_args()
    text = export(a.db)
    tmp = a.out.with_suffix(".tmp")
    tmp.write_text(text, encoding="utf-8")
    tmp.replace(a.out)
    print(f"wrote {a.out}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
