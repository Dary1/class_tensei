"""REQ-0017: the doc path checker finds names of files that do not exist and accepts real/placeholder/exempt ones."""
import importlib.util
from pathlib import Path

HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("check_paths", HERE / "check_paths.py")
cp = importlib.util.module_from_spec(spec)
spec.loader.exec_module(cp)


def run(tmp_path, text):
    f = tmp_path / "doc.md"
    f.write_text(text, encoding="utf-8")
    return [b.split("`")[1] for b in cp.check([f])]


def test_missing_script_is_reported(tmp_path):
    assert run(tmp_path, "Deploy with `tools/deploy/server.sh` and `tools/Tensei.SemesterSim`.") == \
        ["tools/deploy/server.sh", "tools/Tensei.SemesterSim"]


def test_existing_paths_commands_and_line_suffixes_pass(tmp_path):
    assert run(tmp_path, "`tools/test_all.sh --e2e`, `tools/docs/check_paths.py:12`, `docs/design/60-pr-gates.md#6`") == []


def test_placeholders_globs_and_student_relative_paths_pass(tmp_path):
    assert run(tmp_path, "`docs/REQ/<state>/REQ-NNNN-slug.md`, `content/students/*/unit`, `tests/*.lua`, `content/x/{a,b}`") == []


def test_explicit_exemption(tmp_path):
    assert run(tmp_path, "the old `tools/deploy/server.sh` (removed) and `unity/Assets/External~/` (planned)") == []


def test_repo_docs_are_clean():
    assert cp.check(cp.default_files()) == []
