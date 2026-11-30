"""REQ-0017: the red-team step in test_all never reports a skipped or missing probe as a pass."""
import importlib.util
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("full_run", HERE / "full_run.py")
full_run = importlib.util.module_from_spec(spec)
sys.modules["full_run"] = full_run
spec.loader.exec_module(full_run)


def test_all_probes_pass():
    assert full_run.verdict(0, 13, 0, 0, 0) == (0, "")


def test_a_skip_fails_the_step():
    code, why = full_run.verdict(0, 13, 0, 1, 0)
    assert code == 1 and "skipped" in why


def test_skips_allowed_only_when_asked():
    assert full_run.verdict(0, 13, 0, 2, 2)[0] == 0


def test_a_leak_fails_the_step():
    code, why = full_run.verdict(1, 13, 1, 0, 0)
    assert code >= 1 and "leak" in why


def test_missing_probes_fail_the_step():
    code, why = full_run.verdict(0, 3, 0, 0, 0)
    assert code == 1 and "3 of 13" in why


def test_junit_counts(tmp_path):
    f = tmp_path / "s.xml"
    f.write_text('<testsuite name="x" tests="11" failures="0" skipped="8" time="1"></testsuite>')
    assert full_run.junit_counts(f) == (11, 0, 8)
