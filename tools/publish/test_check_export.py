"""REQ-0017: the pre-publication check fails on e-mail addresses, secret-like strings, secret values and old history."""
import importlib.util
import subprocess
from pathlib import Path

HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("check_export", HERE / "check_export.py")
ce = importlib.util.module_from_spec(spec)
spec.loader.exec_module(ce)
REPO = HERE.parents[1]
AT = "@"   # test values are assembled at run time so this file itself passes the export check


def export(tmp_path, files: dict) -> Path:
    d = tmp_path / "export"
    for name, text in files.items():
        (d / name).parent.mkdir(parents=True, exist_ok=True)
        (d / name).write_text(text, encoding="utf-8")
    return d


def git_commit(d: Path, email: str, msg: str = "x") -> None:
    subprocess.run(["git", "-C", str(d), "init", "-q", "-b", "main"], check=True)
    subprocess.run(["git", "-C", str(d), "add", "-A"], check=True)
    subprocess.run(["git", "-C", str(d), "-c", "user.name=a", "-c", f"user.email={email}", "commit", "-q",
                    "--allow-empty", "-m", msg], check=True)


def test_clean_export_passes(tmp_path):
    d = export(tmp_path, {"README.md": "teacher@class.invalid noreply@anthropic.com a@example.com", "x.py": "token = read()"})
    assert ce.main([str(d)]) == 0


def test_personal_address_fails(tmp_path, capsys):
    d = export(tmp_path, {"tools/make.sh": "git -c user.email=someone" + AT + "gmail.com commit"})
    assert ce.main([str(d)]) == 1
    out = capsys.readouterr().out
    assert "tools/make.sh:1: e-mail address" in out and "gmail" not in out     # the value is never printed


def test_secret_like_strings_fail(tmp_path):
    for text in ("-----BEGIN OPENSSH " + "PRIVATE KEY-----", "key: sk-" + "ant-api03-" + "A" * 40,
                 "pass" + 'word = "hunter2hunter2"', "Authorization: Bear" + "er " + "x" * 40):
        d = export(tmp_path / str(abs(hash(text))), {"f.txt": text})
        assert ce.main([str(d)]) == 1, text


def test_exact_secret_values_fail(tmp_path):
    sec = tmp_path / "sec"; sec.mkdir()
    (sec / "teacher_admin_password").write_text("plain-words-only-42\n")
    d = export(tmp_path, {"notes.md": "the password is plain-words-only-42"})
    assert ce.main([str(d), "--secrets-dir", str(sec)]) == 1


def test_history_must_be_one_fresh_commit_with_a_neutral_identity(tmp_path):
    d = export(tmp_path, {"a.md": "x"})
    git_commit(d, "publisher@class-tensei.invalid")
    assert ce.main([str(d)]) == 0
    git_commit(d, "publisher@class-tensei.invalid", "second")
    assert ce.main([str(d)]) == 1                       # more than one commit = not a fresh history
    d2 = export(tmp_path / "b", {"a.md": "x"})
    git_commit(d2, "maintainer" + AT + "gmail.com")
    assert ce.main([str(d2)]) == 1                      # personal address in commit metadata


def test_forbid_pattern(tmp_path):
    d = export(tmp_path, {"a.md": "see https://dev.work-host.jp"})
    assert ce.main([str(d), "--forbid", r"work-host\.jp"]) == 1


def test_class_visible_tree_has_no_personal_address():
    """The tracked files of this repo (what the class sees on Forgejo) carry no personal e-mail address."""
    files = subprocess.run(["git", "-C", str(REPO), "ls-files"], capture_output=True, text=True, check=True).stdout.split("\n")
    bad = []
    for f in files:
        p = REPO / f
        if not f or not p.is_file() or p.stat().st_size > ce.MAX_BYTES:
            continue
        text = p.read_bytes().decode("utf-8", "replace")
        for m in (ce.EMAIL.finditer(text) if "@" in text else ()):
            if not ce.email_ok(m.group(0), set()):
                bad.append(f)
    assert bad == []
