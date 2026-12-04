"""REQ-0024: tools/py_tests.py discovers every test file, runs it, reports skips with reasons, and fails when a test
file yields no result (a script without a pytest test) or an --elsewhere directory is stale."""
import subprocess
import sys
from pathlib import Path

RUNNER = Path(__file__).resolve().parent / "py_tests.py"


def run(root: Path, *args):
    r = subprocess.run([sys.executable, str(RUNNER), "--root", str(root), *args], capture_output=True, text=True,
                       timeout=300)
    return r.returncode, r.stdout + r.stderr


def tree(root: Path, files: dict) -> Path:
    for name, text in files.items():
        p = root / name
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(text)
    return root


GOOD = {"a/tests/test_one.py": "def test_ok():\n    assert 1\n",
        "b/test_two.py": "import pytest\n\ndef test_ok():\n    pass\n\n"
                         "def test_private():\n    pytest.skip('needs the private repo')\n",
        "c/test_mod_skip.py": "import pytest\npytest.importorskip('no_such_module_xyz')\n\ndef test_x():\n    pass\n",
        "c/helper_test.py": "def test_h():\n    pass\n",
        "c/publish_test.py": "print('a tool, not a test')\n",        # *_test.py without a test: not a test file
        "v/tests/test_v.py": "def test_v():\n    pass\n"}


def test_discovers_runs_and_reports_skips(tmp_path):
    rc, out = run(tree(tmp_path, GOOD), "--elsewhere", "v/tests=vision")
    assert rc == 0, out
    assert "discovered 4 test file(s) in 3 director(ies)" in out and "v/tests: 1 test file(s) run by step vision" in out
    assert "a/tests: 1 / 0 / 0 / 0" in out and "b: 1 / 0 / 1 / 0" in out and "c: 1 / 0 / 1 / 0" in out
    assert "SKIPPED 2 test(s):" in out and "needs the private repo" in out and "no_such_module_xyz" in out
    assert "ok: 3 passed, 0 failed, 2 skipped" in out


def test_a_file_without_a_result_fails(tmp_path):
    tree(tmp_path, {**GOOD, "d/tests/test_script.py": "import sys\nif __name__ == '__main__':\n    sys.exit(0)\n"})
    rc, out = run(tmp_path, "--elsewhere", "v/tests=vision")
    assert rc == 1 and "FAIL d/tests/test_script.py: no test result" in out


def test_failures_and_stale_exceptions_fail(tmp_path):
    rc, out = run(tree(tmp_path, {**GOOD, "b/test_bad.py": "def test_no():\n    assert 0\n"}), "--elsewhere", "v/tests")
    assert rc == 1 and "b: 1 / 1 / 1 / 0" in out
    rc, out = run(tree(tmp_path / "x", GOOD), "--elsewhere", "gone/tests=old")
    assert rc == 1 and "--elsewhere gone/tests: no test file there (stale exception)" in out


def test_git_checkout_untracked_and_ignored(tmp_path):
    tree(tmp_path, {**GOOD, "build/test_generated.py": "def test_g():\n    assert 0\n", ".gitignore": "build/\n"})
    subprocess.run(["git", "init", "-q", str(tmp_path)], check=True)
    rc, out = run(tmp_path, "--list")                  # untracked files count; ignored ones do not
    assert rc == 0 and "discovered 5 test file(s)" in out and "test_generated" not in out
