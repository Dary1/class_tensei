#!/usr/bin/env python3
"""Put the PUBLIC dev instance (127.0.0.1:8920 → game.example.jp) into a clean demo state with the class25 fixture
(REQ-0012). Run only deliberately, after `server/deploy.sh` and a fresh database:
  dev_demo.py   → 25 fixture students (codes → ~/secrets/class_tensei/dev_student_codes.tsv, 0600), content ingested
                  from Forgejo, presentation votes cast by the fictional class and applied (provisional values), game
                  started, daily schedule paused (no camera/cabinet is attached to the dev instance).
The dev instance keeps the public practice season `s1`; production stages never run on a public URL."""
import json
import os
import sys
from pathlib import Path

import yaml

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
from client import Student, Teacher  # noqa: E402

SEC = Path.home() / "secrets" / "class_tensei"
REPO = HERE.parent.parent
roster = yaml.safe_load((REPO / "tests/fixtures/class25/roster.yaml").read_text(encoding="utf-8"))["students"]
t = Teacher("http://127.0.0.1:8920", (SEC / "teacher_admin_password").read_text().strip(), (SEC / "sim_token").read_text().strip())
t.login()
for i, s in enumerate(roster):
    t.save_student(s, (f"{'ABCDE'[i // 5]}-{i % 5 + 1}", 1.0 + (i % 5) * 1.2, 1.0 + (i // 5) * 1.0))
codes = t.regen_all_codes()
assert len(codes) == 25, len(codes)
f = SEC / "dev_student_codes.tsv"
fd = os.open(str(f) + ".tmp", os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
with os.fdopen(fd, "w", encoding="utf-8") as fh:
    fh.write("# class_tensei DEV instance — the fictional class25 fixture: id<TAB>nickname<TAB>login code\n")
    for s in roster:
        fh.write(f"{s['id']}\t{s['nickname']}\t{codes[s['id']]}\n")
os.replace(str(f) + ".tmp", f)
ing = t.ingest()
print("ingest", {k: v for k, v in ing.items() if k != "Messages"})
r = t.call("POST", "/api/admin/sessions", {"kind": "presentation"}, ok=(200, 409))
if "id" not in r:   # a previous attempt left a draft session: cancel it (teacher page) and start again
    t.post_form("/admin/sessions/1", {"act": "cancel"}, page="/admin/sessions/1")
    r = t.call("POST", "/api/admin/sessions", {"kind": "presentation"})
sess = r["id"]
items = [x["item"] for x in t.call("GET", f"/api/admin/sessions/{sess}")["items"]]
st = {s["id"]: Student("http://127.0.0.1:8920", s["id"], codes[s["id"]]) for s in roster}
import time
for s in st.values():   # the dev instance keeps its production login throttle (10/min per address)
    s.login()
    time.sleep(7)
cal_done = False
for it in items:
    t.call("POST", f"/api/admin/sessions/{sess}/items/{it['id']}/open")
    if not cal_done:
        state = st["akane"].vote_state()
        for cal in state.get("calibration") or []:
            for s in st.values():
                for a, lv in zip(("low", "mid", "high"), (2, 5, 8)):
                    s.calibrate(state["session"]["id"], cal["measure"], a, lv)
        cal_done = True
    subj = it.get("subjectId") or it.get("subject_id")
    for sid, s in st.items():
        if sid != subj:
            s.vote(it["id"], 4 + (hash((sid, subj)) % 3), True)
    t.call("POST", f"/api/admin/sessions/{sess}/items/{it['id']}/close")
print("apply", t.call("POST", f"/api/admin/sessions/{sess}/apply"))
print("start", t.game("start"))
print("pause", t.game("pause"))
print(json.dumps(t.state(), ensure_ascii=False)[:300])
