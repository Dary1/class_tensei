"""REQ-0024: the maintainer's real name is a needle — derived at run time from what the machine knows, never stored.

Every name here is synthetic ("Taro Sampleman" and friends) and comes from a throwaway git config, a fake account
record or a throwaway history repo; the tests prove that a planted name is found in text (every variant), in UTF-16,
in a PDF's rendered text and in a commit's author field, that a clean tree stays clean, that too short / generic /
public names are reported as skipped and never silently dropped, and that no name is ever printed or stored in the
report."""
import json
import subprocess
import sys
from pathlib import Path

import pytest

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import scan_snapshot as sc  # noqa: E402
import snapshot as sn  # noqa: E402
from test_github_publish import AT, IDENT, _github_and_pub, clean_tree, git, inv_file, repo, scan, site_file, write  # noqa: E402,E501

FIRST, LAST = "Taro", "Sampleman"
NAME = f"{FIRST} {LAST}"


@pytest.fixture
def pc(tmp_path, monkeypatch):
    """A PC whose git identity is the synthetic name (global config only), with a neutral account."""
    cfg = tmp_path / "gitconfig"
    cfg.write_text(f"[user]\n\tname = {NAME}\n\temail = tsm{AT}private-mail.jp\n")
    monkeypatch.setenv("GIT_CONFIG_GLOBAL", str(cfg))
    monkeypatch.setenv("GIT_CONFIG_NOSYSTEM", "1")
    home = tmp_path / "pchome"
    home.mkdir()
    monkeypatch.setattr(sc.Path, "home", classmethod(lambda cls: home))
    monkeypatch.setenv("USERNAME", "acct9"); monkeypatch.setenv("USER", "acct9")
    monkeypatch.setenv("USERPROFILE", str(home))
    monkeypatch.delenv("COMPUTERNAME", raising=False)
    monkeypatch.setattr(sc, "_windows_full_name", lambda user: "")
    monkeypatch.chdir(tmp_path)                       # `git config user.name` in the current dir: not a repo here
    return cfg


def no_name_in(text: str, *names: str):
    low = text.lower()
    for n in names or (FIRST, LAST):
        assert n.lower() not in low, "a name was printed or stored"


# ------------------------------------------------------------------------------------------------ the rule
def test_name_forms_variants_and_skip_rule():
    keep, skip = sc.name_forms(NAME)
    lits = {l.lower(): b for l, b in keep}
    for v in ("taro sampleman", "tarosampleman", "taro.sampleman", "taro_sampleman", "taro-sampleman",
              "sampleman taro", "samplemantaro", "sampleman.taro", "sampleman_taro", "sampleman-taro"):
        assert lits.get(v) is False, v                     # joined forms: anywhere
    assert lits["taro"] is True and lits["sampleman"] is True      # single words: whole words only
    assert not skip
    keep, skip = sc.name_forms("Ken Ito")                  # joined 6 → kept; the words alone are too short
    assert {l for l, _ in keep} >= {"Ken Ito", "KenIto", "ItoKen"} and not any(l in ("Ken", "Ito") for l, _ in keep)
    assert sorted(r for _, r in skip) == ["too short (under 4 characters)"] * 2
    keep, skip = sc.name_forms("Al Bo")
    assert keep == [] and all(r.startswith("too short") for _, r in skip) and len(skip) == 12
    keep, _ = sc.name_forms("山田\u3000太郎")                  # a kanji counts as two letters
    assert {l for l, _ in keep} >= {"山田太郎", "太郎山田", "山田", "太郎"}
    _, skip = sc.name_forms("admin 2024")
    assert sorted(r for _, r in skip) == ["digits only", "generic word"]


def test_public_identity_is_never_a_needle_but_is_reported():
    site = {"identity": {"name": "Pubname"}, "github": {"https": "https://github.com/OwnerX/proj.git"}}
    assert sc.public_identity(site) == {"Pubname", "OwnerX"}
    raw, skipped = sc.name_needles([("pc-git-name", "Pubname"), ("history-name", "ownerx"), ("pc-git-name", NAME)],
                                   sc.public_identity(site))
    assert not any(v.lower() in ("pubname", "ownerx") for _k, v, _b, _id in raw)
    assert [s["reason"].split(" ")[0] for s in skipped] == ["public", "public"]
    assert all(i.startswith("name:") and FIRST.lower() not in i.lower() for *_x, i in raw)   # numbered, not hashed


# ------------------------------------------------------------------------------------------------ PC profile
def test_pc_name_found_in_text_variants_utf16_and_file_name(tmp_path, pc, capsys):
    root = clean_tree(tmp_path / "t")
    write(root, {"a.md": f"Written by {FIRST.lower()}.{LAST.lower()} on a laptop\n",
                 "b.md": f"COPYRIGHT {NAME.upper()}\n",
                 "c.md": f"{LAST}, {FIRST}\n".replace(",", ""),            # reversed order
                 "d.cfg": f"owner={FIRST}_{LAST}\n",
                 "e.md": f"Dear {LAST},\n",                               # the family name alone
                 f"notes-{FIRST}{LAST}.txt": "x",
                 "blob.bin": b"\0\1" + f"C:\\Users\\{NAME}\\x".encode("utf-16-le")})
    rc, rep = scan(tmp_path, root, "--pc-needles")
    got = {f["path"] for f in rep["findings"] if f["scanner"] == "needles" and f["key"].startswith("name:")}
    assert rc == 1 and got >= {"a.md", "b.md", "c.md", "d.cfg", "e.md", f"notes-{FIRST}{LAST}.txt", "blob.bin"}
    assert any(f["path"] == "blob.bin" and "UTF-16" in f["msg"] for f in rep["findings"])
    out = capsys.readouterr().out
    no_name_in(out.replace(f"notes-{FIRST}{LAST}.txt", ""))           # only the planted FILE NAME shows it
    no_name_in(json.dumps(rep["scanners"]))
    assert rep["scanners"]["needles"]["names"]["sources"]["pc-git-name"] == 2      # global + current dir


def test_pc_name_found_in_pdf_rendered_text(tmp_path, pc):
    pytest.importorskip("pypdf")
    canvas = pytest.importorskip("reportlab.pdfgen.canvas")
    root = clean_tree(tmp_path / "t")
    c = canvas.Canvas(str(root / "sheet.pdf"))
    c.setFont("Helvetica", 10)
    c.drawString(72, 72, f"Prepared by {NAME}")
    c.save()
    raw = (root / "sheet.pdf").read_bytes()
    assert NAME.encode() not in raw                     # compressed: only the rendered text view can see it
    rc, rep = scan(tmp_path, root, "--pc-needles")
    assert any(f["path"] == "sheet.pdf" and f["key"].startswith("name:") and "pdf-text" in f["msg"]
               for f in rep["findings"])


def test_pc_name_found_in_commit_author_field(tmp_path, pc, capsys):
    _gh, pub = _github_and_pub(tmp_path)
    dest = clean_tree(tmp_path / "tree")
    sha = sn.commit(dest, str(pub), "refs/remotes/origin/main", "publish: snapshot\n", NAME,
                    "someone" + AT + "users.noreply.github.com", None)
    base = ["--git", str(pub), "--base", "refs/remotes/origin/main", "--site", str(site_file(tmp_path)),
            "--inventory", str(inv_file(tmp_path)), "--gitleaks", "off", "--report", str(tmp_path / "r.json"),
            "--pc-needles"]
    assert sc.main([*base, "--rev", sha]) == 1
    rep = json.loads((tmp_path / "r.json").read_text())
    keys = {f["key"] for f in rep["findings"] if f["scanner"] == "commit"}
    assert any(k.startswith("author:name:") for k in keys) and any(k.startswith("committer:name:") for k in keys)
    # the same tree under the public identity is clean
    ok = sn.commit(dest, str(pub), "refs/remotes/origin/main", "publish: snapshot\n", *IDENT, None)
    assert sc.main([*base, "--rev", ok, "--identity", f"{IDENT[0]} <{IDENT[1]}>"]) == 0, capsys.readouterr().out
    no_name_in(capsys.readouterr().out)


def test_clean_tree_stays_clean_with_name_needles(tmp_path, pc, capsys):
    root = clean_tree(tmp_path / "t")
    write(root, {"a.md": "Taro is not here alone; a sample man is not a name; Samplemania neither\n"
                         .replace("Taro is", "Tarot is")})
    rc, rep = scan(tmp_path, root, "--pc-needles")
    assert rc == 0 and rep["ok"], capsys.readouterr().out
    assert rep["scanners"]["needles"]["names"]["needles"] >= 12


def test_skipped_name_needles_are_printed_not_dropped(tmp_path, pc, capsys):
    pc.write_text(f"[user]\n\tname = Ken Ito\n\temail = k{AT}private-mail.jp\n")
    rc, rep = scan(tmp_path, clean_tree(tmp_path / "t"), "--pc-needles")
    out = capsys.readouterr().out
    lines = [ln for ln in out.splitlines() if ln.startswith("SKIPPED needle name:pc-git-name:")]
    assert len(lines) == 2 and all("(3 characters): too short" in ln for ln in lines)
    assert sum(1 for s in rep["scanners"]["needles"]["names"]["skipped"] if s["kind"] == "pc-git-name") == 2
    assert "Ken" not in out and "Ito" not in out
    assert any(ln.startswith("SKIPPED needle name:pc-email-name:") and "too short" in ln for ln in out.splitlines())


def test_windows_full_name_and_profile_name_are_sources(tmp_path, pc, monkeypatch):
    pc.write_text("")                                                 # no git identity at all
    monkeypatch.setattr(sc, "_windows_full_name", lambda user: "Hanako Fakeperson")
    root = clean_tree(tmp_path / "t")
    write(root, {"a.md": "by hanako-fakeperson\n", "b.md": "home of acct9\n"})
    rc, rep = scan(tmp_path, root, "--pc-needles")
    got = {(f["path"], f["key"].rsplit(":", 1)[0]) for f in rep["findings"] if f["scanner"] == "needles"}
    assert ("a.md", "name:pc-account-full-name") in got and any(p == "b.md" for p, _ in got)


def test_profile_requires_a_name_source(tmp_path, pc, monkeypatch):
    pc.write_text("")
    monkeypatch.setenv("USERNAME", "ab"); monkeypatch.setenv("USER", "ab")      # too short to be a name
    monkeypatch.setenv("USERPROFILE", str(tmp_path / "x"))
    rc, rep = scan(tmp_path, clean_tree(tmp_path / "t"), "--pc-needles", "--profile", "pc")
    assert rc == 1 and "name-needles" in rep["missing_required"] and "name-needles" in rep["skipped"]


# ------------------------------------------------------------------------------------------------ server profile
def test_server_name_from_gecos_git_identity_and_history(tmp_path, monkeypatch, capsys):
    cfg = tmp_path / "gitconfig"
    cfg.write_text("")
    monkeypatch.setenv("GIT_CONFIG_GLOBAL", str(cfg)); monkeypatch.setenv("GIT_CONFIG_NOSYSTEM", "1")
    home = tmp_path / "home"
    home.mkdir()
    monkeypatch.setattr(sc.Path, "home", classmethod(lambda cls: home))
    real_cmd = sc._cmd

    def fake_cmd(*args):
        if args[:2] == ("getent", "passwd"):
            return f"{args[2]}:x:1000:1000:Jiro Fakename,Room 1,,:/home/{args[2]}:/bin/bash\n"
        return real_cmd(*args)
    monkeypatch.setattr(sc, "_cmd", fake_cmd)
    hist = repo(tmp_path, {"a": "x"})
    git(hist, "config", "user.name", "Saburo Testperson")              # the work repo's own identity
    git(hist, "commit", "-q", "--allow-empty", "-m", "y", env={"GIT_AUTHOR_NAME": "Shiro Authorname"})
    root = clean_tree(tmp_path / "t")
    write(root, {"g.md": "jiro.fakename\n", "r.md": "TESTPERSON SABURO\n", "h.md": "shiro_authorname\n",
                 "u.bin": b"\0" + "Fakename Jiro".encode("utf-16-le")})
    rc, rep = scan(tmp_path, root, "--host-needles", "--history-repo", str(hist))
    got = {(f["path"], f["key"].rsplit(":", 1)[0]) for f in rep["findings"] if f["scanner"] == "needles"}
    assert {("g.md", "name:host-gecos-name"), ("r.md", "name:host-git-name"), ("h.md", "name:history-name"),
            ("u.bin", "name:host-gecos-name")} <= got
    out = capsys.readouterr().out
    no_name_in(out, "Fakename", "Testperson", "Authorname")
    assert "SKIPPED needle name:history-name:" in out               # the fixture's author "t": too short, reported


def test_gecos_parsing(monkeypatch):
    monkeypatch.setattr(sc, "_cmd", lambda *a: "u:x:1:1:Some Body,,,:/home/u:/bin/sh\n")
    assert sc._gecos_name("u") == "Some Body"
    monkeypatch.setattr(sc, "_cmd", lambda *a: "")
    assert sc._gecos_name("u") == ""
