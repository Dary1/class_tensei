"""REQ-0018 character prism pipeline: net + fold simulation, packer (optimality), ids/poses, PDF checks, raster and
physical round trips. Uses the placeholder renderer (no GPU); the Unity bake is covered by the Unity PlayMode suite
`prism_bake` and by tools/prism/ci.sh when a player build is present."""
import copy
import json
import shutil
import subprocess
import sys
from pathlib import Path

import numpy as np
import pytest

from tensei_vision.prism import compose, net, pack, units, verify, views

pytestmark = pytest.mark.prism
# the raster checks and the CLI previews rasterise PDFs with poppler's pdftoppm (a system tool, absent in a bare
# container): without it those tests skip with this reason instead of failing (REQ-0024)
needs_pdftoppm = pytest.mark.skipif(shutil.which("pdftoppm") is None, reason="needs pdftoppm (poppler-utils) to rasterise PDFs")
REPO = Path(__file__).resolve().parents[2]


# ------------------------------------------------------------------ net and fold
def test_fold_simulation_proves_the_physical_piece():
    assert net.check_fold(net.NET, views.VIEWS) == []
    rep = verify.fold_report()
    assert rep["ok"], rep


def test_fold_detects_a_wrong_strip_order():
    """Negative control: swapping two walls' art (or the view frames) must be caught."""
    bad = dict(views.VIEWS)
    bad["left"], bad["right"] = views.VIEWS["right"], views.VIEWS["left"]
    errs = net.check_fold(net.NET, bad)
    assert any("left" in e for e in errs) and any("right" in e for e in errs)


def test_view_frames_and_marker_direction():
    assert views.view_frames_ok()
    T = net.fold()
    # marker top edge (net -y on the top face) points to the piece BACK (vision-interface §1.2, spec 5.4)
    assert np.allclose(net.dir3d(T["top"], (0, -1)), -net.FRONT)


def test_net_dimensions():
    n = net.NET
    for side in net.STRIP:
        x, y, w, h = n.slots[side]
        assert (w, h) == (30.0, 100.0)
    assert n.top[2:] == (30.0, 30.0)
    mx, my, ms, _ = n.marker
    assert ms == 20.0 and mx - n.top[0] == 5.0 and my - n.top[1] == 5.0
    assert (n.width, n.height) == (128.0, 138.0)
    assert all(k == "mountain" for _, _, k in n.folds) and len(n.folds) == 8


@pytest.mark.parametrize("rot", [0, 1, 2, 3])
def test_placements_are_rigid_and_never_mirrored(rot):
    M = net.placement_matrix(rot, 12.0, 7.0)
    assert np.isclose(np.linalg.det(M[:2, :2]), 1.0)
    p = net.apply(M, net.NET.outline)
    w, h = net.rotated_size(rot)
    assert np.isclose(p[:, 0].min(), 12.0) and np.isclose(p[:, 1].min(), 7.0)
    assert np.isclose(p[:, 0].max() - 12.0, w) and np.isclose(p[:, 1].max() - 7.0, h)


# ------------------------------------------------------------------ packing
@pytest.mark.parametrize("orientation", ["portrait", "landscape"])
def test_three_per_sheet_and_four_proven_impossible(orientation):
    p = pack.plan_sheet(5.0, 3.0, orientation)
    assert p.capacity == 3
    assert pack.check_layout(p) == []
    assert p.info is not None and p.info[2] >= pack.INFO_MIN[0] and p.info[3] >= pack.INFO_MIN[1]
    W, H = (200.0, 287.0) if orientation == "portrait" else (287.0, 200.0)
    assert pack.proves_no_fit(4, W, H)


def test_relaxation_is_sound():
    """The proof's relaxation must accept what the packer places (else 'impossible' would mean nothing)."""
    assert not pack.proves_no_fit(3, 200.0, 287.0)
    assert not pack.proves_no_fit(2, 200.0, 287.0)


def test_sheet_counts():
    assert pack.plan_job(25)["sheets"] == 9 and pack.plan_job(25)["pages"] == 9      # guide in the last sheet's space
    assert pack.plan_job(4)["sheets"] == 2 and pack.plan_job(4)["pages"] == 2
    assert pack.plan_job(2)["pages"] == 2                                            # 1 sheet + guide page
    assert pack.plan_job(3, guide=False)["pages"] == 1
    assert pack.plan_job(6, share_cuts=False)["per_sheet"] == 2


def test_other_margins_stay_valid():
    p = pack.plan_sheet(8.0, 4.0, "portrait")
    assert pack.check_layout(p) == [] and p.capacity >= 2


# ------------------------------------------------------------------ ids and poses
def _units(n=6):
    return [{"id": f"s{k:02d}", "display_name": f"N{k}", "marker_id": k, "vrm": None, "pose": units.canonical_pose(None)}
            for k in range(n)]


def test_parse_ids():
    u = _units(10)
    sel, errs = units.parse_ids("1, 3、5-7 s09", u)
    assert errs == [] and [x["marker_id"] for x in sel] == [1, 3, 5, 6, 7, 9]
    sel, errs = units.parse_ids("all", u)
    assert len(sel) == 10 and not errs
    sel, errs = units.parse_ids("全員", u)
    assert len(sel) == 10
    _, errs = units.parse_ids("12, 9-8, x!, zz", u)
    assert any("12" in e for e in errs) and any("小さい番号" in e for e in errs) and any("読めません" in e for e in errs) \
        and any("zz" in e for e in errs)
    _, errs = units.parse_ids("  ", u)
    assert errs


def test_pose_canonical_and_hash():
    a = units.canonical_pose({"preset": "wave", "bones": {"head": [1, 2.04, 3]}})
    assert a == {"preset": "wave", "expression": "neutral", "bones": {"head": [1.0, 2.0, 3.0]}}
    assert units.pose_hash({"preset": "wave", "bones": {"head": [1, 2, 3]}}) == units.pose_hash(a)
    assert units.pose_hash(None) != units.pose_hash({"preset": "cheer"})
    for bad in ({"preset": "fly"}, {"bones": {"hips": [0, 0, 0]}}, {"bones": {"head": [0, 0, 181]}}, {"colour": 1}):
        with pytest.raises(units.PoseError):
            units.canonical_pose(bad)


def test_fixture_units_have_poses():
    u = units.fixture_units(REPO / "tests/fixtures/class25/roster.yaml", REPO / "content/students")
    assert len(u) == 25
    assert {x["pose"]["preset"] for x in u} == {"stand", "wave", "point", "cheer"}
    assert all(x["display_name"] for x in u)


# ------------------------------------------------------------------ PDF
@pytest.fixture(scope="module")
def job(tmp_path_factory):
    d = tmp_path_factory.mktemp("prism")
    pcs = []
    for k in range(7):  # 3 + 3 + 1: every slot of the sheet and a partly filled last sheet with the guide
        v = views.placeholder_views(k + 1, 300, 2, label=f"u{k}")
        pcs.append(compose.Piece(f"u{k}", f"ユニット{k}", k * 3, {s: views.prepare_art(v[s], 300) for s in v}))
    lay = compose.compose(pcs, d / "job.pdf")
    return d / "job.pdf", lay


def test_pdf_checks(job):
    pdf, lay = job
    rep = verify.check_pdf(pdf, lay)
    assert rep["ok"], rep["errors"][:10]
    assert rep["stats"]["pieces"] == 7
    for m in rep["stats"]["markers"]:
        assert all(abs(s - 20.0) <= 0.1 for s in m["side_mm"])
        assert all(abs(q - 5.0) <= 0.1 for q in m["quiet_mm"])
    rots = {p["slot"]["rot"] for pg in lay["pages"] for p in pg["pieces"]}
    assert len(rots) >= 3  # several placement orientations are exercised
    assert lay["page_count"] == 3 and lay["pages"][-1]["guide"] is not None


@needs_pdftoppm
def test_pdf_check_catches_tampering(job):
    """Negative controls: a layout that claims another placement (the art would be rotated/mirrored relative to it)
    and a swapped marker id must fail."""
    pdf, lay = job
    bad = copy.deepcopy(lay)
    p = bad["pages"][0]["pieces"][0]
    s = p["slot"]
    M = net.placement_matrix((s["rot"] + 2) % 4, s["x"], s["y"])
    p["matrix"] = M.tolist()
    assert not verify.check_pdf(pdf, bad)["ok"]
    bad2 = copy.deepcopy(lay)
    a, b = bad2["pages"][0]["pieces"][0], bad2["pages"][0]["pieces"][1]
    a["marker_id"], b["marker_id"] = b["marker_id"], a["marker_id"]
    assert not verify.raster_roundtrip(pdf, bad2)["ok"]


@needs_pdftoppm
def test_raster_roundtrip(job):
    pdf, lay = job
    r = verify.raster_roundtrip(pdf, lay)
    assert r["ok"], r["errors"]
    assert all(abs(x["up_error_deg"]) < 1.0 for x in r["pieces"])


@needs_pdftoppm
def test_physical_roundtrip(job, tmp_path):
    pdf, lay = job
    r = verify.physical_roundtrip(pdf, lay, out_dir=tmp_path, frames=3)
    assert r["ok"], json.dumps(r, default=str)[:2000]
    assert {c["height_mm"] for c in r["cameras"]} == {800.0, 860.0}


def test_cli_rejects_bad_ids(tmp_path):
    u = tmp_path / "u.json"
    units.write_units(_units(3), u)
    r = subprocess.run([sys.executable, "-m", "tensei_vision.prism", "plan", "--units", str(u), "--ids", "0,7"],
                       capture_output=True, text=True, cwd=REPO / "vision")
    assert r.returncode == 2
    res = json.loads(r.stdout.strip().splitlines()[-1][len("RESULT "):])
    assert not res["ok"] and "7" in res["errors"][0]


# ------------------------------------------------------------------ REQ-0019: private avatars
@needs_pdftoppm
def test_private_units_are_tagged_and_unusable_ones_left_out(tmp_path):
    from tensei_vision.prism import provenance, render
    vrm = tmp_path / "a.vrm"
    vrm.write_bytes(b"glTF" + bytes(60))
    us = _units(3)
    us[0]["vrm"] = str(vrm)                                   # a private VRM (placeholder renderer ignores the model)
    us[2]["unavailable"] = "VRMファイルがありません"
    u = tmp_path / "u.json"
    units.write_units(us, u)
    ents = render.render_units([units.load_units(u)[0]], "placeholder", tmp_path / "cache")
    e = ents["s00"]
    assert e["meta"]["private"] and all(provenance.is_tagged(p) for p in list(e["art"].values()) + [e["face"]])
    out = tmp_path / "job.pdf"
    r = subprocess.run([sys.executable, "-m", "tensei_vision.prism", "make", "--units", str(u), "--ids", "all", "--out",
                        str(out), "--renderer", "placeholder", "--cache", str(tmp_path / "cache"), "--previews", str(tmp_path / "pv"),
                        "--faces-dir", str(tmp_path / "faces")], capture_output=True, text=True, cwd=REPO / "vision")
    res = json.loads(r.stdout.strip().splitlines()[-1][len("RESULT "):])
    assert res["ok"] and res["pieces"] == ["s00", "s01"], res
    assert any("s02" in w and "除きました" in w for w in res["warnings"])
    assert provenance.is_tagged(out) and all(provenance.is_tagged(p) for p in res["previews"])
    assert provenance.is_tagged(tmp_path / "faces" / "s00.png") and not provenance.is_tagged(tmp_path / "faces" / "s01.png")
    r = subprocess.run([sys.executable, "-m", "tensei_vision.prism", "plan", "--units", str(u), "--ids", "2"],
                       capture_output=True, text=True, cwd=REPO / "vision")
    assert r.returncode == 2                                    # only an unusable unit selected: nothing to print
