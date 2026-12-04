#!/usr/bin/env python3
"""library-change-e2e (REQ-0015, spec 4.1 / 4.5 「得意な生徒は、ライブラリへの機能追加もプルリクエストで提案できる」).

On the simulation instance (own ports, own DB, own Forgejo sandbox repo — never the dev instance, never class/tensei):

  day 1   old server + Unity player built BEFORE the change → the cabinet verifies the wave itself (hash ok)
  PRs     negative: core path touched → gate/ownership fails; determinism broken → gate/build fails (TENSEI001–003);
          moka's library PR (effect spark_chain + xUnit tests incl. a Lua skill using it): without the teacher label
          gate/tests stays pending (no PR code runs), a label added by the student does not count, the teacher's
          `library-run` runs it → all gates green → teacher merges; then moka's content PR (skill.lua uses the effect +
          her Lua test) → gates green → merged
  deploy  the server is rebuilt from the sandbox main (new library_hash); moka's skill runs in the test-wave environment
  day 2   the old player detects the library_hash mismatch → server-made fallback frames; outcome = server's (replayed)
  build   the Unity player is rebuilt from the sandbox main on the Windows editor (separate stage:
          tools/semester/library_change_build.sh, it writes <run>/new_build) and deployed to the instance
  day 3   the rebuilt player verifies the wave itself again, library_hash equal to the server's

  library_change.py --run DIR [--build-timeout 14400]
Writes <run>/report.json and <run>/shots/*.jpg; library_change_e2e.sh publishes the suite.
"""
from __future__ import annotations

import argparse
import datetime as dt
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
import traceback
from pathlib import Path

os.environ.setdefault("SIM_REPO", "class/tensei-lce")   # own sandbox repo (the semester run keeps class/tensei-sim)
HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import semester as S  # noqa: E402
from semester import CONTEXTS, ORG_REPO, REPO_ROOT, STATE, fj, log, wait_until  # noqa: E402

FX = REPO_ROOT / "tests" / "fixtures" / "library_change"
AUTHOR = "moka"
DOTNET = str(STATE / "toolchains/dotnet/dotnet")

# moka's content PR: her skill now uses the new effect (a second PR: a PR is exactly one kind, 60-pr-gates §2)
SKILL_EDITS = [
    ("content/students/moka/unit/unit.yaml", "    power:    { type: power, value: 120 }\n",
     "    power:    { type: power, value: 120 }\n    reach:    { type: cells, value: 2 }\n"),
    ("content/students/moka/unit/skill.lua", "me:damage(me:area(\"circle\", { at = spot, radius = P.radius }), { power = P.power })",
     "me:spark_chain(me:area(\"circle\", { at = spot, radius = P.radius }), { power = P.power, reach = P.reach })"),
    ("content/students/moka/unit/skill.lua", "-- まず遅くして、少したってから同じ場所にダメージ",
     "-- まず遅くして、少したってから同じ場所に連鎖スパーク（となりの敵にも飛び移る）"),
    ("content/students/moka/unit/card.md", "{{P.delay}}秒後に同じ場所へ攻撃力の{{P.power}}%の{{effect.damage}}。",
     "{{P.delay}}秒後に同じ場所へ攻撃力の{{P.power}}%の{{effect.spark_chain}}（{{P.reach}}マス以内の別の敵にも半分が飛び移る）。"),
]
SKILL_TEST = """-- モカのテスト：連鎖スパークがとなりの敵にも飛び移る
function test_spark_jumps_to_the_neighbour()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5 }
  local a = W:enemy{ type = "dummy", x = 6, y = 5 }
  local b = W:enemy{ type = "dummy", x = 8, y = 5 }
  W:cast(me)
  W:run(1.5)
  expect.lt(a.hp, a.max_hp)
  expect.lt(b.hp, b.max_hp)
  expect.no_error(W)
end
"""


class LibraryE2E(S.Sim):
    def __init__(self, a):
        a.scenario, a.no_unity, a.max_days, a.reuse_repo = str(REPO_ROOT / "tests/e2e/semester.yaml"), False, 3, False
        super().__init__(a)
        self.a = a
        self.sc["injections"] = {2: {"library_mismatch": True}}   # expected fallback on day 2 (semester.after_wave)
        self.sc["shots_scan_days"], self.sc["shots_wave_days"], self.sc["shots_result_days"] = [], [1, 2, 3], [1, 2, 3]
        self.report.update({"suite": "library-change-e2e", "repo": ORG_REPO, "lce": {}})

    # ------------------------------------------------------------------ sandbox repo = class main at the start of term
    def setup_forgejo(self) -> None:
        import provision
        admin = fj.admin()
        self.fj = admin
        self.creds = json.loads(fj.read_secret("forgejo_students.json"))
        if admin.exists(f"/repos/{ORG_REPO}"):
            admin.delete(f"/repos/{ORG_REPO}")
        team_ids = provision.ensure_org_and_teams(admin)
        provision.ensure_repo(admin, ORG_REPO.split("/")[1], team_ids)
        self.work = Path(tempfile.mkdtemp(prefix="ct-lce-"))
        self.src_students = REPO_ROOT / "content" / "students"
        tg = self.git_as("teacher", fj.read_secret("forgejo_admin_token"), self.work / "teacher")
        subprocess.run(["git", "clone", "-q", str(REPO_ROOT), str(self.work / "teacher")], check=True)
        tg("config", "user.name", "teacher")
        tg("config", "user.email", "teacher@class.invalid")
        mc = self.work / "teacher" / ".forgejo" / "workflows" / "main-ci.yml"
        if mc.exists():
            mc.unlink()   # the sandbox repo runs the PR gates only (as the semester run)
        tg("commit", "-qam", "library-change-e2e: class repo with the fixture class merged (term running)")
        tg("push", "-q", f"{fj.FORGEJO_URL}/{ORG_REPO}.git", "HEAD:refs/heads/main")
        provision.protect(admin, ORG_REPO.split("/")[1], [s["id"] for s in self.roster], provision.GATE_CONTEXTS)
        self.check("setup.forgejo", True, f"{ORG_REPO} recreated from class main {self.sh('git', '-C', str(REPO_ROOT), 'rev-parse', '--short', 'HEAD').stdout.strip()}, branch protection with 5 gates")

    # ------------------------------------------------------------------ helpers
    def lce(self, key: str, val) -> None:
        self.report["lce"][key] = val
        self.save()

    def statuses(self, sha: str) -> dict:
        st = self.fj.get(f"/repos/{ORG_REPO}/commits/{sha}/status")
        return {s["context"]: s["status"] for s in st.get("statuses") or []}

    def status_desc(self, sha: str, ctx: str) -> str:
        st = self.fj.get(f"/repos/{ORG_REPO}/commits/{sha}/status")
        return next((s.get("description") or "" for s in st.get("statuses") or [] if s["context"] == ctx), "")

    def wait_for(self, sha: str, pred, timeout: int = 1800, what: str = "") -> dict:
        t0 = time.time()
        while time.time() - t0 < timeout:
            by = self.statuses(sha)
            if pred(by):
                return by
            time.sleep(6)
        raise TimeoutError(f"gates for {sha[:10]}: {what} ({self.statuses(sha)})")

    def comments(self, pr: int) -> str:
        return "\n".join(c.get("body") or "" for c in self.fj.get(f"/repos/{ORG_REPO}/issues/{pr}/comments"))

    def student_pr(self, branch: str, title: str, body: str, change) -> dict:
        sid = AUTHOR
        d = self.work / ("pr-" + branch.replace("/", "-"))
        self.git_as(sid, self.creds[sid], d.parent)("clone", "-q", f"{fj.FORGEJO_URL}/{ORG_REPO}.git", str(d))
        g = self.git_as(sid, self.creds[sid], d)
        g("checkout", "-q", "-b", branch)
        g("config", "user.name", sid)
        g("config", "user.email", f"{sid}@students.invalid")
        change(d)
        g("add", "-A")
        g("commit", "-qm", f"{sid}: {title}")
        g("push", "-q", f"{fj.FORGEJO_URL}/{ORG_REPO}.git", f"HEAD:refs/heads/{branch}")
        cl = fj.Client(basic=(sid, self.creds[sid]))
        p = self.retry(lambda: cl.post(f"/repos/{ORG_REPO}/pulls", {"head": branch, "base": "main", "title": title, "body": body}))
        head = g("rev-parse", "HEAD").stdout.strip()
        files = g("diff", "--name-only", "origin/main", "HEAD").stdout.split()
        log(f"PR #{p['number']} {branch} {head[:10]} ({len(files)} files)")
        return {"number": p["number"], "head": head, "branch": branch, "files": files, "client": cl}

    def label_id(self, name: str) -> int:
        return next(lb["id"] for lb in self.fj.get(f"/repos/{ORG_REPO}/labels") if lb["name"] == name)

    def close_pr(self, pr: dict) -> None:
        self.fj.patch(f"/repos/{ORG_REPO}/pulls/{pr['number']}", {"state": "closed"})

    def bundle(self, wave_id: int) -> dict:
        return json.loads((self.run / "state" / "waves" / str(wave_id) / "bundle.json").read_text())

    # ------------------------------------------------------------------ PRs
    def negative_prs(self) -> None:
        self.phase("negative", "失敗するはずのPR：コアに触れるPR（所有ルール）と決定性を壊すPR（TENSEI001〜003）")
        run_tag = self.run.name

        def core_touch(d: Path):
            shutil.copytree(FX / "moka_library", d, dirs_exist_ok=True)
            f = d / "core/Tensei.Core/Sim/SimWorld.cs"
            f.write_text(f.read_text(encoding="utf-8") + "// moka: ちょっとだけコアも直したい\n", encoding="utf-8")
        core = self.student_pr(f"{AUTHOR}/core-touch-{run_tag}", "コアも少し変えたい", "連鎖スパークのためにコアも変えました。", core_touch)
        bad = self.student_pr(f"{AUTHOR}/lucky-{run_tag}", "ラッキーヒットの効果", "ときどき大きなダメージが出る効果です。",
                              lambda d: shutil.copytree(FX / "bad_determinism", d, dirs_exist_ok=True))
        st = self.wait_for(core["head"], lambda b: b.get("gate/ownership") not in (None, "pending"), 1500, "ownership")
        com = self.comments(core["number"])
        self.check("negative.core_path_rejected", st.get("gate/ownership") == "failure" and "core/Tensei.Core/Sim/SimWorld.cs" in com,
                   f"PR #{core['number']} touches core/Tensei.Core: ownership={st.get('gate/ownership')}, comment names the file: {'core/Tensei.Core/Sim/SimWorld.cs' in com}")
        self.check("negative.core_path_no_tests_run", st.get("gate/tests") != "success", f"gate/tests={st.get('gate/tests')}")
        st = self.wait_for(bad["head"], lambda b: b.get("gate/build") not in (None, "pending"), 1500, "build")
        com = self.comments(bad["number"])
        codes = [c for c in ("TENSEI001", "TENSEI002", "TENSEI003") if c in com]
        self.check("negative.determinism_rejected", st.get("gate/build") == "failure" and len(codes) == 3,
                   f"PR #{bad['number']} float/Random/DateTime/static: build={st.get('gate/build')}, analyzer codes in the comment {codes}")
        self.check("negative.determinism_ownership_ok", st.get("gate/ownership") == "success", "a correct library PR kind (only the analyzer rejects it)")
        self.lce("negative", {"core_touch": {"pr": core["number"], "statuses": self.statuses(core["head"])},
                              "determinism": {"pr": bad["number"], "statuses": self.statuses(bad["head"]), "codes": codes}})
        for pr in (core, bad):
            try:
                self.close_pr(pr)
            except Exception as e:  # noqa: BLE001
                log(f"close PR #{pr['number']}: {e}")

    def library_pr(self) -> None:
        self.phase("library_pr", "モカがライブラリ拡張のPR（効果「連鎖スパーク」＋テスト）→ 講師のラベル → ゲート → マージ")
        pr = self.student_pr(f"{AUTHOR}/spark-chain-{self.run.name}", "新しい効果「連鎖スパーク」",
                             "となりの敵にも飛び移るダメージの効果を作りました。テストも書きました。",
                             lambda d: shutil.copytree(FX / "moka_library", d, dirs_exist_ok=True))
        self.check("library.pr_paths", sorted(pr["files"]) == ["core/Tensei.Library/Extensions/moka/SparkChain.cs",
                                                                "core/tests~/Tensei.Library.Tests/Extensions/moka/SparkChainTests.cs"],
                   " ".join(pr["files"]))
        others = ("gate/ownership", "gate/build", "gate/card", "gate/ai-review")
        st = self.wait_for(pr["head"], lambda b: all(b.get(c) not in (None, "pending") for c in others), 1800, "gates 0-3")
        time.sleep(20)   # the report step finishes after the statuses
        st = self.statuses(pr["head"])
        desc = self.status_desc(pr["head"], "gate/tests")
        self.check("library.gates_before_label", all(st.get(c) == "success" for c in others), json.dumps(st))
        self.check("library.no_label_no_run", st.get("gate/tests") == "pending" and "library-run" in desc,
                   f"without the teacher label gate/tests={st.get('gate/tests')} 「{desc}」 — the PR's C# tests were not executed")
        labels = {lb["name"] for lb in self.fj.get(f"/repos/{ORG_REPO}/issues/{pr['number']}/labels")}
        self.check("library.auto_label", True, f"labels now: {sorted(labels)}")
        # the student labels her own PR: does not count (only labels added by the teacher are trusted)
        lid = self.label_id("library-run")
        try:
            pr["client"].post(f"/repos/{ORG_REPO}/issues/{pr['number']}/labels", {"labels": [lid]})
            time.sleep(150)   # the labeled event re-runs the job
            self.wait_for(pr["head"], lambda b: all(b.get(c) not in (None, "pending") for c in others), 1500, "rerun")
            time.sleep(20)
            st2 = self.statuses(pr["head"])
            self.check("library.student_label_ignored", st2.get("gate/tests") == "pending", f"label by the student → gate/tests={st2.get('gate/tests')}")
            self.fj.delete(f"/repos/{ORG_REPO}/issues/{pr['number']}/labels/{lid}")
        except fj.ApiError as e:
            self.check("library.student_label_ignored", True, f"the student cannot label: {e}")
        # the teacher reads the PR, then labels it
        self.fj.post(f"/repos/{ORG_REPO}/issues/{pr['number']}/labels", {"labels": [lid]})
        t0 = time.time()
        st = self.wait_for(pr["head"], lambda b: b.get("gate/tests") not in (None, "pending"), 2400, "gate/tests after the label")
        com = self.comments(pr["number"])
        self.check("library.tests_after_label", st.get("gate/tests") == "success",
                   f"teacher label library-run → gate/tests={st.get('gate/tests')} after {int(time.time() - t0)} s")
        self.check("library.all_gates_green", all(st.get(c) == "success" for c in CONTEXTS), json.dumps(st))
        self.retry(lambda: self.fj.post(f"/repos/{ORG_REPO}/pulls/{pr['number']}/merge", {"Do": "rebase"}), tries=6, wait=5)
        merged = self.fj.get(f"/repos/{ORG_REPO}/pulls/{pr['number']}").get("merged")
        self.check("library.teacher_merged", bool(merged), f"PR #{pr['number']} merged by the teacher (rebase)")
        self.lce("library_pr", {"pr": pr["number"], "head": pr["head"], "statuses": st, "files": pr["files"],
                                "comment_has_tests": "テスト" in com})

    def teacher_handout(self) -> None:
        """After a library merge the teacher regenerates 「効果の一覧」 (teacher-owned docs/, 20-lua-api §11) and pushes it."""
        d = self.work / "handout"
        tg = self.git_as("teacher", fj.read_secret("forgejo_admin_token"), d.parent)
        tg("clone", "-q", f"{fj.FORGEJO_URL}/{ORG_REPO}.git", str(d))
        g = self.git_as("teacher", fj.read_secret("forgejo_admin_token"), d)
        g("config", "user.name", "teacher")
        g("config", "user.email", "teacher@class.invalid")
        self.sh(DOTNET, "build", str(d / "tools/Tensei.Cli"), "-c", "Release", "-v", "q", "--nologo")
        cli = str(next((d / "tools/Tensei.Cli/bin/Release/net8.0").glob("tensei-cli.dll")))
        self.sh(DOTNET, cli, "catalogue", "--lang", "ja", "--out", str(d / "docs/guides/effects-ja.md"))
        md = (d / "docs/guides/effects-ja.md").read_text(encoding="utf-8")
        g("commit", "-qam", "docs: 効果の一覧を作り直した（モカの連鎖スパーク）")
        r = g("push", "-q", f"{fj.FORGEJO_URL}/{ORG_REPO}.git", "HEAD:refs/heads/main", check=False)
        self.check("library.handout_regenerated", r.returncode == 0 and "`spark_chain`" in md and "連鎖スパーク" in md,
                   f"teacher push of docs/guides/effects-ja.md rc={r.returncode} {(r.stderr or '')[-200:]}")
        shutil.rmtree(d / "tools/Tensei.Cli/bin", ignore_errors=True)

    def skill_pr(self) -> None:
        self.phase("skill_pr", "モカのスキル（Lua）が新しい効果を使うPR（コンテンツ）→ ゲート → マージ")

        def change(d: Path):
            for f, old, new in SKILL_EDITS:
                p = d / f
                t = p.read_text(encoding="utf-8")
                assert old in t, f"edit target missing in {f}"
                p.write_text(t.replace(old, new, 1), encoding="utf-8")
            (d / "content/students/moka/tests/test_spark.lua").write_text(SKILL_TEST, encoding="utf-8")
        pr = self.student_pr(f"{AUTHOR}/spark-skill-{self.run.name}", "スキルで連鎖スパークを使う",
                             "時間差わなの2発目を連鎖スパークにしました。テストも追加しました。", change)
        st = self.wait_gates(pr["head"])
        self.check("skill.gates_green", all(st.get(c) == "success" for c in CONTEXTS), json.dumps(st))
        self.retry(lambda: self.fj.post(f"/repos/{ORG_REPO}/pulls/{pr['number']}/merge", {"Do": "rebase"}), tries=6, wait=5)
        self.check("skill.teacher_merged", bool(self.fj.get(f"/repos/{ORG_REPO}/pulls/{pr['number']}").get("merged")), f"PR #{pr['number']}")
        self.lce("skill_pr", {"pr": pr["number"], "statuses": st})

    # ------------------------------------------------------------------ deploy (60-pr-gates §6)
    def deploy(self) -> None:
        self.phase("deploy", "サーバーをサンドボックスの main から作り直して再起動（ライブラリのハッシュが変わる）")
        d = self.work / "deploy"
        self.git_as("teacher", fj.read_secret("forgejo_admin_token"), d.parent)("clone", "-q", f"{fj.FORGEJO_URL}/{ORG_REPO}.git", str(d))
        self.main_sha = self.sh("git", "-C", str(d), "rev-parse", "HEAD").stdout.strip()
        self.check("deploy.has_extension", (d / "core/Tensei.Library/Extensions/moka/SparkChain.cs").exists(), self.main_sha[:10])
        keep = self.fake_now
        self.instance("stop-server")
        self.sh("bash", str(d / "tools/semester/instance.sh"), "publish", str(self.run), env={"CONTENT_REPO": f"{fj.FORGEJO_URL}/{ORG_REPO}.git"})
        self.instance("start-server")
        self.t.login()
        self.set_clock(keep)
        wait_until(lambda: self.t.state().get("cabinet"), 120, 2, "Unity reconnect after the server restart")
        ing = self.t.ingest()
        subm = self.q("SELECT status FROM revisions WHERE student_id=? AND kind='unit' ORDER BY id DESC LIMIT 1", AUTHOR)
        self.check("deploy.skill_ingested", bool(subm) and subm[0]["status"] == "submitted",
                   f"moka's new skill revision: {subm[0]['status'] if subm else None} (waits for class approval, spec 2.3)")
        # a bare mirror of the sandbox main for the Windows build stage (Forgejo is localhost-only)
        mirror = self.run / "sandbox.git"
        shutil.rmtree(mirror, ignore_errors=True)
        self.sh("git", "clone", "-q", "--bare", str(d), str(mirror))
        self.lce("deploy", {"main_sha": self.main_sha, "ingest": {k: (len(v) if isinstance(v, list) else v) for k, v in ing.items()}})
        # the deployed CLI (new library) for replays
        self.sh(DOTNET, "build", str(d / "tools/Tensei.Cli"), "-c", "Release", "-v", "q", "--nologo")
        self.cli_new = str(next((d / "tools/Tensei.Cli/bin/Release/net8.0").glob("tensei-cli.dll")))

    def test_env(self) -> None:
        """moka tries her merged skill in the test-wave environment (spec 4.3) on the new server: tests + a test wave."""
        st = self.students[AUTHOR]
        st.page_af("/test")
        out = {}
        for kind in ("tests", "wave"):
            body = {"kind": kind, "source": "main", "map": "test_open", "wave": "grunts_10", "me": {"x": 5, "y": 5, "facing": 0},
                    "items": [], "allies": []}
            code, r = st.post_json("/api/test/runs", body, ok=(200, 400, 409), af=True)
            if not r.get("ok"):
                self.check(f"testenv.{kind}", False, f"{code} {r}")
                continue
            rid = r["id"]
            res = wait_until(lambda: (lambda x: x if x.get("status") in ("done", "error") else None)(st.get_json(f"/api/test/runs/{rid}")),
                             300, 2, f"test run {rid}")
            detail = ""
            if kind == "tests":
                tj = next(iter((self.run / "state").rglob(f"{rid}/tests.json")), None)
                rep = json.loads(tj.read_text()) if tj else {}
                detail = json.dumps(rep, ensure_ascii=False)[:400]
                ok = res.get("status") == "done" and "test_spark_jumps_to_the_neighbour" in detail and '"failed": 0' in detail.replace('"failed":0', '"failed": 0')
            else:
                ok = res.get("status") == "done"
            self.check(f"testenv.{kind}", ok, f"run {rid} {res.get('status')} {res.get('error') or ''} {detail}")
            out[kind] = {"id": rid, "status": res.get("status"), "detail": detail}
        self.lce("test_env", out)

    def replay(self, wave_id: int, cli: str) -> tuple[bool, str]:
        w = self.q("SELECT final_hash, outcome FROM waves WHERE id=?", wave_id)[0]
        b = self.run / "state" / "waves" / str(wave_id) / "bundle.json"
        r = subprocess.run([DOTNET, cli, "replay", str(b), "--expect", w["final_hash"]], capture_output=True, text=True)
        return r.returncode == 0, (r.stdout + r.stderr).strip()[-200:]

    # ------------------------------------------------------------------ Unity rebuild (Windows stage)
    def wait_new_build(self) -> str:
        req = {"run": str(self.run), "mirror": str(self.run / "sandbox.git"), "sha": self.main_sha}
        (self.run / "build_request.json").write_text(json.dumps(req))
        self.phase("unity_build", f"Unityプレイヤーを新しいライブラリで作り直す（Windows の段階、main {self.main_sha[:10]}）")
        flag = self.run / "new_build"
        t0 = time.time()
        while not flag.exists():
            if time.time() - t0 > self.a.build_timeout:
                raise TimeoutError("no new Unity build (run tools/semester/library_change_build.sh on the Windows machine)")
            time.sleep(20)
        path = flag.read_text().strip()
        self.check("build.player_from_main", Path(path, "Tensei.x86_64").exists() and self.main_sha[:10] in Path(path).name, path)
        return path

    # ------------------------------------------------------------------ the run
    def main(self) -> int:
        self.placed_mode: dict[str, str] = {}   # as Sim.main
        self.forcing = False
        try:
            self.setup()
            ing = self.t.ingest()
            self.check("setup.ingest", int(ing.get("Added") or ing.get("added") or 0) >= 50,
                       json.dumps({k: (len(v) if isinstance(v, list) else v) for k, v in ing.items()}, ensure_ascii=False)[:200])
            days = self.school_days()
            d1 = next(days)
            self.set_clock(dt.datetime.fromisoformat(f"{d1.isoformat()}T09:00:00+09:00"))
            self.phase("lesson3", "発表会（承認と仮の値）→ ゲーム開始 → 1日目のウェーブ（変更前のサーバーと変更前のプレイヤー）")
            self.run_session("presentation", self.sc["lesson3"])
            self.t.game("start")
            try:
                wait_until(lambda: (self.t.state().get("cinematics") or {}).get("opening_done"), 600, 5, "opening_done")
            except TimeoutError:
                self.check("lesson3.opening_done", False, "opening did not finish")
            day1 = self.run_day(d1, 1, at="10:40:00", now_wave=True)
            b1 = self.bundle(day1["wave_id"])
            self.lce("day1", {k: day1.get(k) for k in ("wave_id", "outcome", "unity_hash_ok", "fallback_used", "final_hash")} | {"library_hash": b1["library_hash"]})
            self.check("day1.own_simulation", day1.get("unity_hash_ok") == 1 and not day1.get("fallback_used"),
                       f"wave {day1['wave_id']} library_hash {b1['library_hash']}: the cabinet verified it itself")

            self.negative_prs()
            self.library_pr()
            self.teacher_handout()
            self.skill_pr()
            self.deploy()
            self.test_env()

            d2 = next(days)
            self.phase("day2", "2日目：サーバーは新しいライブラリ、プレイヤーは古いまま → ハッシュ不一致 → サーバーの代替フレームで表示")
            self.set_clock(dt.datetime.fromisoformat(f"{d2.isoformat()}T08:30:00+09:00"))
            day2 = self.run_day(d2, 2)
            b2 = self.bundle(day2["wave_id"])
            self.check("day2.library_hash_changed", b2["library_hash"] != b1["library_hash"], f"{b1['library_hash']} → {b2['library_hash']}")
            self.check("day2.fallback_frames", day2.get("fallback_used") == 1 and day2.get("unity_hash_ok") != 1,
                       f"wave {day2['wave_id']}: fallback_used {day2.get('fallback_used')} unity_hash_ok {day2.get('unity_hash_ok')}")
            slog = (self.run / "logs" / "server.log").read_text(errors="replace")
            mm = f"wave {day2['wave_id']} fallback frames: library_hash {b2['library_hash']}"
            self.check("day2.cabinet_reported_mismatch", mm in slog, f"cabinet log line 「{mm} != …」 in the server log: {mm in slog}")
            ok, out = self.replay(day2["wave_id"], self.cli_new)
            self.check("day2.result_correct", ok, f"wave {day2['wave_id']} {day2.get('outcome')}: replay with the new library → stored final hash ({out})")
            ok1, out1 = self.replay(day1["wave_id"], self.cli_new)
            self.check("day1.replays_with_new_library", ok1, f"wave {day1['wave_id']} (old library hash) still replays: {out1}")
            self.lce("day2", {k: day2.get(k) for k in ("wave_id", "outcome", "unity_hash_ok", "fallback_used", "final_hash")} | {"library_hash": b2["library_hash"]})

            new_build = self.wait_new_build()
            self.instance("stop-unity")
            self.build = new_build
            self.report["unity_build_after"] = Path(new_build).name
            self.instance("start-unity")
            wait_until(lambda: self.t.state().get("cabinet"), 180, 2, "rebuilt Unity player connected")
            self.check("build.deployed", True, f"instance player → {Path(new_build).name}")

            d3 = next(days)
            self.phase("day3", "3日目：作り直したプレイヤーが自分でウェーブを検証（ハッシュ一致）")
            self.set_clock(dt.datetime.fromisoformat(f"{d3.isoformat()}T08:30:00+09:00"))
            day3 = self.run_day(d3, 3)
            b3 = self.bundle(day3["wave_id"])
            self.check("day3.own_simulation", day3.get("unity_hash_ok") == 1 and not day3.get("fallback_used") and b3["library_hash"] == b2["library_hash"],
                       f"wave {day3['wave_id']} library_hash {b3['library_hash']}: unity_hash_ok {day3.get('unity_hash_ok')} fallback {day3.get('fallback_used')}")
            ok3, out3 = self.replay(day3["wave_id"], self.cli_new)
            self.check("day3.result_correct", ok3, out3)
            self.lce("day3", {k: day3.get(k) for k in ("wave_id", "outcome", "unity_hash_ok", "fallback_used", "final_hash")} | {"library_hash": b3["library_hash"]})
        except Exception as e:  # noqa: BLE001
            self.check("lce.exception", False, f"{type(e).__name__}: {e}")
            self.report["traceback"] = traceback.format_exc()
        finally:
            self.report["finished"] = time.strftime("%Y-%m-%dT%H:%M:%S%z")
            self.report["stats"] = self.stats
            self.save()
            r = self.sh(*self.inst, "stop", str(self.run), check=False)   # REQ-0025: verifies that nothing is left
            self.report["teardown"] = {"rc": r.returncode, "out": (r.stdout + r.stderr)[-800:]}
            self.check("teardown.nothing_left", r.returncode == 0, (r.stdout + r.stderr).strip()[-400:])
            self.report["stats"] = self.stats
            self.save()
            if getattr(self, "work", None):
                shutil.rmtree(self.work, ignore_errors=True)   # /tmp is a shared 12 GB tmpfs
        return 0 if self.stats["fail"] == 0 else 1


if __name__ == "__main__":
    ap = argparse.ArgumentParser()
    ap.add_argument("--run", required=True)
    ap.add_argument("--build-timeout", type=int, default=4 * 3600)
    args = ap.parse_args()
    S.supervise.ensure_supervised("lce-" + Path(args.run).name)   # REQ-0025: nothing the run starts outlives it
    S.supervise.raise_on_signals()
    try:
        sys.exit(LibraryE2E(args).main())
    except KeyboardInterrupt as e:
        log(f"interrupted ({e}); instance stopped")
        sys.exit(130)
