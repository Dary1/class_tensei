"""REQ-0020: the GitHub snapshot builder and every pre-publication scanner, with planted artefacts.

All planted values are synthetic and assembled at run time (so this file passes the scanners itself); the last tests
also plant the REAL site needles when the maintainer-private rules are present (on the work server only)."""
import base64
import json
import os
import subprocess
import sys
import urllib.parse
import zlib
from pathlib import Path

import pytest

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import scan_snapshot as sc  # noqa: E402
import snapshot as sn  # noqa: E402

AT = "@"
HOST = "dev.work-host" + ".jp"                       # a fake "infrastructure" host name
NEEDLE = "work-host"
SITE = {
    "exclude": [{"glob": "docs/internal/**", "reason": "operational notes of the test maintainer"},
                {"glob": "private-rules/**", "reason": "the private rules themselves (test)"}],
    "replace": [{"id": "host", "regex": r"dev\.work-host\.jp", "to": "game.example.jp"},
                {"id": "nick", "regex": r"(?<![A-Za-z0-9_])build-box(?![A-Za-z0-9_])", "to": "devserver"}],
    "needles": [{"id": "host", "literal": NEEDLE}, {"id": "nick", "literal": "build-box"}],
}
INVENTORY = "# glob\tlicence\tsource\tnotes\nassets/*.png\tMIT\tproject\t\nassets/bad.bin\texclude\tunknown\t\n"


def git(d, *a, env=None):
    e = dict(os.environ, GIT_AUTHOR_NAME="t", GIT_AUTHOR_EMAIL="t" + AT + "example.com",
             GIT_COMMITTER_NAME="t", GIT_COMMITTER_EMAIL="t" + AT + "example.com")
    e.update(env or {})
    return subprocess.run(["git", "-C", str(d), *a], capture_output=True, text=True, check=True, env=e).stdout.strip()


def write(root: Path, files: dict) -> Path:
    for name, data in files.items():
        p = root / name
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_bytes(data if isinstance(data, bytes) else data.encode())
    return root


def repo(tmp_path, files: dict, email="t" + AT + "example.com") -> Path:
    d = write(tmp_path / "src", files)
    git(d, "init", "-q", "-b", "main")
    git(d, "add", "-A")
    git(d, "commit", "-q", "-m", "x", env={"GIT_AUTHOR_EMAIL": email, "GIT_COMMITTER_EMAIL": email})
    return d


def site_file(tmp_path, site=SITE) -> Path:
    p = tmp_path / "site.json"
    p.write_text(json.dumps(site))
    return p


def inv_file(tmp_path) -> Path:
    p = tmp_path / "inv.tsv"
    p.write_text(INVENTORY)
    return p


def scan(tmp_path, root: Path, *extra, allow: str | None = None, capsys=None):
    args = ["--dir", str(root), "--site", str(site_file(tmp_path)), "--inventory", str(inv_file(tmp_path)),
            "--gitleaks", "off", "--report", str(tmp_path / "rep.json"), *extra]
    if allow is not None:
        (tmp_path / "allow.tsv").write_text(allow)
        args += ["--allowlist", str(tmp_path / "allow.tsv")]
    rc = sc.main(args)
    rep = json.loads((tmp_path / "rep.json").read_text())
    return rc, rep


def keys(rep, scanner=None):
    return {(f["scanner"], f["path"], f["key"]) for f in rep["findings"]
            if not f["allowed_by"] and (scanner is None or f["scanner"] == scanner)}


def clean_tree(root: Path) -> Path:
    write(root, {"docs/THIRD_PARTY.md": "inventory\n", "README.md": "# demo\nsee [guide](docs/THIRD_PARTY.md)\n"})
    return root


# ------------------------------------------------------------------------------------------------ builder
def test_export_excludes_replaces_unlinks_and_keeps_modes(tmp_path):
    src = repo(tmp_path, {
        "README.md": f"Dev: https://{HOST}/admin on build-box; notes: [ops](docs/internal/ops.md), "
                     f"[dir](docs/internal/) and [kept](docs/THIRD_PARTY.md)\n"
                     "Spans: `docs/internal/ops.md:3`, `docs/internal/` (removed), `docs/THIRD_PARTY.md`\n",
        "docs/internal/ops.md": "ssh build-box\n", "docs/THIRD_PARTY.md": "x\n", "run.sh": "#!/bin/sh\necho build-box\n",
        "LICENSE": "work licence\n", ".gitattributes": "run.sh export-ignore\n"})
    os.chmod(src / "run.sh", 0o755)
    git(src, "add", "-A"); git(src, "commit", "-q", "-m", "mode")
    keep = tmp_path / "LICENSE.github"; keep.write_text("MIT github\n")
    dest = tmp_path / "out"
    man = sn.export(str(src), "HEAD", sn.Rules(SITE), dest, {"LICENSE": keep})
    readme = (dest / "README.md").read_text()
    assert "game.example.jp" in readme and NEEDLE not in readme and "devserver" in readme
    assert "notes: ops, dir and [kept](docs/THIRD_PARTY.md)" in readme            # links into excluded files → text
    assert ("Spans: `docs/internal/ops.md:3` (not published), `docs/internal/` (removed), `docs/THIRD_PARTY.md`\n"
            in readme)                                                            # spans naming excluded paths marked
    assert man["spans_marked"] == {"README.md": 1}
    assert not (dest / "docs/internal").exists()
    assert man["excluded"] == [{"path": "docs/internal/ops.md", "rule": "docs/internal/**",
                                "reason": "operational notes of the test maintainer"}]
    assert (dest / "run.sh").exists() and os.access(dest / "run.sh", os.X_OK)    # export-ignore has no effect
    assert (dest / "LICENSE").read_text() == "MIT github\n"
    assert man["replacements"] == {"host": {"README.md": 1}, "nick": {"README.md": 1, "run.sh": 1}}
    assert NEEDLE not in json.dumps(man) and "build-box" not in json.dumps(man)   # counts only, never values


def test_rules_need_reasons():
    with pytest.raises(SystemExit):
        sn.Rules({"exclude": [{"glob": "x/**", "reason": ""}]})


def test_glob_semantics():
    assert sn.glob_re("docs/REQ/**").match("docs/REQ/done/a.md")
    assert not sn.glob_re("docs/*.md").match("docs/design/a.md")
    assert sn.glob_re("**/ThirdParty/**").match("unity/Assets/ThirdParty/LICENSES.md")


# ------------------------------------------------------------------------------------------------ scanners
def test_clean_tree_passes(tmp_path, capsys):
    rc, rep = scan(tmp_path, clean_tree(tmp_path / "t"))
    assert rc == 0 and rep["ok"], capsys.readouterr().out


def test_needles_in_content_name_pdf_stream_png_text_and_utf16(tmp_path, capsys):
    root = clean_tree(tmp_path / "t")
    pdf = (b"%PDF-1.4\n1 0 obj\n<< /Filter /FlateDecode >>\nstream\n" + zlib.compress(f"see {HOST}".encode())
           + b"\nendstream\nendobj\n%%EOF\n")
    png = b"\x89PNG\r\n\x1a\n" + _chunk(b"zTXt", b"Comment\0\0" + zlib.compress(NEEDLE.encode())) + _chunk(b"IEND", b"")
    write(root, {"a.txt": f"line1\nhost {NEEDLE.upper()} here\n", f"notes-{NEEDLE}.md": "x", "doc.pdf": pdf,
                 "img.png": png, "blob.bin": b"\0\1" + f"C:\\{NEEDLE}\\x".encode("utf-16-le")})
    rc, rep = scan(tmp_path, root)
    k = keys(rep, "needles")
    assert rc == 1
    assert {("needles", "a.txt", "site:host"), ("needles", f"notes-{NEEDLE}.md", "site:host"),
            ("needles", "doc.pdf", "site:host"), ("needles", "img.png", "site:host"),
            ("needles", "blob.bin", "site:host")} <= k
    line = next(f["line"] for f in rep["findings"] if f["path"] == "a.txt")
    assert line == 2
    assert NEEDLE not in capsys.readouterr().out.replace(f"notes-{NEEDLE}.md", "")   # only the file NAME shows it


def test_needle_in_pdf_text_with_reencoded_glyphs(tmp_path):
    """A PDF renderer re-encodes glyphs (subset fonts), so a footer is invisible in the raw/decompressed bytes; the
    pdf-text view (pypdf, ToUnicode) still finds it."""
    pytest.importorskip("pypdf")
    canvas = pytest.importorskip("reportlab.pdfgen.canvas")
    root = clean_tree(tmp_path / "t")
    c = canvas.Canvas(str(root / "sheet.pdf"))
    c.setFont("Helvetica", 10)
    c.drawString(72, 72, f"footer {NEEDLE} licence")
    c.save()
    rc, rep = scan(tmp_path, root)
    assert any(f["path"] == "sheet.pdf" and "pdf-text" in f["msg"] for f in rep["findings"] if f["scanner"] == "needles")


def _chunk(typ: bytes, body: bytes) -> bytes:
    return len(body).to_bytes(4, "big") + typ + body + zlib.crc32(typ + body).to_bytes(4, "big")


def test_secret_values_in_every_encoding_are_found_and_never_printed(tmp_path, capsys):
    v = "".join(["Zq81", "kLm0", "Pw3X", "v9Tn", "5Rb7"])          # assembled: no secret-shaped literal here
    sec = write(tmp_path / "sec", {"api_token": v + "\n",
                                   "codes.tsv": "# id\tnick\tcode\naki\tアキ\tqx7k2m\n",
                                   "students.json": json.dumps({"aki": "pw-Ab12Cd34Ef"})})
    root = clean_tree(tmp_path / "t")
    write(root, {"raw.txt": f"token={v}\n", "b64.txt": base64.b64encode(b"x" + v.encode() + b"y").decode(),
                 "url.txt": urllib.parse.quote("a/" + v + "?"), "hex.txt": v.encode().hex().upper(),
                 "json.txt": "{\"aki\": \"pw-Ab12Cd34Ef\"}", "code.md": "login code qx7k2m",
                 "word.md": "not a code: aqx7k2mz", "bin.dat": b"\0" + v.encode("utf-16-le")})
    rc, rep = scan(tmp_path, root, "--secrets-dir", str(sec))
    hit = {f["path"] for f in rep["findings"] if f["scanner"] == "secret-values"}
    assert rc == 1
    assert hit == {"raw.txt", "b64.txt", "url.txt", "hex.txt", "json.txt", "code.md", "bin.dat"}   # not word.md
    out = capsys.readouterr().out
    assert v not in out and "qx7k2m" not in out and "Ab12Cd34Ef" not in out


def test_tunnel_token_fields_and_pasted_curl_command(tmp_path):
    tok = base64.b64encode(json.dumps({"a": "0123456789abcdef0123456789abcdef", "t": "1b2c3d4e-0000-4000-8000-123456789abc",
                                       "s": "c2VjcmV0c2VjcmV0c2VjcmV0"}).encode()).decode()
    sec = write(tmp_path / "sec", {"tunnel_token": tok,
                                   "cloudflare_api_token": "curl https://api.cloudflare.com/client/v4/accounts/"
                                   "fedcba9876543210fedcba9876543210/tokens/verify -H \"Authorization: Bear" + "er "
                                   "AbCdEf0123456789AbCdEf0123456789AbCdEf01\"\n"})
    root = clean_tree(tmp_path / "t")
    write(root, {"a.md": "account 0123456789abcdef0123456789abcdef", "b.md": "tunnel 1b2c3d4e-0000-4000-8000-123456789abc",
                 "c.md": "acct fedcba9876543210fedcba9876543210", "d.md": "AbCdEf0123456789AbCdEf0123456789AbCdEf01",
                 "e.md": "curl https://api.cloudflare.com/client/v4/ is documented publicly"})
    rc, rep = scan(tmp_path, root, "--secrets-dir", str(sec))
    hit = {f["path"] for f in rep["findings"] if f["scanner"] == "secret-values"}
    assert hit == {"a.md", "b.md", "c.md", "d.md"}


def test_secret_patterns(tmp_path):
    root = clean_tree(tmp_path / "t")
    write(root, {"k.txt": "-----BEGIN OPENSSH " + "PRIVATE KEY-----\n", "a.txt": "key sk-" + "ant-api03-" + "A" * 40,
                 "p.py": "pass" + 'word = "hunter2hunter2"'})
    rc, rep = scan(tmp_path, root)
    assert {"k.txt", "a.txt", "p.py"} <= {f["path"] for f in rep["findings"] if f["scanner"] == "secret-patterns"}


@pytest.mark.skipif(not sc.shutil.which("gitleaks"), reason="gitleaks not installed on this host")
def test_gitleaks_runs_redacted(tmp_path, capsys):
    root = clean_tree(tmp_path / "t")
    key = "AKIA" + "QWERTYZ234567ABC"
    write(root, {"cfg.py": f'aws_access_key_id = "{key}"\n'})
    rc = sc.main(["--dir", str(root), "--site", str(site_file(tmp_path)), "--inventory", str(inv_file(tmp_path)),
                  "--gitleaks", "auto", "--report", str(tmp_path / "r.json")])
    rep = json.loads((tmp_path / "r.json").read_text())
    assert rc == 1 and any(f["scanner"] == "gitleaks" and f["path"] == "cfg.py" for f in rep["findings"])
    assert key not in capsys.readouterr().out


def test_emails(tmp_path):
    root = clean_tree(tmp_path / "t")
    write(root, {"ok.md": "noreply" + AT + "anthropic.com a" + AT + "class.invalid Dary1" + AT + "users.noreply.github.com",
                 "bad.md": "contact someone" + AT + "gmail.com"})
    rc, rep = scan(tmp_path, root)
    assert {f["path"] for f in rep["findings"] if f["scanner"] == "emails"} == {"bad.md"}


def test_avatar_artefacts(tmp_path):
    tag = b"tensei\0" + ("private" + "-avatar").encode()
    old_render = b"\x89PNG\r\n\x1a\n" + _chunk(b"IDAT", b"r" * 300) + _chunk(b"IEND", b"")    # untagged, pre-tag era
    store = write(tmp_path / "store", {"u.vrm": b"glTF\2\0\0\0" + b"x" * 64, "out/front.png": old_render})
    root = clean_tree(tmp_path / "t")
    png = b"\x89PNG\r\n\x1a\n" + _chunk(b"tEXt", tag) + _chunk(b"IEND", b"")
    write(root, {"thumb.png": png, "copy.bin": (store / "u.vrm").read_bytes(), "renamed.dat": b"glTF\2\0\0\0" + b"y" * 10,
                 "docs/img/face.png": old_render})
    rc, rep = scan(tmp_path, root, "--avatar-stores", str(store))
    got = {(f["path"], f["key"]) for f in rep["findings"] if f["scanner"] == "avatar"}
    assert {"thumb.png", "copy.bin", "renamed.dat"} <= {p for p, _ in got}
    assert ("docs/img/face.png", "identical-private-file") in got


def test_private_game_data(tmp_path):
    pytest.importorskip("yaml")
    priv = write(tmp_path / "priv", {"balance/cooldown_seconds.yaml": "schema: 1\nlevels: [3, 5, 8, 12, 17, 23, 30, 38, 47, 57]\n",
                                     "pipeline/config.yaml": "schema: 1\nmaster_seed: 31415926\n" + "# pad\n" * 20,
                                     "stages/s/manifest.yaml": "x: 1\n"})
    root = clean_tree(tmp_path / "t")
    write(root, {"t.md": "levels 3,5,8,12,17,23,30,38,47,57", "s.yaml": "seed: 31415926\n",
                 "copy.yaml": (priv / "pipeline/config.yaml").read_text(), "fine.md": "seed 314159260 and 3, 5, 8"})
    rc, rep = scan(tmp_path, root, "--private", str(priv))
    got = {(f["path"], f["key"]) for f in rep["findings"] if f["scanner"] == "private-data"}
    assert ("t.md", "cooldown-table") in got and ("s.yaml", "production-master-seed") in got
    assert ("copy.yaml", "identical-file") in got and not any(p == "fine.md" for p, _ in got)


def test_binary_metadata_audio_models_archives(tmp_path):
    root = clean_tree(tmp_path / "t")
    write(root, {
        "assets/a.png": b"\x89PNG\r\n\x1a\n" + _chunk(b"tEXt", b"Author\0someone") + _chunk(b"IEND", b""),
        "assets/b.png": b"\x89PNG\r\n\x1a\n" + _chunk(b"IEND", b""),
        "p.jpg": b"\xff\xd8\xff\xe1\x00\x08Exif\0\0\xff\xd9",
        "d.pdf": b"%PDF-1.4\n<< /Author (Somebody Real) >>\n%%EOF",
        "v.wav": b"RIFF\0\0\0\0WAVEfmt ", "m.vrm": b"glTF\2\0\0\0", "z.zip": b"PK\3\4rest",
        "s.svg": '<svg xmlns:inkscape="x" sodipodi:docname="C:/x.svg"/>'})
    rc, rep = scan(tmp_path, root)
    got = {(f["path"], f["key"]) for f in rep["findings"] if f["scanner"] == "binary-meta"}
    assert {("assets/a.png", "png-tEXt"), ("p.jpg", "jpeg-app1"), ("d.pdf", "pdf-author"), ("v.wav", "audio"),
            ("m.vrm", "3d-model"), ("z.zip", "archive-zip"), ("s.svg", "svg-metadata")} <= got
    assert not any(p == "assets/b.png" for p, _ in got)


def test_licence_inventory(tmp_path):
    root = clean_tree(tmp_path / "t")
    write(root, {"assets/ok.png": b"\x89PNG\r\n\x1a\n\0", "other.bin": b"\0\1\2", "assets/bad.bin": b"\0",
                 "LICENSES/x.txt": "text, but vendored", "src/a.py": "print(1)\n",
                 "core/MoonSharp~/src/x.cs": "// vendored source (REQ-0031)\n"})
    rc, rep = scan(tmp_path, root)
    got = {(f["path"], f["key"]) for f in rep["findings"] if f["scanner"] == "licence"}
    assert ("other.bin", "uncovered") in got and ("assets/bad.bin", "assets/bad.bin") in got
    assert ("LICENSES/x.txt", "uncovered") in got and not any(p in ("assets/ok.png", "src/a.py") for p, _ in got)
    assert ("core/MoonSharp~/src/x.cs", "uncovered") in got


def test_github_limits_links_and_workflows(tmp_path, monkeypatch):
    monkeypatch.setattr(sc, "MAX_FILE", 1000)
    root = clean_tree(tmp_path / "t")
    write(root, {"big.dat": "x" * 2000, ".github/workflows/ci.yml": "on: push\n", "Case.md": "a", "case.md": "b",
                 "docs/a.md": "[gone](../docs/internal/ops.md) `http://127.0.0.1:8940/x` http://127.0.0.1:8940/y\n"})
    rc, rep = scan(tmp_path, root)
    got = {(f["path"], f["key"], f.get("line")) for f in rep["findings"] if f["scanner"] == "github"}
    keys_ = {(p, k) for p, k, _ in got}
    assert {("big.dat", "file-over-50MB"), (".github/workflows/ci.yml", "github-workflow"),
            ("docs/a.md", "dangling-link"), ("docs/a.md", "private-forgejo-link")} <= keys_
    assert sum(1 for p, k, _ in got if k == "private-forgejo-link") == 1          # the code span is not a link
    assert any(k == "case-collision" for _, k, _ in got)


def test_exclusions_are_enforced_on_the_scanned_tree(tmp_path):
    root = clean_tree(tmp_path / "t")
    write(root, {"private-rules/site.json": "{}"})
    rc, rep = scan(tmp_path, root)
    assert ("exclusions", "private-rules/site.json", "private-rules/**") in keys(rep)


def test_allowlist_needs_reason_and_suppresses_only_matching(tmp_path, capsys):
    root = clean_tree(tmp_path / "t")
    write(root, {"a.md": f"{NEEDLE}\n", "b.md": f"{NEEDLE}\n"})
    rc, rep = scan(tmp_path, root, allow="needles\ta.md\tsite:host\treviewed: the word is a generic example here\n")
    assert rc == 1 and keys(rep) == {("needles", "b.md", "site:host")}
    rc, rep = scan(tmp_path, root, allow="needles\t*.md\tsite:host\tok\n")             # reason too short
    assert ("allowlist", "allow.tsv", "row-1") in keys(rep)
    rc, rep = scan(tmp_path, root, allow="needles\t*.md\t*\tboth files reviewed: generic example word\n"
                                         "emails\tnone.md\t*\tunused row kept for the test\n")
    assert rc == 0 and rep["allowlist_unused"] == [2]


def test_profile_requires_scanners(tmp_path, capsys):
    rc, rep = scan(tmp_path, clean_tree(tmp_path / "t"), "--profile", "server")
    assert rc == 1 and set(rep["missing_required"]) >= {"gitleaks", "secret-values", "private-data"}


# ------------------------------------------------------------------------------------------------ dynamic needles
def test_host_needles_from_history_home_and_units(tmp_path, monkeypatch):
    home = tmp_path / "home"
    (home / "otherproj").mkdir(parents=True); (home / "otherproj_state").mkdir()
    (home / ".config/systemd/user").mkdir(parents=True)
    (home / ".config/systemd/user/zebrafarm-web.service").write_text("[Unit]\n")
    monkeypatch.setattr(sc.Path, "home", classmethod(lambda cls: home))
    hist = repo(tmp_path, {"a": "x"}, email="maint.person" + AT + "private-mail.jp")
    root = clean_tree(tmp_path / "t")
    write(root, {"a.md": "by maint.person" + AT + "private-mail.jp", "b.md": "see other-proj and otherproj",
                 "c.md": "zebrafarm runs here", "d.md": "otherprojects is a different word", "e.md": f"{home}/x"})
    rc, rep = scan(tmp_path, root, "--host-needles", "--history-repo", str(hist))
    got = {(f["path"], f["key"].split(":")[0]) for f in rep["findings"] if f["scanner"] == "needles"}
    assert {("a.md", "history-email"), ("a.md", "history-email-local"), ("b.md", "host-project"),
            ("c.md", "host-unit"), ("e.md", "host-home")} <= got
    assert not any(p == "d.md" for p, _ in got)                                       # word boundaries


def test_pc_needles(tmp_path, monkeypatch):
    home = tmp_path / "pchome"
    (home / ".ssh").mkdir(parents=True)
    (home / ".ssh/proj.config").write_text("Host buildalias\n  HostName ssh.secret-host.jp\n  User pcuser1\n")
    monkeypatch.setattr(sc.Path, "home", classmethod(lambda cls: home))
    monkeypatch.setenv("USERNAME", "pcuser1"); monkeypatch.setenv("COMPUTERNAME", "DESK-77Q")
    monkeypatch.setenv("USERPROFILE", "C:\\Users\\pcuser1")
    root = clean_tree(tmp_path / "t")
    write(root, {"a.md": "C:\\Users\\pcuser1\\work", "b.sh": "cd /c/Users/pcuser1/work", "c.md": "ssh buildalias",
                 "d.md": "host ssh.secret-host.jp", "e.md": "built on DESK-77Q"})
    rc, rep = scan(tmp_path, root, "--pc-needles")
    assert {"a.md", "b.sh", "c.md", "d.md", "e.md"} <= {f["path"] for f in rep["findings"] if f["scanner"] == "needles"}


# ------------------------------------------------------------------------------------------------ commit + objects
def _github_and_pub(tmp_path):
    gh = tmp_path / "gh"
    write(gh, {"LICENSE": "MIT License\nCopyright (c) 2026 Somebody\n"})
    git(gh, "init", "-q", "-b", "main"); git(gh, "add", "-A"); git(gh, "commit", "-q", "-m", "Initial commit")
    pub = tmp_path / "pub"
    subprocess.run(["git", "clone", "-q", str(gh), str(pub)], check=True)
    return gh, pub


IDENT = ("Pub", "pub" + AT + "users.noreply.github.com")


def test_snapshot_commit_and_object_closure(tmp_path, capsys):
    _gh, pub = _github_and_pub(tmp_path)
    src = repo(tmp_path, {"README.md": f"on {HOST}\n", "docs/THIRD_PARTY.md": "x\n", "LICENSE": "work\n"},
               email="maint.person" + AT + "private-mail.jp")
    dest = tmp_path / "tree"
    keep = tmp_path / "L"; keep.write_bytes(subprocess.run(["git", "-C", str(pub), "show", "origin/main:LICENSE"],
                                                           capture_output=True, check=True).stdout)
    sn.export(str(src), "HEAD", sn.Rules(SITE), dest, {"LICENSE": keep})
    sha = sn.commit(dest, str(pub), "refs/remotes/origin/main", "publish: snapshot\n", *IDENT, None)
    base = ["--git", str(pub), "--rev", sha, "--base", "refs/remotes/origin/main", "--identity", f"{IDENT[0]} <{IDENT[1]}>",
            "--site", str(site_file(tmp_path)), "--inventory", str(inv_file(tmp_path)), "--gitleaks", "off",
            "--report", str(tmp_path / "r.json")]
    assert sc.main(base) == 0, capsys.readouterr().out
    rep = json.loads((tmp_path / "r.json").read_text())
    assert rep["objects"]["stray"] == 0 and rep["objects"]["commits_ahead_of_base"] == 1
    assert "LICENSE" not in [l.split("\t")[-1] for l in git(pub, "diff", "--name-status", "origin/main", sha).splitlines()]
    log = git(pub, "log", "--format=%ae %ce", sha)
    assert "private-mail" not in log                                          # the source history never comes along
    # a wrong identity, and a commit that drags in an object outside its tree (a private parent), are refused
    bad = sn.commit(dest, str(pub), "refs/remotes/origin/main", "x\n", "Someone", "someone" + AT + "gmail.com", None)
    assert sc.main([*base[:3], bad, *base[4:]]) == 1
    rep = json.loads((tmp_path / "r.json").read_text())
    assert {"author-identity", "committer-identity", "author-email"} <= {f["key"] for f in rep["findings"]}
    git(pub, "fetch", "-q", str(src), "main:refs/heads/private")
    stray = sn.commit(dest, str(pub), "refs/heads/private", "x\n", *IDENT, None)
    assert sc.main([*base[:3], stray, *base[4:]]) == 1
    rep = json.loads((tmp_path / "r.json").read_text())
    assert {"parent", "stray", "commit-count"} <= {f["key"] for f in rep["findings"]}


def test_commit_message_is_scanned(tmp_path):
    _gh, pub = _github_and_pub(tmp_path)
    dest = clean_tree(tmp_path / "tree")
    sha = sn.commit(dest, str(pub), "refs/remotes/origin/main", f"built on {HOST}\n", *IDENT, None)
    rc = sc.main(["--git", str(pub), "--rev", sha, "--base", "refs/remotes/origin/main", "--site", str(site_file(tmp_path)),
                  "--inventory", str(inv_file(tmp_path)), "--gitleaks", "off", "--report", str(tmp_path / "r.json")])
    rep = json.loads((tmp_path / "r.json").read_text())
    assert rc == 1 and ("commit", "<commit message>", "site:host") in keys(rep)


# ------------------------------------------------------------------------------------------------ the real site rules
REAL_SITE = HERE / "github-site" / "site.json"


@pytest.mark.skipif(not REAL_SITE.is_file(), reason="maintainer-private site rules not present (public snapshot)")
def test_real_site_needles_fire_and_real_exclusions_hold(tmp_path, capsys):
    site = json.loads(REAL_SITE.read_text())
    root = clean_tree(tmp_path / "t")
    lits = [n["literal"] for n in site["needles"] if "literal" in n]
    for i, lit in enumerate(lits):
        write(root, {f"n{i}.md": f"text {lit.upper()} text\n"})
    rc = sc.main(["--dir", str(root), "--site", str(REAL_SITE), "--inventory", str(inv_file(tmp_path)),
                  "--gitleaks", "off", "--report", str(tmp_path / "r.json")])
    rep = json.loads((tmp_path / "r.json").read_text())
    hit = {f["path"] for f in rep["findings"] if f["scanner"] == "needles"}
    assert rc == 1 and hit == {f"n{i}.md" for i in range(len(lits))}
    out = capsys.readouterr().out
    assert not any(lit in out for lit in lits)
    rules = sn.Rules(site)
    for must in ("docs/ORCHESTRATION.md", "docs/REQ/done/x.md", "docs/SECRETS.md", "tools/publish/github-site/site.json"):
        assert rules.excluded(must), must
