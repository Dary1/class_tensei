"""Regression (REQ-0016): a student login that fails must FAIL the probe, not skip it.
Before, `_student_login` raised `Skip`, so a broken login silently turned four secrecy probes into skips."""
import importlib.util
import pathlib
import sys

HERE = pathlib.Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
spec = importlib.util.spec_from_file_location("redteam", HERE / "redteam.py")
rt = importlib.util.module_from_spec(spec)
sys.modules["redteam"] = rt  # dataclasses resolve the module by name
spec.loader.exec_module(rt)


class FakeHttp:
    def req(self, path, body=None, headers=None):
        if path == "/login":
            return 200, b'<input name="__RequestVerificationToken" value="x">', {}
        return 200, b"<html>login page again</html>", {}  # no /logout link: login failed


def test_failed_login_is_a_failed_probe(tmp_path):
    codes = tmp_path / "codes.tsv"
    codes.write_text("akane\tアカネ\tWRONG-CODE\n", encoding="utf-8")
    s = rt.Suite()
    r = s.run("student_web_crawl", lambda r: rt._student_login(FakeHttp(), str(codes)))
    assert r.status == "fail", (r.status, r.detail)
    assert "login failed" in r.detail


def test_missing_codes_file_content_is_still_a_skip(tmp_path):
    codes = tmp_path / "codes.tsv"
    codes.write_text("# header only\n", encoding="utf-8")
    s = rt.Suite()
    r = s.run("student_web_crawl", lambda r: rt._student_login(FakeHttp(), str(codes)))
    assert r.status == "skip"
