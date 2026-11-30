"""REQ-0019: the private-avatar leak scanner (with negative controls)."""
import importlib.util
import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("avatar_leaks", HERE / "avatar_leaks.py")
al = importlib.util.module_from_spec(spec)
sys.modules["avatar_leaks"] = al
spec.loader.exec_module(al)

VRM = b"glTF" + bytes([2, 0, 0, 0]) + (64).to_bytes(4, "little") + b"x" * 52   # a (fake) glTF binary


def _stores(tmp: Path) -> Path:
    st = tmp / "state" / "avatars"
    (st / "extra").mkdir(parents=True)
    (st / "extra" / "vrm_test.vrm").write_bytes(VRM)
    r = tmp / "state" / "cache" / "renders" / "k1"
    r.mkdir(parents=True)
    (r / "meta.json").write_text('{"source": "vrm"}')
    (r / "front.png").write_bytes(b"\x89PNG untagged render of a vrm")   # older cache entry without the tag
    return tmp / "state"


def test_tag_hash_and_vrm_binary_are_found(tmp_path):
    stores = _stores(tmp_path)
    hashes = al.store_hashes([stores], memo=None)
    assert len(hashes) == 2
    pub = tmp_path / "public"
    pub.mkdir()
    (pub / "renamed.bin").write_bytes(VRM)                                     # a renamed copy of the VRM
    (pub / "copy.png").write_bytes(b"\x89PNG untagged render of a vrm")         # a copy of an old render
    (pub / "thumb.png").write_bytes(b"\x89PNG..." + al.PNG_NEEDLE + b"...")     # a tagged thumbnail
    (pub / "job.pdf").write_bytes(b"%PDF-1.4 /Keywords (" + al.PDF_NEEDLE + b")")
    (pub / "ok.png").write_bytes(b"\x89PNG stand-in render")                    # negative control
    hits = dict(al.scan_dir(pub, hashes))
    assert set(hits) == {"renamed.bin", "copy.png", "thumb.png", "job.pdf"}
    assert "identical" in hits["copy.png"] and "tag" in hits["thumb.png"]


def test_git_tree_allows_only_declared_public_vrm_files(tmp_path):
    repo = tmp_path / "repo"
    (repo / "content/students/mina/avatar").mkdir(parents=True)
    (repo / "content/students/rui/avatar").mkdir(parents=True)
    (repo / "content/students/mina/student.yaml").write_text("schema: 1\nid: mina\navatar:\n  source: vrm_file\n  file: avatar/a.vrm\n  public: true\n")
    (repo / "content/students/mina/avatar/a.vrm").write_bytes(VRM + b"mina")
    (repo / "content/students/rui/student.yaml").write_text("schema: 1\nid: rui\navatar:\n  source: vrm_private\n")
    (repo / "content/students/rui/avatar/b.vrm").write_bytes(VRM + b"rui")
    (repo / "docs.md").write_text("plain text")
    for c in (["init", "-q"], ["add", "-A"], ["-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-qm", "x"]):
        subprocess.run(["git", "-C", str(repo), *c], check=True)
    hits = al.scan_git(str(repo), "HEAD", set())
    assert [n for n, _ in hits] == ["content/students/rui/avatar/b.vrm"]


def test_the_scanner_source_does_not_flag_itself():
    data = (HERE / "avatar_leaks.py").read_bytes()
    assert al.check("avatar_leaks.py", data, set()) == []
    prov = HERE.parents[1] / "vision" / "tensei_vision" / "prism" / "provenance.py"
    assert al.check("provenance.py", prov.read_bytes(), set()) == []


def test_cli_exit_code(tmp_path):
    stores = _stores(tmp_path)
    pub = tmp_path / "pub"
    pub.mkdir()
    (pub / "x.png").write_bytes(b"clean")
    assert al.main(["--stores", str(stores), "--dir", str(pub)]) == 0
    (pub / "y.vrm").write_bytes(VRM)
    assert al.main(["--stores", str(stores), "--dir", str(pub)]) == 1
