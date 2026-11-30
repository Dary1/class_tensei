"""Checks of a produced prism PDF (REQ-0018 verification).

1. `check_pdf`: parse the PDF itself — A4 exactly, every marker's printed side 20.0 mm and its 5.0 mm white quiet
   zone (±0.1 mm), no ink in the quiet zone except the cut/fold line on the face edge, nothing in the printer margin,
   nets not overlapping (gap kept, shared cut lines only strip-to-strip), cut outline and fold lines present, the four
   wall images placed upright and unmirrored on their walls for every placement orientation, resolution >= 300 dpi,
   labels present.
2. `raster_roundtrip`: rasterise every page (pdftoppm, 300 dpi), run the project's marker detector on each top face:
   id, printed size and the marker's up direction (must point away from the front wall's hinge = the piece back).
3. `physical_roundtrip`: fold every printed net virtually (textures sampled from the rasterised page through the fold
   transforms of `net.fold`), stand the assembled pieces on the simulated board, render them with the camera model at
   the ratified heights (95° lens 80 cm, 88° lens 86 cm) and run the vision pipeline: id, position and heading against
   the existing targets; the reference heading comes from the folded FRONT WALL (the art), not from the marker.
"""
from __future__ import annotations

import json
import math
import subprocess
import tempfile
from pathlib import Path

import cv2
import numpy as np

from ..geometry import FACE_MM, MARKER_MM, heading_diff, heading_from_front
from . import net as N
from .net import NET, STRIP, apply
from .pack import SheetPlan, Slot, check_layout
from .pdfscan import scan_pdf

TOL = 0.1  # mm


def _inv(M):
    return np.linalg.inv(np.asarray(M, float))


def check_pdf(pdf: Path, layout: dict | None = None) -> dict:
    pdf = Path(pdf)
    layout = layout or json.loads(Path(str(pdf) + ".layout.json").read_text(encoding="utf-8"))
    from pypdf import PdfReader
    reader = PdfReader(str(pdf))
    pages = scan_pdf(pdf)
    errs, checks = [], 0
    m = layout["margin"]
    stats = {"markers": [], "pieces": 0, "pages": len(pages)}
    if len(pages) != len(layout["pages"]):
        errs.append(f"{len(pages)} pages, layout says {len(layout['pages'])}")
    for pi, ((painted, (pw, ph)), lp) in enumerate(zip(pages, layout["pages"])):
        checks += 1
        if not ((abs(pw - 210) < 0.01 and abs(ph - 297) < 0.01) or (abs(pw - 297) < 0.01 and abs(ph - 210) < 0.01)):
            errs.append(f"page {pi + 1}: {pw:.2f} x {ph:.2f} mm is not A4")
        # nothing inside the printer margin
        def outside(x, y, pad=0.0, eps=0.005):  # eps: number precision of the PDF content stream
            return x < m - pad - eps or y < m - pad - eps or x > pw - m + pad + eps or y > ph - m + pad + eps
        for f in painted.fills:
            if any(outside(x, y) for x, y in f["poly"]):
                errs.append(f"page {pi + 1}: filled area inside the printer margin at {np.round(f['poly'][0], 2)}")
                break
        # lines: the centre line stays out of the margin; a cut line on the margin edge may put at most half its
        # width (<= 0.15 mm) of ink into it (the 3-per-sheet layout uses the full 200 mm between 5 mm margins)
        for s in painted.strokes:
            hw = s["width"] / 2
            if any(outside(x, y) for x, y in (s["a"], s["b"])) or (hw > 0.15 and any(outside(x, y, -hw) for x, y in (s["a"], s["b"]))):
                errs.append(f"page {pi + 1}: line inside the printer margin at {np.round(s['a'], 2)}")
                break
        for im in painted.images:
            if any(outside(x, y) for x, y in im["corners"]):
                errs.append(f"page {pi + 1}: image inside the printer margin")
        for t in painted.texts:
            if outside(*t["origin"]):
                errs.append(f"page {pi + 1}: text inside the printer margin at {np.round(t['origin'], 2)}")
        if lp["kind"] != "sheet":
            continue
        text = reader.pages[pi].extract_text() or ""
        # layout geometry (exact polygons) incl. the gap / shared-cut rule
        plan = SheetPlan(tuple(lp["paper"]), layout["orientation"], m, layout["gap"], layout.get("share_cuts", True),
                         [Slot(p["slot"]["rot"], p["slot"]["x"], p["slot"]["y"]) for p in lp["pieces"]])
        for e in check_layout(plan):
            errs.append(f"page {pi + 1}: {e}")
        images = list(painted.images)
        for p in lp["pieces"]:
            stats["pieces"] += 1
            Mi = _inv(p["matrix"])
            tag = f"page {pi + 1} {p['id']}"
            # --- marker: black fills inside the top face, in net coordinates
            tx, ty, tw, th = NET.top
            cells = []
            other_ink = []
            for f in painted.fills:
                q = apply(Mi, f["poly"])
                if q[:, 0].min() >= tx - 1e-6 and q[:, 0].max() <= tx + tw + 1e-6 and q[:, 1].min() >= ty - 1e-6 and q[:, 1].max() <= ty + th + 1e-6:
                    (cells if (f["grey"] == 0.0) else other_ink).append(q)
            if not cells:
                errs.append(f"{tag}: no marker on the top face")
                continue
            allp = np.vstack(cells)
            x0, y0 = allp.min(axis=0)
            x1, y1 = allp.max(axis=0)
            side_x, side_y = x1 - x0, y1 - y0
            qz = [x0 - tx, tx + tw - x1, y0 - ty, ty + th - y1]
            stats["markers"].append({"id": p["id"], "side_mm": [round(side_x, 4), round(side_y, 4)], "quiet_mm": [round(v, 4) for v in qz]})
            checks += 1
            if abs(side_x - MARKER_MM) > TOL or abs(side_y - MARKER_MM) > TOL:
                errs.append(f"{tag}: marker side {side_x:.3f} x {side_y:.3f} mm (spec {MARKER_MM})")
            q0 = (FACE_MM - MARKER_MM) / 2
            if any(abs(v - q0) > TOL for v in qz):
                errs.append(f"{tag}: quiet zone {np.round(qz, 3)} mm (spec {q0})")
            if other_ink:
                errs.append(f"{tag}: non-black ink inside the top face")
            # strokes inside the top face: only on its edges (cut/fold lines), never into the quiet zone beyond the line
            for s in painted.strokes:
                a, b = apply(Mi, [s["a"], s["b"]])
                mid = (a + b) / 2
                if tx + 0.3 < mid[0] < tx + tw - 0.3 and ty + 0.3 < mid[1] < ty + th - 0.3:
                    errs.append(f"{tag}: line drawn across the top face / quiet zone")
                    break
                on_edge = min(abs(mid[0] - tx), abs(mid[0] - tx - tw), abs(mid[1] - ty), abs(mid[1] - ty - th)) < 1e-3
                if on_edge and s["width"] / 2 > 0.15:
                    errs.append(f"{tag}: edge line {s['width']:.2f} mm reaches more than 0.15 mm into the quiet zone")
                    break
            for t in painted.texts:
                o = apply(Mi, [t["origin"]])[0]
                if tx - 0.5 < o[0] < tx + tw + 0.5 and ty - 0.5 < o[1] < ty + th + 0.5:
                    errs.append(f"{tag}: text on the top face")
            # --- wall images: upright, not mirrored, exactly on their wall, >= 300 dpi
            for side in STRIP:
                sx, sy, sw, sh = NET.slots[side]
                want = np.array([(sx, sy + sh), (sx + sw, sy + sh), (sx + sw, sy), (sx, sy)])  # unit (0,0),(1,0),(1,1),(0,1)
                hit = None
                for im in images:
                    q = apply(Mi, im["corners"])
                    if np.max(np.abs(q - want)) < 0.01:
                        hit = im
                        break
                checks += 1
                if hit is None:
                    errs.append(f"{tag}: {side} image not found upright on its wall (rotated, mirrored or misplaced)")
                else:
                    images.remove(hit)
            apx = p.get("art_px", [0, 0])
            if apx[0] / (FACE_MM / 25.4) < 299.5:
                errs.append(f"{tag}: wall art only {apx[0] / (FACE_MM / 25.4):.0f} dpi")
            # --- cut outline and folds present
            segs = [(apply(Mi, [s["a"]])[0], apply(Mi, [s["b"]])[0], s) for s in painted.strokes]
            outline = NET.outline
            for a, b in zip(outline, outline[1:] + outline[:1]):
                checks += 1
                if not _has_seg(segs, a, b, dashed=False):
                    errs.append(f"{tag}: cut line {a}-{b} missing")
            for a, b, _ in NET.folds:
                checks += 1
                if not _has_seg(segs, a, b, dashed=True):
                    errs.append(f"{tag}: fold line {a}-{b} missing")
            # --- labels
            checks += 1
            compact = text.replace(" ", "").replace("\n", "")
            for need in (p["id"], f"マーカー{p['marker_id']}", p["display_name"].replace(" ", "")):
                if need not in compact:
                    errs.append(f"{tag}: label {need!r} not found in the page text")
    return {"ok": not errs, "errors": errs, "checks": checks, "stats": stats}


def _has_seg(segs, a, b, dashed: bool) -> bool:
    a, b = np.asarray(a, float), np.asarray(b, float)
    for u, v, s in segs:
        if bool(s["dash"]) != dashed:
            continue
        if (np.linalg.norm(u - a) < 0.01 and np.linalg.norm(v - b) < 0.01) or (np.linalg.norm(u - b) < 0.01 and np.linalg.norm(v - a) < 0.01):
            return True
    return False


# ------------------------------------------------------------------ raster
def rasterise(pdf: Path, dpi: int, out_dir: Path) -> list[Path]:
    out_dir.mkdir(parents=True, exist_ok=True)
    subprocess.run(["pdftoppm", "-r", str(dpi), "-png", str(pdf), str(out_dir / "page")], check=True)
    return sorted(out_dir.glob("page-*.png"), key=lambda p: int(p.stem.split("-")[-1]))


def raster_roundtrip(pdf: Path, layout: dict | None = None, dpi: int = 300, work: Path | None = None) -> dict:
    from ..detect import Detector
    pdf = Path(pdf)
    layout = layout or json.loads(Path(str(pdf) + ".layout.json").read_text(encoding="utf-8"))
    work = Path(work or tempfile.mkdtemp(prefix="prism-raster-"))
    pngs = rasterise(pdf, dpi, work)
    det = Detector()
    px = dpi / 25.4
    res, errs = [], []
    for lp, png in zip(layout["pages"], pngs):
        if lp["kind"] != "sheet":
            continue
        img = cv2.imread(str(png))
        for p in lp["pieces"]:
            M = np.asarray(p["matrix"])
            top = np.asarray(p["top"])
            x0, y0 = (top.min(axis=0) - 6) * px
            x1, y1 = (top.max(axis=0) + 6) * px
            crop = img[max(0, int(y0)):int(y1), max(0, int(x0)):int(x1)]
            # the detector bounds the marker perimeter by the frame size (camera frames): put the crop on a
            # 1600 px paper-white canvas, as if this face were one piece in a frame
            canvas = np.full((1600, 1600, 3), 255, np.uint8)
            canvas[:crop.shape[0], :crop.shape[1]] = crop
            d = det.detect(canvas)
            r = {"id": p["id"], "marker_id": p["marker_id"], "detected": [o.id for o in d.pieces]}
            if len(d.pieces) != 1 or d.pieces[0].id != p["marker_id"]:
                errs.append(f"page {lp['index'] + 1} {p['id']}: detected {r['detected']}, expected [{p['marker_id']}]")
                res.append(r)
                continue
            c = d.pieces[0].corners / px  # mm in the crop frame
            sides = [np.linalg.norm(c[i] - c[(i + 1) % 4]) for i in range(4)]
            up = (c[0] + c[1]) / 2 - (c[3] + c[2]) / 2
            want = M[:2, :2] @ np.array([0.0, -1.0])        # net -y on the top face = toward the piece back
            ang = math.degrees(math.atan2(up[0] * want[1] - up[1] * want[0], up @ want))
            r.update({"side_mm": [round(s, 3) for s in sides], "up_error_deg": round(ang, 3)})
            if max(abs(s - MARKER_MM) for s in sides) > 0.25:
                errs.append(f"{p['id']}: rasterised marker side {np.round(sides, 3)} mm")
            if abs(ang) > 1.0:
                errs.append(f"{p['id']}: marker up direction off by {ang:.2f}° (must point to the piece back)")
            res.append(r)
    return {"ok": not errs, "errors": errs, "pieces": res, "dpi": dpi, "pages_dir": str(work)}


# ------------------------------------------------------------------ physical round trip (virtual fold + camera)
def _face_texture(sheet_img: np.ndarray, px_per_mm: float, M_place: np.ndarray, T_face: np.ndarray, A, t,
                  centre, axes, half, ax: int, sg: int, u_ax: int, v_ax: int, n=192, linear=True):
    """Texture for the box face (ax, sg): every texel's 3-D point on the folded piece -> net -> sheet -> raster."""
    from ..sim.render import srgb_to_linear
    from ..sim.scene import INK, PAPER
    us = (np.arange(n) + 0.5) / n
    U, V = np.meshgrid(us, us)
    loc = np.zeros((n, n, 3))
    loc[..., ax] = sg * half[ax]
    loc[..., u_ax] = (2 * U - 1) * half[u_ax]
    loc[..., v_ax] = (2 * V - 1) * half[v_ax]
    Pb = centre[None, None] + loc @ axes                      # board frame
    Pf = (Pb - t) @ np.linalg.inv(A).T                        # folded frame
    Tinv = np.linalg.inv(T_face)
    Pn = np.concatenate([Pf, np.ones((n, n, 1))], axis=2) @ Tinv.T  # embedded flat net (x, -y, 0)
    netxy = np.stack([Pn[..., 0], -Pn[..., 1]], axis=-1)
    sheet = netxy @ M_place[:2, :2].T + M_place[:2, 2]
    mx = (sheet[..., 0] * px_per_mm - 0.5).astype(np.float32)
    my = (sheet[..., 1] * px_per_mm - 0.5).astype(np.float32)
    tex = cv2.remap(sheet_img, mx, my, cv2.INTER_LINEAR, borderMode=cv2.BORDER_REPLICATE)
    lin = srgb_to_linear(tex) if linear else tex.astype(np.float32) / 255
    return (INK + (PAPER - INK) * lin).astype(np.float32)


def folded_box(sheet_img, px_per_mm, M_place, cx, cy, heading, base_z, tag=""):
    """A Box for the renderer: the printed net folded into the prism standing at (cx, cy) with its FRONT WALL facing
    `heading`. The walls/top textures are taken from the printed sheet through the fold transforms."""
    from ..sim.render import Box, Face
    T = N.fold(NET)
    A, t = N.piece_frame_to_board(cx, cy, heading, base_z)
    half = np.array([FACE_MM / 2, FACE_MM / 2, N.H / 2])
    left_b, up_b, front_b = A[:, 0], A[:, 1], A[:, 2]
    axes = np.array([left_b, front_b, up_b])  # box axes 0: left, 1: front, 2: up
    centre = A @ np.array([N.X_FRONT + FACE_MM / 2, -(N.Y0 + N.H / 2), -FACE_MM / 2]) + t
    faces = {}
    walls = {(0, 1): "left", (0, -1): "right", (1, 1): "front", (1, -1): "back", (2, 1): "top"}
    for (ax, sg), name in walls.items():
        u_ax, v_ax = [k for k in range(3) if k != ax]
        tex = _face_texture(sheet_img, px_per_mm, M_place, T[name], A, t, centre, axes, half, ax, sg, u_ax, v_ax,
                            n=256 if name == "top" else 160)
        faces[(ax, sg)] = Face(tex, u_ax, 1.0, v_ax, 1.0)
    return Box(centre, axes, half, faces, (0.6, 0.6, 0.6), tag=tag)


def physical_roundtrip(pdf: Path, layout: dict | None = None, out_dir: Path | None = None, seed: int = 5,
                       cams=(("cam95", 800.0), ("cam88", 860.0)), frames: int = 4, sheet_t: float = 3.0,
                       piece_top_cfg: float = 104.0, dpi: int = 300) -> dict:
    """Fold every printed piece, place them on the board, scan with the vision pipeline. The paper prism has no felt:
    its top is at 100 mm + sheet; the vision config keeps the default `piece_top_mm` (104) to show the tolerance."""
    from ..detect import Detector
    from ..geometry import Geometry
    from ..scan import ScanAccumulator
    from ..sim.evaluate import TARGETS, annotate, renderer_for, score
    from ..sim.scenarios import BOARD_MM, SCENARIOS, build, cv2_rot
    from ..sim.render import Scene
    from ..sim.scene import PieceGT
    from ..geometry import Pose
    pdf = Path(pdf)
    layout = layout or json.loads(Path(str(pdf) + ".layout.json").read_text(encoding="utf-8"))
    work = Path(out_dir or tempfile.mkdtemp(prefix="prism-phys-"))
    pngs = rasterise(pdf, dpi, work / "pages")
    px = dpi / 25.4
    pieces = []
    for lp, png in zip(layout["pages"], pngs):
        if lp["kind"] != "sheet":
            continue
        img = cv2.imread(str(png))  # BGR, like every texture of the simulator
        for p in lp["pieces"]:
            pieces.append((img, np.asarray(p["matrix"]), p))
    n = len(pieces)
    report = {"pieces": n, "cameras": [], "ok": True}
    for cam_name, height in cams:
        sc = SCENARIOS["nominal_95" if cam_name == "cam95" else "nominal_88"]
        from dataclasses import replace
        # positions and headings from the simulator's own placement rules (buildable area, fiducial tiles kept free,
        # pieces apart) — the same for both cameras
        sc = replace(sc, height=height, n_pieces=n, frames=frames, name=sc.name)
        st = build(sc, seed)
        places = [(g.x, g.y, g.heading) for g in st.pieces[:n]]
        boxes, gts = [], []
        for (img, M, p), (x, y, h) in zip(pieces, places):
            boxes.append(folded_box(img, px, M, x, y, h, sheet_t, tag=p["id"]))  # paper prism, no felt: bottom on the cover sheet
            gts.append(PieceGT(int(p["marker_id"]), x, y, h))
        st.pieces = gts
        st.expected_ids = sorted(g.id for g in gts)
        r = renderer_for(cam_name)
        geo = Geometry(piece_top_mm=piece_top_cfg, sheet_thickness_mm=sc.sheet_t, sheet_index=sc.sheet_n, camera_height_mm=height)
        acc = ScanAccumulator(st.intr_true, geo)
        det = Detector()
        first = None
        frng = np.random.default_rng(seed + 7)
        for k in range(frames):
            C = st.pose0.centre + frng.normal(0, sc.vibration_mm, 3)
            dR = cv2_rot(frng.normal(0, sc.vibration_deg, 3))
            R = dR @ st.pose0.R
            pose = Pose(R, -R @ C)
            frame = r.render(Scene(st.screen, boxes, [], st.lighting), pose, st.pipe, frng)
            acc.add(det.detect(frame))
            if first is None:
                first = (frame, pose)
        res = acc.finalize(st.expected_ids, debug=True, duration_s=None)
        sres = score(st, res, gts)
        errs_mm = [e["ray_plane"] for e in sres["errors_mm"] if "ray_plane" in e]
        heads = [e["heading"] for e in sres["errors_mm"]]
        entry = {"camera": cam_name, "height_mm": height, "ok": bool(res["ok"]), "error_code": res["error_code"],
                 "found": sres["tp"], "expected": n, "missed": sres["missed_ids"], "false": sres["false_ids"],
                 "pos_p95_mm": round(float(np.percentile(errs_mm, 95)), 3) if errs_mm else None,
                 "pos_max_mm": round(float(max(errs_mm)), 3) if errs_mm else None,
                 "heading_p95_deg": round(float(np.percentile(heads, 95)), 3) if heads else None,
                 "heading_max_deg": round(float(max(heads)), 3) if heads else None,
                 "per_piece": [{"id": e["id"], "dist_c": e["dist_c"], "gt": e["gt"], "pos_mm": e.get("ray_plane"),
                                "heading_deg": e["heading"]} for e in sres["errors_mm"]]}
        entry["pass"] = bool(entry["ok"] and entry["found"] == n and not entry["false"]
                             and entry["pos_p95_mm"] is not None and entry["pos_p95_mm"] <= TARGETS["pos_p95_mm"]
                             and entry["pos_max_mm"] <= TARGETS["pos_max_mm"] and entry["heading_p95_deg"] <= TARGETS["heading_p95_deg"])
        if first is not None:
            f = work / f"frame_{cam_name}_{int(height)}.jpg"
            cv2.imwrite(str(f), annotate(first[0], res, st, gts, st.intr_true, first[1]), [cv2.IMWRITE_JPEG_QUALITY, 85])
            entry["frame"] = str(f)
        report["cameras"].append(entry)
        report["ok"] &= entry["pass"]
    report["targets"] = {k: TARGETS[k] for k in ("pos_p95_mm", "pos_max_mm", "heading_p95_deg")}
    report["work"] = str(work)
    return report


def fold_report() -> dict:
    """The fold simulation for the net and each placement orientation used by the packer (rotation is a rigid motion
    of the cut-out net; checked by mapping through each placement and back)."""
    from .views import VIEWS
    out = {"net": N.check_fold(NET, VIEWS)}
    for rot in range(4):
        M = N.placement_matrix(rot, 10.0, 10.0)
        back = apply(np.linalg.inv(M), apply(M, NET.outline))
        e = [] if np.allclose(back, NET.outline) and np.linalg.det(M[:2, :2]) > 0 else [f"rotation {rot} not rigid"]
        out[f"rot{rot * 90}"] = e
    out["ok"] = not any(out[k] for k in out if k != "ok")
    return out
