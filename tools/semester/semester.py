#!/usr/bin/env python3
"""Whole-semester simulation (REQ-0012, 80-test-strategy §6) through the integrated system:

  Forgejo (real gates in the runner, teacher merges) → game server (simulation instance, fake clock) →
  vision (REAL service, replay frames rendered from the students' placements) → headless Linux Unity player.

Every student/teacher action goes through the real pages and endpoints. Writes <run>/report.json (+ screenshots);
`report.py` renders the Japanese HTML report.

  semester.py --run DIR [--scenario tests/e2e/semester.yaml] [--no-unity] [--max-days N] [--reuse-repo]
--no-unity: the cabinet is tools/Tensei.FakeCabinet (no display; screenshots, opening/ending playback and the Unity
fault injections are skipped). test_all --e2e runs `--no-unity --reuse-repo --max-days 1` as the step semester-smoke.
"""
from __future__ import annotations

import argparse
import datetime as dt
import hashlib
import json
import os
import re
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import time
import traceback
from pathlib import Path

import yaml

HERE = Path(__file__).resolve().parent
REPO_ROOT = HERE.parent.parent
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(REPO_ROOT / "tools" / "forgejo"))
sys.path.insert(0, str(REPO_ROOT / "tools" / "proc"))
import fj  # noqa: E402
import supervise  # noqa: E402
from client import HttpError, Student, Teacher, wait_until  # noqa: E402
from world import Renderer, load_map, perturb, placement_doc, plan_bad, plan_good, plan_greedy  # noqa: E402

STATE = Path(os.environ.get("CLASS_TENSEI_STATE", str(Path.home() / "class_tensei_state")))
ORG_REPO = os.environ.get("SIM_REPO", "class/tensei-sim")   # a second concurrent run uses its own sandbox repo
CONTEXTS = ["gate/ownership", "gate/build", "gate/ai-review", "gate/card", "gate/tests"]
RANGED = {"healer", "slow_area", "aoe", "boss_killer", "line", "poison", "buffer", "marker", "weaken", "regen", "reviver",
          "cone", "anti_ranged"}
JST = dt.timezone(dt.timedelta(hours=9))


def log(msg: str) -> None:
    print(f"[semester {time.strftime('%H:%M:%S')}] {msg}", flush=True)


def h8(*parts) -> int:
    return int(hashlib.sha256("|".join(map(str, parts)).encode()).hexdigest()[:8], 16)


class Sim:
    def __init__(self, a):
        self.a = a
        self.run = Path(a.run).resolve()
        self.sc = yaml.safe_load(Path(a.scenario).read_text(encoding="utf-8"))
        self.roster = yaml.safe_load((REPO_ROOT / "tests/fixtures/class25/roster.yaml").read_text(encoding="utf-8"))["students"]
        self.byid = {s["id"]: s for s in self.roster}
        self.ranges = {}
        for s in self.roster:   # basic-attack range from each student's card (what the class knows from lesson 3)
            y = yaml.safe_load((REPO_ROOT / "content/students" / s["id"] / "unit/unit.yaml").read_text(encoding="utf-8"))
            self.ranges[s["id"]] = int(y["stats"]["range"])
        self.port = int(os.environ.get("SIM_PORT", "8962"))
        self.base = f"http://127.0.0.1:{self.port}"
        self.vision = f"http://127.0.0.1:{os.environ.get('VISION_PORT', '8933')}"
        self.inst = [str(HERE / "instance.sh")]
        self.report: dict = {"run": self.run.name, "scenario": a.scenario, "started": time.strftime("%Y-%m-%dT%H:%M:%S%z"),
                             "phases": [], "days": [], "failures": [], "checks": [], "purchases": [], "students": {},
                             "screens": [], "votes": [], "prs": []}
        self.placements: dict[str, dict] = {}   # current physical board (lu, truth)
        self.placed_stage: dict[str, str] = {}
        self.unity = not a.no_unity
        # pin the player build for the whole run (other tracks may move unity-latest meanwhile)
        self.build = os.environ.get("BUILD") or os.path.realpath(STATE / "builds" / "unity-latest")
        self.report["unity_build"] = Path(self.build).name
        self.shots = self.run / "shots"
        self.shots.mkdir(parents=True, exist_ok=True)
        vdir = Path(os.environ.get("VISION_DIR") or (REPO_ROOT / "vision" if (REPO_ROOT / "vision/tensei_vision").exists()
                                                      else Path.home() / "class_tensei_worktrees/req-0001-vision-marker-recognition/vision"))
        self.vision_dir = vdir
        self.render = Renderer(vdir, STATE / "venvs/vision/bin/python", self.run / "frames", self.run / "vision" / "sim_calib")
        self.fake_now: dt.datetime | None = None
        self.stats = {"ok": 0, "fail": 0}

    # ------------------------------------------------------------------ bookkeeping
    def check(self, name: str, ok: bool, detail: str = "") -> bool:
        self.report["checks"].append({"name": name, "ok": bool(ok), "detail": detail, "day": self.cur_date()})
        self.stats["ok" if ok else "fail"] += 1
        if not ok:
            log(f"CHECK FAILED {name}: {detail}")
        return ok

    def cur_date(self) -> str | None:
        return self.fake_now.date().isoformat() if self.fake_now else None

    def phase(self, key: str, title: str, **kw) -> None:
        self.report["phases"].append({"key": key, "title": title, "at": self.cur_date(), **kw})
        log(f"== {title}")
        self.save()

    def save(self) -> None:
        tmp = self.run / "report.json.tmp"
        tmp.write_text(json.dumps(self.report, ensure_ascii=False, indent=1), encoding="utf-8")
        tmp.replace(self.run / "report.json")

    def secret(self, name: str) -> str:
        return (self.run / "secrets" / name).read_text().strip()

    def db(self):
        c = sqlite3.connect(f"file:{self.run}/state/tensei.db?mode=ro", uri=True, timeout=10)
        c.row_factory = sqlite3.Row
        return c

    def q(self, sql: str, *p):
        with self.db() as c:
            return [dict(r) for r in c.execute(sql, p).fetchall()]

    def sh(self, *args, check=True, env=None) -> subprocess.CompletedProcess:
        r = subprocess.run(list(args), capture_output=True, text=True, env={**os.environ, **(env or {})})
        if check and r.returncode != 0:
            raise RuntimeError(f"{args[:3]} failed: {r.stdout[-400:]} {r.stderr[-600:]}")
        return r

    def instance(self, *cmd) -> None:
        self.sh(*self.inst, cmd[0], str(self.run), *cmd[1:], env={"CONTENT_REPO": f"{fj.FORGEJO_URL}/{ORG_REPO}.git",
                                                                   "BUILD": self.build})

    # ------------------------------------------------------------------ clock
    def set_clock(self, t: dt.datetime) -> None:
        self.fake_now = t
        self.t.clock(set=t.isoformat())

    def advance(self, s: float) -> None:
        self.fake_now += dt.timedelta(seconds=s)
        self.t.clock(set=self.fake_now.isoformat())

    # ------------------------------------------------------------------ setup
    def setup(self) -> None:
        self.phase("setup", "準備：Forgejoのシミュレーション用リポジトリ、ゲームサーバー、ビジョン、Unityを起動")
        self.setup_forgejo()
        self.instance("publish")
        self.instance("start", *(["--unity"] if self.unity else []))
        self.t = Teacher(self.base, self.secret("teacher_password"), self.secret("sim_token"))
        self.cab_token = self.secret("cabinet_token")
        self.t.login()
        self.report["roster"] = [{k: s[k] for k in ("id", "nickname", "persona", "role", "marker")} for s in self.roster]
        self.set_clock(dt.datetime.fromisoformat(self.sc["start"] + "T08:30:00+09:00"))
        for i, s in enumerate(self.roster):
            self.t.save_student(s, (f"{'ABCDE'[i // 5]}-{i % 5 + 1}", 1.0 + (i % 5) * 1.2, 1.0 + (i // 5) * 1.0))
        self.codes = self.t.regen_all_codes()
        self.check("setup.codes", len(self.codes) == 25, f"{len(self.codes)} login slips")
        (self.run / "secrets" / "codes.json").write_text(json.dumps(self.codes))
        os.chmod(self.run / "secrets" / "codes.json", 0o600)
        self.t.schedule(self.sc.get("holidays", []))
        self.students = {sid: Student(self.base, sid, code) for sid, code in self.codes.items()}
        for st in self.students.values():
            st.login()
        self.check("setup.logins", True, "25 students logged in with their slips")
        self.install_media()
        self.vision_setup()
        if self.unity:
            wait_until(lambda: self.t.state().get("cabinet"), 90, 2, "Unity player connected")
            self.check("setup.unity_connected", True, "headless Linux player connected over /ws/cabinet")
        else:   # REQ-0026: --no-unity = tools/Tensei.FakeCabinet answers the scan handshake and verifies the waves
            wait_until(lambda: self.t.state().get("cabinet"), 90, 2, "FakeCabinet connected")
            self.check("setup.fakecabinet_connected", True, "FakeCabinet connected over /ws/cabinet (no Unity)")

    def setup_forgejo(self) -> None:
        import provision
        admin = fj.admin()
        self.fj = admin
        self.creds = json.loads(fj.read_secret("forgejo_students.json"))
        if self.a.reuse_repo and admin.exists(f"/repos/{ORG_REPO}"):
            self.work = Path(tempfile.mkdtemp(prefix="ct-sem-"))
            self.src_students = Path.home() / "class_tensei" / "content" / "students"
            self.check("setup.forgejo", True, f"{ORG_REPO} reused (dev iteration: lesson 2 already merged)")
            return
        if admin.exists(f"/repos/{ORG_REPO}"):
            admin.delete(f"/repos/{ORG_REPO}")
        team_ids = provision.ensure_org_and_teams(admin)
        provision.ensure_repo(admin, ORG_REPO.split("/")[1], team_ids)
        self.work = Path(tempfile.mkdtemp(prefix="ct-sem-"))
        self.teacher_git = self.git_as("teacher", fj.read_secret("forgejo_admin_token"), self.work / "teacher")
        main = str(Path.home() / "class_tensei")
        subprocess.run(["git", "clone", "-q", main, str(self.work / "teacher")], check=True)
        tg = self.teacher_git
        tg("config", "user.name", "teacher")
        tg("config", "user.email", "teacher@class.invalid")
        self.src_students = self.work / "students-src"
        shutil.copytree(self.work / "teacher" / "content" / "students", self.src_students)
        shutil.rmtree(self.work / "teacher" / "content" / "students")
        (self.work / "teacher" / "content" / "students").mkdir()
        (self.work / "teacher" / "content" / "students" / ".gitkeep").write_text("")
        mc = self.work / "teacher" / ".forgejo" / "workflows" / "main-ci.yml"
        if mc.exists():
            mc.unlink()   # (proposed) the sandbox repo runs the PR gates only; main CI stays on the class repo
        tg("add", "-A")
        tg("commit", "-qm", "semester sim: class repo at the start of the term (teacher content, no students yet)")
        tg("push", "-q", f"{fj.FORGEJO_URL}/{ORG_REPO}.git", "HEAD:refs/heads/main")
        provision.protect(admin, ORG_REPO.split("/")[1], [s["id"] for s in self.roster], provision.GATE_CONTEXTS)
        self.check("setup.forgejo", True, f"{ORG_REPO} recreated, branch protection with 5 gates")

    def git_as(self, login: str, password: str, d: Path):
        from e2e import GitAs
        return GitAs(login, password, d)

    def install_media(self) -> None:
        """Lesson-1 outputs: baked faces (Unity --tensei-bake-avatars) and the king's voice → the server's state dir."""
        st = self.run / "state"
        n_f = n_v = 0
        media = STATE / "media" / "class25"
        if not (media / "bake" / "faces").exists():
            self.sh(str(HERE / "media.sh"))
        (st / "faces").mkdir(parents=True, exist_ok=True)
        for f in (media / "bake" / "faces").glob("*.png"):
            shutil.copy2(f, st / "faces" / f.name); n_f += 1
        vf = media / "voice"
        if vf.exists():
            shutil.copytree(vf, st / "voice", dirs_exist_ok=True)
            n_v = len(list((st / "voice").rglob("*.wav")))
        ok_f = self.cabinet_get("/api/cabinet/faces/akane.png")[0] == 200 if n_f else False
        ok_v = self.cabinet_get("/api/cabinet/voice/akane.wav")[0] == 200 if n_v else False
        self.check("lesson1.media_served", ok_f and ok_v, f"faces {n_f}, voice files {n_v}; /api/cabinet/faces, /voice → 200")

    def cabinet_get(self, path: str):
        from client import Http
        h = Http(self.base, bearer=self.cab_token)
        st, body, _ = h.req("GET", path, ok=None)
        return st, body

    def vision_setup(self) -> None:
        """Installation: the simulated camera's lens calibration and mount geometry (vision-interface §3.4/§3.5)."""
        doc = self.board_doc({})   # empty board renders the calibration once
        out = self.render.render(doc)
        cfg = json.loads((out / "vision_config.json").read_text())
        from client import Http
        v = Http(self.vision)
        v.req("PUT", "/calibration/intrinsics", (out / "intrinsics.json").read_bytes(), {"Content-Type": "application/json"})
        v.req("PUT", "/config/geometry", json.dumps(cfg["geometry"]).encode(), {"Content-Type": "application/json"})
        self.vgeom = cfg["geometry"]
        self.check("setup.vision_calibrated", True, f"camera {self.sc['camera']['scenario']} height {cfg['geometry']['camera_height_mm']:.0f} mm")

    # ------------------------------------------------------------------ board / vision
    def board_doc(self, inj: dict) -> dict:
        pieces = []
        for s in self.roster:
            p = self.placements.get(s["id"])
            if not p:
                continue
            q = {"id": s["marker"], "x": p["x"], "y": p["y"], "heading_deg": p["heading_deg"]}
            if s["id"] in inj.get("absent_pieces", []):
                q["state"] = "absent"
            if s["id"] in inj.get("toppled", []):
                q["state"] = "toppled"
            pieces.append(q)
        for x in inj.get("extra", []):
            pieces.append({"id": x["marker"], "x": x["x"], "y": x["y"], "heading_deg": 0})
        knobs = {"scenario": self.sc["camera"]["scenario"], "seed": self.sc["camera"].get("seed", 1),
                 "frames": self.sc["camera"].get("frames", 1)}
        if inj.get("hands_frac"):
            knobs["hands_frac"] = inj["hands_frac"]
        return placement_doc(pieces, knobs)

    def show_board(self, inj: dict) -> Path:
        out = self.render.render(self.board_doc(inj))
        from client import Http
        Http(self.vision).req("PUT", "/config/source", json.dumps({"kind": "replay", "path": str(out), "fps": 8, "loop": True}).encode(),
                              {"Content-Type": "application/json"})
        time.sleep(1.5)
        return out

    def place(self, stage_id: str, mode: str) -> list[str]:
        """Students move their own pieces during the break (spec 3.2). Returns who moved."""
        rows = load_map(STATE / "private" / "stages" / self.sc["season"] / f"{stage_id}.yaml")
        variant = self.game_row().get("consecutive_losses") or 0
        if mode == "bad":
            target = plan_bad(rows, self.roster)
        else:
            # REQ-0015: the class tries the formations the season validator V9 counts as "plausible", in its order
            # (greedy, front tank, corner cluster, spread, then variations of greedy/front) — one per lost day
            # the class remembers what lost on this stage, also across a re-presentation (consecutive_losses resets there)
            tried = sum(1 for d in self.report["days"] if d.get("stage") == stage_id and d.get("mode") == "good"
                        and d.get("outcome") == "loss")
            target = self.validator_formation(stage_id, tried)
        mode_key = f"{mode}{variant % 4 if mode == 'good' else ''}"
        moved = []
        for s in self.roster:
            sid, per = s["id"], s["persona"]
            if sid in self.placements and per == "absentee":
                continue                          # never comes by: the piece stays where it was, bad days too (spec 3.2)
            if sid in self.placements and mode != "bad":
                if per == "sloppy" and self.placed_stage.get(sid) and h8(sid, stage_id) % 2 == 0:
                    continue                      # forgets to move on this stage
                if self.placed_stage.get(sid) == stage_id and mode_key == self.placed_mode.get(sid):
                    continue
            self.placements[sid] = target[sid]
            self.placed_stage[sid] = stage_id
            self.placed_mode[sid] = mode_key
            moved.append(sid)
        return moved

    def validator_formation(self, stage_id: str, attempt: int) -> dict[str, dict]:
        if not getattr(self, "stagegen", None):
            out = self.run / "stagegen"
            self.sh(str(STATE / "toolchains/dotnet/dotnet"), "build", str(REPO_ROOT / "tools/Tensei.StageGen"), "-c", "Release", "--nologo", "-v", "q", "-o", str(out))
            self.stagegen = out / "tensei-stagegen.dll"
        stage = STATE / "private" / "stages" / self.sc["season"] / f"{stage_id}.yaml"
        r = self.sh(str(STATE / "toolchains/dotnet/dotnet"), str(self.stagegen), "place", "--config", str(STATE / "private/pipeline/config.yaml"),
                    "--stage", str(stage), "--attempt", str(attempt))
        doc = json.loads(r.stdout.strip().splitlines()[-1])
        self.report.setdefault("formations", []).append({"stage": stage_id, "attempt": attempt, "strategy": doc["strategy"],
                                                         "variant": doc["variant"]})
        return {p["unit"]: {"x": p["x"], "y": p["y"], "heading_deg": p["facing"], "cell": [p["y"] // 1000, p["x"] // 1000]}
                for p in doc["placements"]}

    # ------------------------------------------------------------------ lesson 2: cards → PRs → gates → merges
    def lesson2(self) -> None:
        self.phase("lesson2", "第2コマ：効果の一覧を配り、紙のカード設計 → 全員がPRを出す（ゲート → 講師がマージ）")
        r = self.sh("git", "-C", str(REPO_ROOT), "diff", "--quiet", "HEAD", "--", "docs/guides/effects-ja.md", check=False)
        self.check("lesson2.handout_generated", (REPO_ROOT / "docs/guides/effects-ja.md").exists() and r.returncode == 0,
                   "docs/guides/effects-ja.md (generated by tensei-cli catalogue, unmodified)")
        bad = {b["student"]: b for b in self.sc["lesson2"]["bad_prs"]}
        prs = []
        for s in self.roster:
            sid = s["id"]
            d = self.work / f"pr-{sid}"
            subprocess.run(["git", "clone", "-q", str(self.work / "teacher"), str(d)], check=True)
            g = self.git_as(sid, self.creds[sid], d)
            g("checkout", "-q", "-b", f"{sid}/first")
            g("config", "user.name", sid)
            g("config", "user.email", f"{sid}@students.invalid")
            shutil.copytree(self.src_students / sid, d / "content" / "students" / sid)
            if sid in bad:
                self.apply_edit(d, bad[sid]["edit"])
            g("add", "-A")
            g("commit", "-qm", f"{sid}: ユニットとアイテム")
            g("push", "-q", f"{fj.FORGEJO_URL}/{ORG_REPO}.git", f"HEAD:refs/heads/{sid}/first")
            cl = fj.Client(basic=(sid, self.creds[sid]))
            p = self.retry(lambda: cl.post(f"/repos/{ORG_REPO}/pulls", {"head": f"{sid}/first", "base": "main",
                                                                      "title": f"{self.byid[sid]['nickname']}のユニットとアイテム",
                                                                      "body": "第2コマで設計したカードです。"}))
            prs.append({"sid": sid, "number": p["number"], "head": g("rev-parse", "HEAD").stdout.strip(), "g": g, "dir": d,
                        "bad": bad.get(sid)})
        log(f"{len(prs)} PRs opened; waiting for the gates")
        for pr in prs:
            st = self.wait_gates(pr["head"])
            pr["first"] = st
            if pr["bad"]:
                gate = pr["bad"]["expect_gate"]
                self.check(f"lesson2.bad_pr.{pr['sid']}", st.get(gate) == "failure" and all(v == "success" for k, v in st.items() if k != gate and k in ("gate/ownership",)),
                           f"PR #{pr['number']} {pr['bad']['what']}: {gate}={st.get(gate)}")
                # the student reads the Japanese gate comment, fixes the card/data and pushes again
                self.apply_edit(pr["dir"], pr["bad"]["edit"], revert=True)
                pr["g"]("commit", "-qam", f"{pr['sid']}: ゲートの指摘を直した")
                pr["g"]("push", "-q", f"{fj.FORGEJO_URL}/{ORG_REPO}.git", f"HEAD:refs/heads/{pr['sid']}/first")
                pr["head"] = pr["g"]("rev-parse", "HEAD").stdout.strip()
        for pr in prs:
            st = self.wait_gates(pr["head"])
            ok = all(st.get(c) == "success" for c in CONTEXTS)
            self.check(f"lesson2.gates_green.{pr['sid']}", ok, json.dumps(st, ensure_ascii=False))
            com = self.fj.get(f"/repos/{ORG_REPO}/issues/{pr['number']}/comments")
            self.report["prs"].append({"sid": pr["sid"], "number": pr["number"], "first": pr.get("first"), "final": st,
                                       "bad": pr["bad"]["what"] if pr["bad"] else None, "comments": len(com)})
        for pr in prs:
            self.retry(lambda: self.fj.post(f"/repos/{ORG_REPO}/pulls/{pr['number']}/merge", {"Do": "rebase"}), tries=6, wait=5)
        merged = sum(1 for pr in prs if self.fj.get(f"/repos/{ORG_REPO}/pulls/{pr['number']}").get("merged"))
        self.check("lesson2.teacher_merged", merged == 25, f"{merged}/25 merged by the teacher (rebase, linear)")
        ing = self.t.ingest()
        self.check("lesson2.ingest", int(ing.get("Added") or ing.get("added") or 0) >= 50,
                   json.dumps({k: (len(v) if isinstance(v, list) else v) for k, v in ing.items()}, ensure_ascii=False)[:300])
        self.report["ingest_first"] = ing
        self.save()

    def apply_edit(self, d: Path, e: dict, revert: bool = False) -> None:
        p = d / e["file"]
        t = p.read_text(encoding="utf-8")
        old, new = (e["new"], e["old"]) if revert else (e["old"], e["new"])
        assert old in t, f"edit target missing in {e['file']}"
        p.write_text(t.replace(old, new, 1), encoding="utf-8")

    def wait_gates(self, sha: str, timeout: int = 1800) -> dict:
        t0 = time.time()
        while time.time() - t0 < timeout:
            st = self.fj.get(f"/repos/{ORG_REPO}/commits/{sha}/status")
            by = {s["context"]: s["status"] for s in st.get("statuses") or []}
            if all(c in by and by[c] != "pending" for c in CONTEXTS):
                return by
            if any(by.get(c) == "failure" for c in ("gate/ownership", "gate/build")) and time.time() - t0 > 240:
                return by
            time.sleep(5)
        raise TimeoutError(f"gates for {sha[:10]}")

    @staticmethod
    def retry(fn, tries: int = 5, wait: float = 3):
        for k in range(tries):
            try:
                return fn()
            except fj.ApiError as e:
                if k == tries - 1:
                    raise
                time.sleep(wait)

    # ------------------------------------------------------------------ voting
    def run_session(self, kind: str, plan: dict) -> dict:
        sess = self.t.call("POST", "/api/admin/sessions", {"kind": kind}, ok=(200, 409))
        if "id" not in sess:
            self.check(f"{kind}.create", False, json.dumps(sess, ensure_ascii=False))
            return {}
        sid = sess["id"]
        detail = self.t.call("GET", f"/api/admin/sessions/{sid}")
        items = [x["item"] for x in detail["items"]]
        absent = set(plan.get("absent", []))
        voters = [s for s in self.roster if s["id"] not in absent]
        cal_done = set()
        approvals = plan.get("approve", {})
        out = {"session": sid, "kind": kind, "items": []}
        for n, it in enumerate(items):
            iid, subj, meas = it["id"], it["subjectId"] if "subjectId" in it else it.get("subject_id"), it.get("measure")
            self.t.call("POST", f"/api/admin/sessions/{sid}/items/{iid}/open")
            if n == 0 and self.unity:
                self.shot(f"vote_{kind}", "投票中の筐体（データ表示）")
            st0 = self.students[voters[0]["id"]].vote_state()
            for cal in st0.get("calibration") or []:
                if cal["measure"] in cal_done:
                    continue
                for v in voters:
                    anchors = self.persona(v)["anchors"]
                    for a, lv in zip(("low", "mid", "high"), anchors):
                        self.students[v["id"]].calibrate(st0["session"]["id"], cal["measure"], a, lv)
                cal_done.add(cal["measure"])
            rounds = 2 if (n == 0 and plan.get("revote_first")) else 1
            for rnd in range(rounds):
                if rnd == 1:   # the teacher asks for a revote on the closed result (3.8)
                    self.t.call("POST", f"/api/admin/sessions/{sid}/items/{iid}/close")
                    r = self.t.call("POST", f"/api/admin/sessions/{sid}/items/{iid}/revote")
                    if (r.get("item") or {}).get("status") != "open":
                        self.t.call("POST", f"/api/admin/sessions/{sid}/items/{iid}/open")
                    self.check(f"{kind}.teacher_revote", True, f"item {iid} round 2")
                for v in voters:
                    lv = max(1, self.vote_level(v, subj, meas, kind) + plan.get("shift", {}).get(subj, 0))
                    appr = approvals.get(subj, True) if kind == "represent" else (True if kind == "presentation" else None)
                    code, body = self.students[v["id"]].vote(iid, lv, appr)
                    if v["id"] == subj:
                        self.check(f"{kind}.author_rejected", code == 409, f"{subj} voting on own card → {code} {body.get('message', '')}")
                    elif code != 200:
                        self.check(f"{kind}.vote_ok", False, f"{v['id']} → {code} {body}")
            self.t.call("POST", f"/api/admin/sessions/{sid}/items/{iid}/close")
            d2 = self.t.call("GET", f"/api/admin/sessions/{sid}")
            fin = next(x for x in d2["items"] if x["item"]["id"] == iid)
            out["items"].append({"subject": subj, "measure": meas, "item": fin["item"], "tally": fin.get("tally")})
        msg = self.t.call("POST", f"/api/admin/sessions/{sid}/apply", ok=(200, 409))
        out["apply"] = msg
        self.report["votes"].append(out)
        self.save()
        return out

    def persona(self, s: dict) -> dict:
        return self.sc["personas"][s["persona"]]

    def vote_level(self, v: dict, subj: str, meas: str, kind: str) -> int:
        p = self.persona(v)
        base = self.sc["true_levels"].get(subj, {}).get(meas, 5)
        if kind == "patch":
            base = self.sc["true_levels"].get(subj, {}).get(meas + "_patch", base)
        lv = base + p["bias"] + (h8(v["id"], subj, meas, kind) % 3 - 1) * p.get("noise", 0)
        return max(1, min(10, lv))

    # ------------------------------------------------------------------ the day
    def school_days(self):
        d = dt.date.fromisoformat(self.sc["start"])
        hol = set(self.sc.get("holidays", []))
        while True:
            if d.isoweekday() <= 5 and d.isoformat() not in hol:
                yield d
            d += dt.timedelta(days=1)

    def day_row(self, date: str) -> dict:
        r = self.q("SELECT * FROM days WHERE date=?", date)
        return r[0] if r else {}

    def game_row(self) -> dict:
        return self.q("SELECT * FROM game")[0]

    def run_day(self, date: dt.date, n: int, at: str = "12:00:00", now_wave: bool = False) -> dict:
        ds = date.isoformat()
        g = self.game_row()
        stage = g["current_stage"]
        inj = dict(self.sc.get("injections", {}).get(n) or {})
        mode = "bad" if self.forcing else "good"
        moved = self.place(stage, mode)
        day = {"date": ds, "n": n, "stage": stage, "mode": mode, "moved": moved, "injection": inj, "events": [],
               "attempts": 0}
        log(f"day {n} {ds} stage {stage} mode {mode} inj {inj or '-'}")
        self.show_board(inj)
        if inj.get("vision_down"):
            self.instance("stop-vision"); day["events"].append("ビジョンを停止（カメラサービス停止を再現）")
        if inj.get("unity_down") and self.unity:
            self.instance("stop-unity"); day["events"].append("Unityプレイヤーを停止（筐体アプリ停止を再現）")
        if now_wave:
            self.set_clock(dt.datetime.fromisoformat(f"{ds}T{at}+09:00"))
            msg = self.t.game("wave")
            day["events"].append(f"講師が「今すぐウェーブ」：{msg}")
        else:
            self.set_clock(dt.datetime.fromisoformat(f"{ds}T{at}+09:00") - dt.timedelta(seconds=3))
        t0 = time.time()
        restarted = killed = False
        fixed = False
        nudged = None
        teacher_retries = 0
        shot_scan = shot_wave = False
        last_status = None
        while True:
            row = self.day_row(ds)
            status = row.get("status")
            if status != last_status:
                day["events"].append(f"{self.fake_now.strftime('%H:%M:%S')} 状態 {status}" + (f"（{row.get('error_code')}）" if row.get("error_code") else ""))
                last_status = status
            if status == "published" or status == "skipped":
                break
            if time.time() - t0 > self.sc.get("day_timeout_s", 1500):
                day["events"].append("タイムアウト"); self.check("day.timeout", False, ds); break
            if status == "scanning" and self.unity and not shot_scan and n in self.sc.get("shots_scan_days", [1]):
                shot_scan = bool(self.shot(f"scan_d{n}", "スキャン中の盤（暗い盤と8つの基準マーカー）"))
            if status in ("scan_failed",) and row.get("next_attempt_at"):
                nxt = dt.datetime.fromisoformat(row["next_attempt_at"])
                if nxt > self.fake_now:          # waiting for the automatic retry: the class fixes the board now
                    if not fixed:
                        self.recover(inj, day); fixed = True
                    elif row.get("error_code") == "MISSING_PIECES" and not inj.get("keep_missing") and row.get("scan_id") != nudged:
                        nudged = row.get("scan_id")
                        self.nudge_missing(ds, stage, day)
                    self.set_clock(nxt + dt.timedelta(seconds=1))
                    continue
            if status == "needs_teacher":
                act = inj.get("teacher_action", "retry")
                if not fixed and act != "force":
                    self.recover(inj, day); fixed = True
                elif act == "retry":
                    teacher_retries += 1
                    if row.get("error_code") == "MISSING_PIECES":
                        self.nudge_missing(ds, stage, day)
                    if teacher_retries > 2:
                        act = "skip"
                        self.check("day.unrecovered", False, f"{ds}: still {row.get('error_code')} after 2 teacher retries → skip")
                msg = self.t.game(act, ok=(200, 409))
                day["events"].append(f"講師が「{ {'force': '欠けた駒を前回の位置で実行', 'skip': '今日はスキップ'}.get(act, '再スキャン') }」：{msg}")
                inj["teacher_action"] = "retry"
                time.sleep(1)
                continue
            if status == "playing":
                if self.unity and not shot_wave and n in self.sc.get("shots_wave_days", [1]):
                    time.sleep(6)
                    shot_wave = bool(self.shot(f"wave_d{n}", f"ウェーブ再生中（{stage}）"))
                if inj.get("server_restart") and not restarted:
                    keep = self.fake_now
                    self.instance("stop-server"); self.instance("start-server")
                    self.set_clock(keep); restarted = True
                    day["events"].append("再生中にゲームサーバーを再起動（再接続後に wave_play を再送）")
                    self.t.login()
                    continue
                if inj.get("unity_crash_playing") and self.unity and not killed:
                    self.instance("stop-unity"); killed = True
                    day["events"].append("再生中にUnityプレイヤーが停止（クラッシュを再現）")
                    if row.get("deadline"):
                        self.set_clock(dt.datetime.fromisoformat(row["deadline"]) + dt.timedelta(seconds=2))
                    continue
            if status in ("idle", None, "scanning", "simulating", "playing", "scan_failed"):
                self.advance(1)
                time.sleep(0.8 if status == "playing" else 0.4)
        if killed or (inj.get("unity_down") and self.unity):
            self.instance("start-unity")
            wait_until(lambda: self.t.state().get("cabinet"), 120, 2, "Unity reconnect")
            day["events"].append("Unityプレイヤーを再起動、再接続")
        if inj.get("vision_down"):
            self.instance("start-vision")
        row = self.day_row(ds)
        day.update({"status": row.get("status"), "attempts": row.get("attempts"), "error_code": row.get("error_code"),
                    "wave_id": row.get("wave_id")})
        if row.get("wave_id"):
            self.after_wave(day)
        self.report["days"].append(day)
        self.save()
        return day

    def nudge_missing(self, ds: str, stage: str, day: dict) -> None:
        """The pane lists the students whose piece was not found; they move it one cell toward the middle (spec 3.2)."""
        last = self.q("SELECT result_json FROM scans WHERE date=? AND finished_at IS NOT NULL AND ok=0 AND result_json IS NOT NULL ORDER BY id DESC LIMIT 1", ds)
        miss = set(json.loads(last[0]["result_json"]).get("missing", [])) if last else set()
        rows = load_map(STATE / "private" / "stages" / self.sc["season"] / f"{stage}.yaml")
        used = {tuple(p["cell"]) for p in self.placements.values()}
        moved = []
        for s in self.roster:
            if s["marker"] not in miss or s["id"] not in self.placements:
                continue
            r0, c0 = self.placements[s["id"]]["cell"]
            best = None
            for r in range(1, 17):
                for c in range(1, 17):
                    if rows[r][c] == "." and (r, c) not in used:
                        d = abs(r - r0) + abs(c - c0)
                        towards = abs(r - 8.5) + abs(c - 8.5) < abs(r0 - 8.5) + abs(c0 - 8.5)
                        k = (d if towards else d + 10, r, c)
                        best = min(best, k) if best else k
            if best:
                _, r, c = best
                used.add((r, c))
                x, y = c * 1000 + 500, r * 1000 + 500
                self.placements[s["id"]] = {**self.placements[s["id"]], "x": x, "y": y, "cell": [r, c]}
                moved.append(s["id"])
        if moved:
            self.show_board({})
            day["events"].append(f"「駒が見つかりません」と表示 → {'、'.join(moved)} が駒を少し内側に動かした")
            self.report.setdefault("nudges", []).append({"date": ds, "stage": stage, "students": moved})

    def recover(self, inj: dict, day: dict) -> None:
        """What the class / systemd does after a failed scan (00-overview §3.1)."""
        if inj.get("vision_down"):
            self.instance("start-vision"); day["events"].append("systemd がビジョンを再起動")
            time.sleep(2); self.show_board({})
        elif inj.get("unity_down") and self.unity:
            self.instance("start-unity")
            wait_until(lambda: self.t.state().get("cabinet"), 120, 2, "Unity reconnect")
            day["events"].append("筐体アプリを再起動、再接続")
        elif inj.get("keep_missing"):
            day["events"].append("欠けた駒は誰も直さない（休んだ生徒の駒が倒れて外に落ちた）")
            return
        else:
            what = ("駒を戻した" if inj.get("absent_pieces") else "余分な駒を片付けた" if inj.get("extra") else
                    "倒れた駒を立てた" if inj.get("toppled") else "盤の上の手をどけた" if inj.get("hands_frac") else "確認した")
            self.show_board({}); day["events"].append(f"生徒が{what}（次の再スキャンへ）")

    def after_wave(self, day: dict) -> None:
        w = self.q("SELECT * FROM waves WHERE id=?", day["wave_id"])[0]
        day.update({"outcome": w["outcome"], "temple_hp": w["temple_hp"], "final_hash": w["final_hash"], "end_tick": w["end_tick"],
                    "mvp": w["mvp_id"], "unity_hash_ok": w["unity_hash_ok"], "fallback_used": w["fallback_used"],
                    "bundle_sha256": w["bundle_sha256"]})
        expect_fb = bool(day["injection"].get("unity_crash_playing") or day["injection"].get("library_mismatch")) or not self.unity
        if self.unity and not expect_fb:
            self.check("day.unity_hash_ok", w["unity_hash_ok"] == 1 and not w["fallback_used"],
                       f"wave {w['id']}: Unity検証 {w['unity_hash_ok']} fallback {w['fallback_used']}")
        elif expect_fb and self.unity:
            self.check("day.fallback_published", w["fallback_used"] == 1, f"wave {w['id']} published with fallback")
        elif not self.unity:
            self.check("day.cabinet_hash_ok", w["unity_hash_ok"] == 1, f"wave {w['id']}: FakeCabinet検証 {w['unity_hash_ok']}")
        bdir = self.run / "state" / "waves" / str(w["id"])
        bundle = json.loads((bdir / "bundle.json").read_text())
        day["bundle_core"] = hashlib.sha256(json.dumps({k: v for k, v in bundle.items() if k not in ("content_commit", "wave_id", "created_at")},
                                                       sort_keys=True).encode()).hexdigest()[:16]
        # hardware chain: placement truth → rendered camera frames → vision → the server's stored scan (≤ 5 mm, ≤ 3°).
        # (Bundle positions can differ on purpose: the core snaps pieces standing on non-buildable cells.)
        sc = self.q("SELECT result_json FROM scans WHERE date=? AND ok=1 AND result_json IS NOT NULL ORDER BY id DESC LIMIT 1", day["date"])
        bymarker = {s["marker"]: self.placements[s["id"]] for s in self.roster if s["id"] in self.placements}
        errs, herrs = [], []
        mm = 2160 * 0.2854 / 18000
        forced = bool(day["injection"].get("teacher_action") == "force")
        for p in (json.loads(sc[0]["result_json"]).get("pieces", []) if sc and not forced else []):
            t = bymarker.get(p.get("id"))
            if not t or "x_mm" not in p:
                continue
            errs.append(((p["x_mm"] - t["x"] * mm) ** 2 + (p["y_mm"] - t["y"] * mm) ** 2) ** 0.5)
            herrs.append(abs((p["heading_deg"] - t["heading_deg"] + 180) % 360 - 180))
        if errs:
            day["pos_err_mm"] = {"max": round(max(errs), 2), "mean": round(sum(errs) / len(errs), 2), "n": len(errs)}
            day["heading_err_deg"] = round(max(herrs), 2)
            self.check("chain.position", max(errs) <= 5.0 and max(herrs) <= 3.0,
                       f"{len(errs)} pieces: max {max(errs):.2f} mm, heading {max(herrs):.1f}°")
        day["misplaced"] = sum(1 for u in bundle.get("placements", []) if u.get("misplaced"))
        self.invariants(day)
        day["economy"] = {
            "gold_total": self.q("SELECT COALESCE(SUM(delta),0) s FROM gold_ledger")[0]["s"],
            "items_owned": self.q("SELECT COUNT(*) n FROM inventory")[0]["n"],
            "equipped": self.q("SELECT COUNT(*) n FROM equipment WHERE item_id IS NOT NULL")[0]["n"]}
        if getattr(self, "pending_rework_check", False):
            for rw in self.cur_reworks:
                want = rw["new"] if rw["approve"] else rw["old"]
                self.check(f"represent.after.{rw['student']}", unit_field(bundle, rw["student"], rw["field"]) == want,
                           f"{rw['student']}: {'approved rework' if rw['approve'] else 'rejected rework → old revision'} used in wave {w['id']}")
            cl = self.game_row()["consecutive_losses"]
            self.report["after_represent_losses"] = cl
            self.pending_rework_check = False
        if self.unity and day["n"] in self.sc.get("shots_result_days", [1]):
            time.sleep(3)
            self.shot(f"result_d{day['n']}", f"結果表示（{day['stage']} {'勝利' if w['outcome'] == 'win' else '敗北'}）")

    def invariants(self, day: dict) -> None:
        bal = self.q("SELECT student_id, SUM(delta) b FROM gold_ledger GROUP BY student_id")
        self.check("inv.balance_nonnegative", all(r["b"] >= 0 for r in bal), f"{len(bal)} balances")
        eq = self.q("SELECT e.student_id, e.item_id FROM equipment e LEFT JOIN inventory i ON i.student_id=e.student_id AND i.item_id=e.item_id WHERE e.item_id IS NOT NULL AND i.item_id IS NULL")
        self.check("inv.equipment_owned", not eq, f"{len(eq)} equipped but not owned")
        per = self.q("SELECT date, COUNT(*) n FROM waves WHERE published_at IS NOT NULL GROUP BY date HAVING n > 1")
        self.check("inv.one_wave_per_day", not per, json.dumps(per))
        wk = self.q("SELECT date FROM waves")
        bad = [r["date"] for r in wk if dt.date.fromisoformat(r["date"]).isoweekday() > 5 or r["date"] in self.sc.get("holidays", [])]
        self.check("inv.no_wave_on_holiday", not bad, json.dumps(bad))

    # ------------------------------------------------------------------ economy (between days)
    def shop_round(self, date: dt.date, n: int) -> None:
        absent = set(self.sc.get("absent_by_day", {}).get(n, []))
        for s in self.roster:
            sid, p = s["id"], self.persona(s)
            if s["persona"] == "absentee" or sid in absent:
                continue
            st = self.students[sid]
            page = st.page_af("/shop")
            offers = parse_shop(page)
            bal = parse_balance(page)
            owned = [o for o in offers if o["owned"]]
            buy = None
            cand = [o for o in offers if not o["owned"] and o["price"] is not None and o["price"] <= bal]
            role = content_role(sid)
            thoughtful = s["persona"] not in ("sloppy", "absentee")
            if thoughtful:   # REQ-0015: the class talks about what fits whom — only items that help one's own role
                cand = [o for o in cand if item_fit(role, item_stats(o["author"])) > 0]
            if cand and (thoughtful or h8(sid, n) % 100 < p["buy_pct"]):   # a fitting item is never left on the shelf
                pref = p["prefers"]
                if pref == "own" and any(o["author"] == sid for o in cand):
                    buy = next(o for o in cand if o["author"] == sid)
                elif pref == "cheap":
                    buy = min(cand, key=lambda o: (o["price"], o["author"]))
                elif pref == "expensive":
                    buy = max(cand, key=lambda o: (o["price"], o["author"]))
                elif thoughtful:   # careful / library: the best fit for the role among the affordable items
                    buy = max(cand, key=lambda o: (item_fit(role, item_stats(o["author"])), -o["price"], o["author"]))
                else:   # popular: the items the class talks about (fixed favourites), else cheapest
                    fav = [o for o in cand if o["author"] in self.sc["popular_items"]]
                    buy = (sorted(fav, key=lambda o: self.sc["popular_items"].index(o["author"]))[0] if fav
                           else min(cand, key=lambda o: (o["price"], o["author"])))
            if buy:
                ok, msg = st.buy(buy["author"])
                after = parse_balance(st.page_af("/shop"))
                bought = after == bal - buy["price"]
                self.report["purchases"].append({"date": date.isoformat(), "n": n, "sid": sid, "item": buy["author"],
                                                 "price": buy["price"], "ok": bought})
                if bought:
                    owned.append(buy)
            # equip up to 3 owned items (slots 1..3). REQ-0015: the REQ-0012 driver equipped the alphabetically first three
            # (akane hp+2/speed-1, bunta hp+3/atk-1, chihiro range+1/hp-1 on 23 of 25 units: -22 % basic-attack DPS for every
            # damage dealer) — no class does that. Thoughtful students equip the best fit for their role; sloppy ones keep
            # the first three they own.
            if thoughtful:
                want = sorted((o["author"] for o in owned), key=lambda a: (-item_fit(role, item_stats(a)), a))[:3]
            else:
                want = sorted(o["author"] for o in owned)[:3]
            for slot, item in enumerate(want, start=1):
                st.equip(slot, item)
        self.save()

    # ------------------------------------------------------------------ screenshots
    def shot(self, name: str, caption: str) -> dict | None:
        r = self.t.capture(name)
        if not r or not r.get("path"):
            return None
        src = Path(r["path"])
        dst = self.shots / f"{name}.jpg"
        py = STATE / "venvs/vision/bin/python"
        subprocess.run([str(py), "-c", "import cv2,sys;i=cv2.imread(sys.argv[1]);i=cv2.resize(i,(1920,1080),interpolation=cv2.INTER_AREA);cv2.imwrite(sys.argv[2],i,[cv2.IMWRITE_JPEG_QUALITY,82])",
                        str(src), str(dst)], check=False)
        try:
            src.unlink()
        except OSError:
            pass
        rec = {"file": f"shots/{dst.name}", "caption": caption, "day": self.cur_date(), "mode": r.get("mode")}
        self.report["screens"].append(rec)
        return rec

    # ------------------------------------------------------------------ the semester
    def main(self) -> int:
        self.placed_mode: dict[str, str] = {}
        self.forcing = False
        try:
            self.setup()
            if self.a.reuse_repo:
                self.report["ingest_first"] = self.t.ingest()
            else:
                self.lesson2()
            days = self.school_days()
            d0 = next(days)   # lesson 3 day
            self.set_clock(dt.datetime.fromisoformat(f"{d0.isoformat()}T09:00:00+09:00"))
            self.phase("lesson3", "第3コマ：発表会（基準カードで物差し合わせ → 投票 → 仮の値）→ ゲーム開始・オープニング → 最初のウェーブ")
            pres = self.run_session("presentation", self.sc["lesson3"])
            lv = self.q("SELECT * FROM levels")
            self.check("lesson3.levels_provisional", len(lv) >= 40 and all(r.get("provisional", 1) in (1, None) for r in lv),
                       f"{len(lv)} levels set")
            msg = self.t.game("start")
            self.check("lesson3.game_started", self.game_row()["started_at"] is not None, msg)
            if self.unity:
                time.sleep(30); self.shot("opening", "オープニング：玉座の前で王様が一人ずつニックネームを呼ぶ")
                try:
                    wait_until(lambda: (self.t.state().get("cinematics") or {}).get("opening_done"), 420, 5, "opening_done")
                    seen = True
                except TimeoutError:
                    seen = False
                self.check("lesson3.opening_played", seen, "opening_play → the player reports opening_done")
            n = 1
            day = self.run_day(d0, n, at="10:40:00", now_wave=True)
            self.check("lesson3.first_wave", day.get("status") == "published", f"first wave {day.get('outcome')}")
            self.shop_round(d0, n)
            patch_done = represent_done = False
            for d in days:
                n += 1
                if n > self.a.max_days:
                    g = self.game_row()
                    self.check("semester.cleared_within_limit", False,
                               f"not cleared after {self.a.max_days} school days (stuck at {g['current_stage']})")
                    self.phase("ending_manual", f"{self.a.max_days}授業日で打ち切り（{g['current_stage']} を越えられない）→ 先生が「エンディング再生」でエンドロールを確認")
                    self.t.game("ending", ok=(200, 409))
                    self.ending()
                    break
                self.set_clock(dt.datetime.fromisoformat(f"{d.isoformat()}T08:30:00+09:00"))
                g = self.game_row()
                if not patch_done and n >= self.sc["patch_after_days"]:
                    self.phase("patch", "調整パッチ回：実際に遊んだ後の再投票（値が確定）")
                    self.run_session("patch", {"absent": self.sc.get("absent_by_day", {}).get(n, [])})
                    patch_done = True
                req = self.q("SELECT * FROM represent_requests WHERE closed_at IS NULL")
                if req and not represent_done and not self.forcing:
                    # REQ-0015: stuck before the scripted wall — the class still reworks and re-decides (spec 2.3); the
                    # scripted re-presentation (approve/reject) stays for the forced wall
                    self.auto_reworks(len(self.report.get("auto_reworks", [])))
                    self.represent(req[0], auto=True)
                elif req and not represent_done:
                    self.represent(req[0])
                    represent_done = True
                    self.forcing = False
                elif req and represent_done:
                    # stuck again: the class reworks more units and re-decides their cooldowns (spec 2.3 「成長していく」)
                    self.auto_reworks(len(self.report.get("auto_reworks", [])))
                    self.represent(req[0], auto=True)
                if (not represent_done and not self.forcing and g["current_stage"] == self.sc["force_loss_stage"]):
                    self.forcing = True
                    self.phase("forced", f"壁ステージ {g['current_stage']} で3連敗を強制（悪い配置）")
                    self.rework_prs()
                day = self.run_day(d, n)
                if d.isoweekday() == 5:
                    self.weekly_check(d)
                g = self.game_row()
                if g["cleared_at"]:
                    self.phase("cleared", f"3-5 をクリア（{n}授業日目）→ 自動でエンディング")
                    # REQ-0015: a NATURAL clear — the server starts the ending by itself (no teacher button), and the
                    # semester fits one term (spec 1.3: ≈ 6–10 school weeks incl. retries → ≤ 50 school days)
                    self.check("semester.cleared_naturally", True, f"3-5 won on school day {n}")
                    self.check("semester.term_length", n <= 50, f"{n} school days (term: ≤ 50)")
                    self.report["ending_auto"] = {"day": n, "teacher_button": False}   # ending.played below proves the server sent ending_play
                    self.ending()
                    break
                self.shop_round(d, n)
            self.lesson4()
        except Exception as e:  # noqa: BLE001
            self.check("semester.exception", False, f"{type(e).__name__}: {e}")
            self.report["traceback"] = traceback.format_exc()
        finally:
            # REQ-0025: the instance ends with the run (the REQ-0021 run left its vision service and game server behind);
            # the supervising unit kills whatever this misses, the check records it
            try:
                r = self.sh(*self.inst, "stop", str(self.run), check=False)
                self.report["teardown"] = {"rc": r.returncode, "out": (r.stdout + r.stderr)[-800:]}
                self.check("teardown.nothing_left", r.returncode == 0, (r.stdout + r.stderr).strip()[-400:])
            except Exception as e:  # noqa: BLE001
                self.check("teardown.nothing_left", False, f"{type(e).__name__}: {e}")
            self.report["finished"] = time.strftime("%Y-%m-%dT%H:%M:%S%z")
            self.report["stats"] = self.stats
            self.save()
            if getattr(self, "work", None):   # REQ-0015: the work clones (≈ 0.4–0.9 GB each) filled the shared /tmp tmpfs
                shutil.rmtree(self.work, ignore_errors=True)
        return 0 if self.stats["fail"] == 0 else 1

    # ------------------------------------------------------------------ re-presentation (2.3, 3.9)
    def rework_prs(self, reworks: list | None = None) -> None:
        """Students submit reworks whenever they like (spec 2.3); merged, they wait for class approval."""
        reworks = reworks if reworks is not None else self.sc["reworks"]
        self.rework_round = getattr(self, "rework_round", 0) + 1
        self.cur_reworks = reworks
        self.rework_heads = {}
        for rw in reworks:
            sid = rw["student"]
            d = self.work / f"rw-{sid}-{self.rework_round}"
            self.git_as(sid, self.creds[sid], d.parent)("clone", "-q", f"{fj.FORGEJO_URL}/{ORG_REPO}.git", str(d))
            g = self.git_as(sid, self.creds[sid], d)
            g("checkout", "-q", "-b", f"{sid}/rework-{self.run.name}-{self.rework_round}")
            g("config", "user.name", sid)
            g("config", "user.email", f"{sid}@students.invalid")
            self.apply_edit(d, rw["edit"])
            g("commit", "-qam", f"{sid}: スキルを作り直した（再発表で承認してもらう）")
            g("push", "-q", f"{fj.FORGEJO_URL}/{ORG_REPO}.git", f"HEAD:refs/heads/{sid}/rework-{self.run.name}-{self.rework_round}")
            cl = fj.Client(basic=(sid, self.creds[sid]))
            p = self.retry(lambda: cl.post(f"/repos/{ORG_REPO}/pulls", {"head": f"{sid}/rework-{self.run.name}-{self.rework_round}", "base": "main",
                                                                      "title": "スキルの作り直し", "body": rw["what"]}))
            head = g("rev-parse", "HEAD").stdout.strip()
            st = self.wait_gates(head)
            self.check(f"rework.gates.{sid}", all(st.get(c) == "success" for c in CONTEXTS), json.dumps(st))
            self.retry(lambda: self.fj.post(f"/repos/{ORG_REPO}/pulls/{p['number']}/merge", {"Do": "rebase"}), tries=6, wait=5)
            self.rework_heads[sid] = rw
        ing = self.t.ingest()
        subm = self.q("SELECT student_id, kind, status FROM revisions WHERE status='submitted'")
        self.check("rework.submitted_not_live", {r["student_id"] for r in subm} >= {rw["student"] for rw in reworks},
                   f"submitted (waiting for approval): {sorted({r['student_id'] for r in subm})}")
        self.report["rework_ingest"] = ing

    def auto_reworks(self, k: int) -> None:
        """Five students strengthen their skill (power +40 %) and submit it through the gates; merged, waiting for approval."""
        d = self.work / f"auto-{k}"
        self.git_as("teacher", fj.read_secret("forgejo_admin_token"), d.parent)("clone", "-q", f"{fj.FORGEJO_URL}/{ORG_REPO}.git", str(d))
        cands = []
        for s in self.roster:
            f = d / "content/students" / s["id"] / "unit/unit.yaml"
            m = re.search(r"power:\s*\{ type: power, value: (\d+) \}", f.read_text(encoding="utf-8")) if f.exists() else None
            if m and int(m.group(1)) <= 500:
                cands.append((s["id"], m.group(0), int(m.group(1))))
        cands.sort()
        pick = [cands[(k * 5 + i) % len(cands)] for i in range(min(5, len(cands)))]
        last = self.q("SELECT id FROM waves ORDER BY id DESC LIMIT 1")
        live = json.loads((self.run / "state" / "waves" / str(last[0]["id"]) / "bundle.json").read_text()) if last else {}
        rws = []
        for sid, old, v in pick:
            new = old.replace(f"value: {v}", f"value: {round(v * 1.4)}")
            rws.append({"student": sid, "approve": True, "what": "スキルを強くした（再発表）", "field": "skill.params.power",
                        "old": unit_field(live, sid, "skill.params.power") or float(v),   # live = last approved (a rejected rework stays out)
                        "new": float(round(v * 1.4)), "level_shift": -2,
                        "edit": {"file": f"content/students/{sid}/unit/unit.yaml", "old": old, "new": new}})
        self.report.setdefault("auto_reworks", []).append(rws)
        self.rework_prs(rws)

    def represent(self, req: dict, auto: bool = False) -> None:
        self.phase("represent", f"再発表のコマ：{req['stage_id']} で3連敗 → 作り直したユニットをクラスが承認／却下、クールダウンを決め直す")
        # the game kept the old revisions until now (2.3)
        last = self.q("SELECT id FROM waves ORDER BY id DESC LIMIT 1")[0]["id"]
        b = json.loads((self.run / "state" / "waves" / str(last) / "bundle.json").read_text())
        for rw in self.cur_reworks:
            v = unit_field(b, rw["student"], rw["field"])
            self.check(f"represent.old_revision_live.{rw['student']}", v == rw["old"],
                       f"{rw['student']}: wave {last} uses {rw['field']}={v} (approved revision {rw['old']}, rework {rw['new']} waits for approval)")
        plan = {"approve": {rw["student"]: rw["approve"] for rw in self.cur_reworks}, "absent": [],
                "shift": {rw["student"]: rw.get("level_shift", 0) for rw in self.cur_reworks}}
        self.run_session("represent", plan)
        self.pending_rework_check = True

    def weekly_check(self, d: dt.date) -> None:
        mon = d - dt.timedelta(days=d.isoweekday() - 1)
        week = [p for p in self.report["purchases"] if p["ok"] and mon.isoformat() <= p["date"] <= d.isoformat()]
        # purchases of the evening before Monday's wave belong to the previous week's Friday — count by date as the server does
        cnt: dict[str, int] = {}
        for p in week:
            cnt[p["item"]] = cnt.get(p["item"], 0) + 1
        top = max(cnt.values()) if cnt else 0
        expect = sorted(k for k, v in cnt.items() if v == top) if cnt else []
        # REQ-0015: the server posts the announcement right after publication; wait for THIS week's one (run6 read the
        # table a moment too early on 2027-04-23 and saw nothing, although the server had posted the right item)
        ann = []
        for _ in range(30):
            ann = self.q("SELECT * FROM announcements WHERE kind='weekly_top_item' AND payload_json LIKE ? ORDER BY id DESC LIMIT 1",
                         f'%"week":"{mon.isoformat()}"%')
            if ann:
                break
            time.sleep(1)
        body = (ann[0]["body"] if ann else "") or ""
        payload = json.loads(ann[0]["payload_json"] or "{}") if ann else {}
        ids = sorted(x.get("id") or x.get("item_id") for x in payload.get("items", [])) if payload.get("items") else []
        ok = bool(ann) and (ids == expect if ids else all(self.item_name(e) in body for e in expect) if expect else "ありません" in body)
        self.check("weekly.top_item", ok, f"{d}: 期待 {expect}（{top}個） / 発表「{body}」")
        self.report.setdefault("weekly", []).append({"date": d.isoformat(), "expect": expect, "count": top, "body": body})
        if self.unity:
            self.shot(f"weekly_{d.isoformat()}", f"週1回の発表：今週いちばん買われたアイテム（{d}）")

    def item_name(self, author: str) -> str:
        r = self.q("SELECT spec_json FROM revisions WHERE student_id=? AND kind='item' AND status='approved' ORDER BY id DESC LIMIT 1", author)
        if r:
            try:
                return json.loads(r[0]["spec_json"]).get("yaml", {}).get("name", author)
            except (ValueError, AttributeError):
                pass
        return author

    # ------------------------------------------------------------------ ending + lesson 4
    def ending(self) -> None:
        if self.unity:
            seen = False
            try:
                time.sleep(30); self.shot("ending_roll", "エンディング：エンドロール（MVPのウェーブ・人気アイテム）")
                time.sleep(45); self.shot("ending_gate", "エンディング：光の門をくぐって帰還")
                wait_until(lambda: (self.t.state().get("cinematics") or {}).get("ending_done"), 600, 5, "ending_done")
                seen = True
                self.shot("ending_after", "エンディング後の筐体")
            except TimeoutError:
                pass
            self.check("ending.played", seen, "ending_play → the player reports ending_done")
        st, body = self.cabinet_get("/api/cabinet/ending")
        e = json.loads(body) if st == 200 else {}
        self.report["ending"] = e
        wins = self.q("SELECT * FROM waves WHERE outcome='win' AND published_at IS NOT NULL")
        order = {f"{a}-{i}": (a - 1) * 5 + i for a in range(1, 4) for i in range(1, 6)}
        if wins:
            best = sorted(wins, key=lambda w: (w["temple_hp"], -order.get(w["stage_id"], 0), [-ord(c) for c in w["date"]]))[0]
            self.check("ending.mvp_wave", (e.get("mvp_wave") or {}).get("wave_id") == best["id"],
                       f"MVP wave = closest victory: expected {best['id']} ({best['stage_id']} HP {best['temple_hp']}), got {(e.get('mvp_wave') or {}).get('wave_id')}")
        cnt: dict[str, int] = {}
        for p in self.report["purchases"]:
            if p["ok"]:
                cnt[p["item"]] = cnt.get(p["item"], 0) + 1
        top = sorted(cnt.items(), key=lambda kv: (-kv[1], kv[0]))[:5]
        got = [(x.get("id"), x.get("purchases")) for x in e.get("popular_items", [])]
        self.check("ending.popular_items", [c for _, c in got] == [c for _, c in top] and set(i for i, _ in got) <= set(cnt),
                   f"expected {top}, got {got}")
        self.check("ending.students", len(e.get("students", [])) == 25 and all("commits" in s for s in e.get("students", [])),
                   f"{len(e.get('students', []))} students in the end roll")

    def lesson4(self) -> None:
        self.phase("lesson4", "第4コマ：学びのコマ・感想会（記録・ログを振り返る）／全ウェーブの再現チェック")
        for sid in ("akane", "eita", "oto"):
            st = self.students[sid]
            for pg in ("/records", "/logs", "/waves", "/"):
                try:
                    st.get(pg)
                except HttpError as e:
                    self.check("lesson4.pages", False, f"{sid} {pg} {e.status}")
        # every stored bundle must replay to its stored hash with the core (80 §3) — forever
        cli = self.find_cli()
        bad = 0
        waves = self.q("SELECT id, final_hash FROM waves WHERE final_hash IS NOT NULL")
        for w in waves:
            b = self.run / "state" / "waves" / str(w["id"]) / "bundle.json"
            r = subprocess.run([str(STATE / "toolchains/dotnet/dotnet"), cli, "replay", str(b), "--expect", w["final_hash"]], capture_output=True, text=True)
            bad += r.returncode != 0
        self.check("lesson4.bundles_replay", bad == 0 and len(waves) > 0, f"{len(waves) - bad}/{len(waves)} stored bundles replay to their stored hash")

    def find_cli(self) -> str:
        cands = sorted(REPO_ROOT.glob("tools/Tensei.Cli/bin/Release/net8.0/tensei-cli.dll"))
        if not cands:
            subprocess.run([str(STATE / "toolchains/dotnet/dotnet"), "build", str(REPO_ROOT / "tools/Tensei.Cli"), "-c", "Release", "-v", "q"], check=True,
                           capture_output=True)
            cands = sorted(REPO_ROOT.glob("tools/Tensei.Cli/bin/Release/net8.0/tensei-cli.dll"))
        return str(cands[0])


def content_role(sid: str) -> str:
    """Placement role from the student's content (same rule as StageGen `Rosters.RoleOf`)."""
    d = REPO_ROOT / "content" / "students" / sid / "unit"
    st = yaml.safe_load((d / "unit.yaml").read_text(encoding="utf-8")).get("stats", {})
    lua = (d / "skill.lua").read_text(encoding="utf-8") if (d / "skill.lua").exists() else ""
    if st.get("hp", 0) >= 8 or "me:taunt" in lua:
        return "tank"
    if '"line"' in lua:
        return "line"
    if any(k in lua for k in ("me:heal", "me:shield", "me:hot", "me:buff", "me:cooldown_cut", "hasten_revive")):
        return "support"
    return "dps"


def item_stats(author: str) -> dict:
    f = REPO_ROOT / "content" / "students" / author / "item" / "item.yaml"
    return (yaml.safe_load(f.read_text(encoding="utf-8")) or {}).get("stats", {}) if f.exists() else {}


def item_fit(role: str, st: dict) -> float:
    """How well an item's stat deltas fit a role (same weights as StageGen `ClassModel.Fit`)."""
    hp, atk, rng, spd = (st.get(k, 0) for k in ("hp", "atk", "range", "speed"))
    if role == "tank":
        return 3.0 * hp + 0.5 * atk + 0.5 * rng + 0.5 * spd
    if role == "support":
        return 1.0 * hp + 1.5 * atk + 2.0 * rng + 1.0 * spd
    return 0.3 * hp + 3.0 * atk + 1.0 * rng + 2.5 * spd


def unit_field(bundle: dict, sid: str, path: str):
    u = next((x for x in bundle.get("units", []) if x.get("id") == sid), {})
    for k in path.split("."):
        u = (u or {}).get(k) if isinstance(u, dict) else None
    return u


def parse_shop(page: str) -> list[dict]:
    import re
    out = []
    for sec in page.split('<section class="card">')[1:]:
        m = re.search(r"/items/([a-z][a-z0-9_]*)", sec)
        if not m:
            continue
        pm = re.search(r'<span class="gold">(\d+) G</span>', sec)
        out.append({"author": m.group(1), "price": int(pm.group(1)) if pm else None, "owned": "持っています" in sec})
    return out


def parse_balance(page: str) -> int:
    import re
    m = re.search(r'<h1>ショップ</h1><span class="pill"><span class="gold">(-?\d+)</span> G', page)
    return int(m.group(1)) if m else 0


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--run", required=True)
    ap.add_argument("--scenario", default=str(REPO_ROOT / "tests/e2e/semester.yaml"))
    ap.add_argument("--no-unity", action="store_true")
    ap.add_argument("--max-days", type=int, default=60)
    ap.add_argument("--reuse-repo", action="store_true", help="dev iteration: keep class/tensei-sim from a previous run, skip lesson 2")
    args = ap.parse_args()
    supervise.ensure_supervised("semester-" + Path(args.run).name)   # REQ-0025: nothing the run starts outlives it
    supervise.raise_on_signals()
    try:
        sys.exit(Sim(args).main())
    except KeyboardInterrupt as e:
        log(f"interrupted ({e}); instance stopped")
        sys.exit(130)
