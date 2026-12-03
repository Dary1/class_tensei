"""REQ-0021: the history-aware leak check fires on a hidden value that a later commit removed again, on secret values
in blobs and commit messages, on private-repo paths and identical files — and only on commits not yet on Forgejo
when given `--not`. Values are synthetic; they are never printed."""
import os
import subprocess
import sys
from pathlib import Path

import pytest

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
pytest.importorskip("yaml")
import check_history_leak as chl  # noqa: E402

SEED = "".join(["31", "41", "59", "26"])
TABLE = [3, 5, 8, 12, 17, 23, 30, 38, 47, 57]


def git(d, *a):
    env = dict(os.environ, GIT_AUTHOR_NAME="t", GIT_AUTHOR_EMAIL="t@example.com", GIT_COMMITTER_NAME="t",
               GIT_COMMITTER_EMAIL="t@example.com")
    return subprocess.run(["git", "-C", str(d), *a], capture_output=True, text=True, check=True, env=env).stdout.strip()


def commit(d, files: dict, msg="x", remove=()):
    for name, text in files.items():
        (d / name).parent.mkdir(parents=True, exist_ok=True)
        (d / name).write_text(text)
    for name in remove:
        (d / name).unlink()
    git(d, "add", "-A")
    git(d, "commit", "-q", "-m", msg)
    return git(d, "rev-parse", "HEAD")


@pytest.fixture
def world(tmp_path):
    priv = tmp_path / "private"
    (priv / "balance").mkdir(parents=True)
    (priv / "stages").mkdir()
    (priv / "pipeline").mkdir()
    (priv / "balance" / "cooldown_seconds.yaml").write_text("schema: 1\nlevels: [" + ", ".join(map(str, TABLE)) + "]\n")
    (priv / "pipeline" / "config.yaml").write_text(f"schema: 1\nseason: 2099a\nmaster_seed: {SEED}\n" + "# pad\n" * 12)
    sec = tmp_path / "sec"
    sec.mkdir()
    (sec / "teacher_admin_password").write_text("plain-" + "words-only-42\n")
    repo = tmp_path / "repo"
    repo.mkdir()
    git(repo, "init", "-q", "-b", "main")
    commit(repo, {"README.md": "class repo\n"})
    return repo, priv, sec


def run(repo, priv, sec, *extra, capsys=None):
    return chl.main(["--repo", str(repo), "--private", str(priv), "--secrets-dir", str(sec), *extra])


def test_clean_history_passes(world):
    repo, priv, sec = world
    assert run(repo, priv, sec) == 0


def test_a_removed_seed_is_still_found_in_history(world, capsys):
    repo, priv, sec = world
    commit(repo, {"docs/pipeline.md": f"master_seed: {SEED}\n"})
    commit(repo, {"docs/pipeline.md": "master_seed: 12345678 (example)\n"})       # HEAD is clean again
    assert run(repo, priv, sec) == 1
    out = capsys.readouterr().out
    assert "production-master-seed: docs/pipeline.md" in out and SEED not in out


def test_table_secret_message_path_and_identical_file(world, capsys):
    repo, priv, sec = world
    commit(repo, {"a.md": "levels 3,5,8,12,17,23,30,38,47,57\n"})
    commit(repo, {"b.txt": "x\n"}, msg="note: the password is plain-" + "words-only-42")
    commit(repo, {"copy/config.yaml": (priv / "pipeline" / "config.yaml").read_text().replace(SEED, SEED)})
    commit(repo, {"stages/2099a/1-1.yaml": "x: 1\n"})
    assert run(repo, priv, sec) == 1
    out = capsys.readouterr().out
    assert "hidden cooldown table: a.md" in out
    assert "secret value" in out and "(message)" in out
    assert "identical to a private-repo file: copy/config.yaml" in out
    assert "private-repo path: stages/2099a/1-1.yaml" in out
    assert "words-only-42" not in out


REAL_VENVS = Path.home() / "class_tensei_state" / "venvs"


@pytest.mark.skipif(not (REAL_VENVS / "gates" / "bin" / "python").exists(), reason="needs the gates venv (work server)")
def test_sync_refuses_a_history_with_a_hidden_value(world, tmp_path):
    """tools/forgejo/sync.sh against a throwaway 'Forgejo' (a bare repo over file://): a seed that a later commit removed
    blocks the push (exit 4, remote unchanged); clean commits are pushed."""
    repo, priv, _sec = world
    state = tmp_path / "state"
    (state / "forgejo").mkdir(parents=True)
    (state / "venvs").symlink_to(REAL_VENVS)
    (state / "private").symlink_to(priv)
    fj = tmp_path / "fj"
    subprocess.run(["git", "init", "-q", "--bare", "-b", "main", str(fj / "class" / "tensei.git")], check=True)
    sync = Path(__file__).resolve().parents[2] / "forgejo" / "sync.sh"
    env = dict(os.environ, FORGEJO_URL=f"file://{fj}", CLASS_TENSEI_STATE=str(state), SYNC_NO_EVENTS="1")

    def run_sync():
        return subprocess.run(["bash", str(sync), "--repo", str(repo), "--mode", "push-only"], env=env,
                              capture_output=True, text=True)

    assert run_sync().returncode == 0                                     # first push of the clean history
    first = git(fj / "class" / "tensei.git", "rev-parse", "main")
    commit(repo, {"docs/p.md": f"master_seed: {SEED}\n"})
    commit(repo, {"docs/p.md": "master_seed: <example>\n"})
    r = run_sync()
    assert r.returncode == 4 and SEED not in r.stdout + r.stderr
    assert git(fj / "class" / "tensei.git", "rev-parse", "main") == first  # nothing reached the remote


def test_only_commits_not_yet_on_forgejo(world, capsys):
    repo, priv, sec = world
    commit(repo, {"old.md": f"seed {SEED}\n"})
    pushed = commit(repo, {"old.md": "gone\n"})
    git(repo, "update-ref", "refs/forgejo/main", pushed)                          # what Forgejo already has
    commit(repo, {"new.md": "harmless\n"})
    assert run(repo, priv, sec, "refs/heads/main", "--not", "refs/forgejo/main") == 0
    commit(repo, {"new.md": f"seed again {SEED}\n"})
    assert run(repo, priv, sec, "refs/heads/main", "--not", "refs/forgejo/main") == 1
