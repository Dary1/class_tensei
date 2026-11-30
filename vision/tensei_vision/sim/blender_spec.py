"""Independent validation set: scene specs + textures for Blender (Cycles), and their evaluation.

python -m tensei_vision.sim.blender_spec make --out DIR      # specs/textures (run anywhere with cv2)
blender -b --factory-startup --python vision/blender/render_scenes.py -- DIR   # renders (Windows GPU)
python -m tensei_vision.sim.blender_spec eval --dir DIR --out OUT    # calibrate + evaluate + report

Board frame -> Blender world: X = x/1000, Y = -y/1000, Z = -z/1000 (metres, Z up).
The Blender lens is a fisheye-polynomial camera (a model OpenCV does not have), so the 5-parameter
calibration fitted from the rendered calibration views is genuinely tested.
"""
from __future__ import annotations

import argparse
import json
import math
import time
from pathlib import Path

import cv2
import numpy as np

from .. import calib
from .. import fiducials as F
from ..geometry import BOARD_PX, FACE_MM, PIECE_HEIGHT_MM, PITCH_MM, Pose, front_from_heading
from .scene import PieceGT, bright_game_board, marker_top_texture, side_texture

BOARD_MM = BOARD_PX * PITCH_MM
FELT = 1.0

# fisheye-polynomial lenses: theta(r) = k1 r + k3 r^3 (r in mm on a 7.68 x 4.32 mm sensor, 2 um pixels)
LENSES = {
    # the true diagonal field (incl. distortion) is 95 / 88 deg, like a datasheet value
    "lens95": {"sensor_mm": [7.68, 4.32], "f_mm": 4.75, "corner_theta": math.radians(47.5)},
    "lens88": {"sensor_mm": [7.68, 4.32], "f_mm": 5.0, "corner_theta": math.radians(44.0)},
}
for _l in LENSES.values():
    rc = math.hypot(*_l["sensor_mm"]) / 2
    _l["k1"] = 1.0 / _l["f_mm"]
    _l["k3"] = (_l["corner_theta"] - _l["k1"] * rc) / rc ** 3


def _tex_png(arr_lin: np.ndarray, path: Path):
    """linear float albedo/emission (HxWx3 BGR) -> sRGB 8-bit PNG."""
    from .render import linear_to_srgb8
    cv2.imwrite(str(path), linear_to_srgb8(arr_lin))


def _box(centre, axes, half, faces, tag):
    return {"tag": tag, "centre": [float(v) for v in centre], "axes": np.asarray(axes, float).tolist(),
            "half": [float(v) for v in half], "faces": faces}


def piece_spec(g: PieceGT, base: float, tex_dir: Path) -> dict:
    top_name = f"top_{g.id:02d}_{abs(hash((g.marker_dx, g.marker_dy, g.marker_rot))) % 10000:04d}.png"
    if not (tex_dir / top_name).exists():
        _tex_png(marker_top_texture(g.id, g.marker_dx, g.marker_dy, g.marker_rot), tex_dir / top_name)
    sides = []
    for k in range(4):
        n = f"side_{g.id:02d}_{k}.png"
        if not (tex_dir / n).exists():
            _tex_png(side_texture(g.id, k), tex_dir / n)
        sides.append(n)
    fx, fy = front_from_heading(g.heading)
    up = np.array([-fx, -fy, 0.0])
    right = np.array([-up[1], up[0], 0.0])
    hf = FACE_MM / 2
    if g.upright:
        axes = [right, up, [0, 0, -1.0]]
        centre = [g.x, g.y, -(base + PIECE_HEIGHT_MM / 2)]
        faces = {"2,1": [top_name, 0, 1, 1, -1], "0,1": [sides[0], 1, 1, 2, -1], "0,-1": [sides[1], 1, -1, 2, -1],
                 "1,1": [sides[2], 0, -1, 2, -1], "1,-1": [sides[3], 0, 1, 2, -1]}
    else:
        axes = [right, [0, 0, -1.0], up]
        centre = [g.x, g.y, -(base + hf)]
        faces = {"2,1": [top_name, 0, 1, 1, -1], "1,1": [sides[0], 0, 1, 2, -1], "0,1": [sides[1], 1, 1, 2, -1],
                 "0,-1": [sides[2], 1, -1, 2, -1]}
    return _box(centre, axes, [hf, hf, PIECE_HEIGHT_MM / 2], faces, f"piece_{g.id}")


def cam_matrix_world(pose: Pose) -> list:
    """Blender camera-to-world rotation (3x3) for an OpenCV board->camera pose."""
    D = np.diag([1.0, -1.0, -1.0])
    return (D @ pose.R.T @ D).tolist()


def _place_random(rng, n, lo=24.0, min_d=43.0):
    pts = []
    while len(pts) < n:
        p = rng.uniform(lo, BOARD_MM - lo, 2)
        if all(np.hypot(*(p - q)) >= min_d for q in pts):
            pts.append(p)
    return pts


SCANS = [
    # name, lens, height, yaw, tilt(x,y), offset, placement, n, lux, cct, glare, arms, screen, sheet_t, expect, frames
    ("bl_nominal_a", "lens95", 780, 0, (0, 0), (0, 0), "random", 25, 500, 5000, False, False, "scan", 3.0, "ok", 4),
    ("bl_nominal_b_yaw90", "lens95", 780, 90, (0, 0), (0, 0), "random", 25, 500, 5000, False, False, "scan", 3.0, "ok", 3),
    ("bl_edges_corners", "lens95", 780, 0, (0, 0), (0, 0), "edges", 24, 500, 5000, False, False, "scan", 3.0, "ok", 3),
    ("bl_touching", "lens95", 780, 0, (0, 0), (0, 0), "touching", 25, 500, 5000, False, False, "scan", 3.0, "ok", 3),
    ("bl_mount_error", "lens95", 790, 1.5, (1.2, -0.9), (15, -12), "random", 25, 500, 5000, False, False, "scan", 3.0, "ok", 3),
    ("bl_low_light_warm", "lens95", 780, 0, (0, 0), (0, 0), "random", 25, 150, 3000, False, False, "scan", 3.0, "ok", 3),
    ("bl_glare", "lens95", 780, 0, (0, 0), (0, 0), "random", 25, 500, 5000, True, False, "scan", 3.0, "ok", 3),
    ("bl_hands", "lens95", 780, 0, (0, 0), (0, 0), "random", 25, 500, 5000, False, True, "scan", 3.0, "ok", 3),
    ("bl_toppled_missing", "lens95", 780, 0, (0, 0), (0, 0), "toppled_missing", 25, 500, 5000, False, False, "scan", 3.0, "not_ok", 3),
    ("bl_bright_board", "lens95", 780, 0, (0, 0), (0, 0), "random", 25, 500, 5000, False, False, "bright", 3.0, "any", 3),
    ("bl_spec_height_edges", "lens95", 620, 0, (0, 0), (0, 0), "edges", 24, 500, 5000, False, False, "scan", 3.0, "any_error", 3),
    ("bl_acrylic_5mm", "lens95", 780, 0, (0, 0), (0, 0), "random", 25, 500, 5000, False, False, "scan", 5.0, "ok", 3),
    ("bl_lens88", "lens88", 840, 0, (0, 0), (0, 0), "random", 25, 500, 5000, False, False, "scan", 3.0, "ok", 3),
]


def make(out: Path, seed: int = 11):
    out.mkdir(parents=True, exist_ok=True)
    tex = out / "tex"
    tex.mkdir(exist_ok=True)
    # screens and calibration targets
    cv2.imwrite(str(tex / "screen_scan.png"), F.scan_screen(128))
    scr = np.zeros((2160, 3840, 3), np.uint8)
    scr[:, :BOARD_PX] = F.overlay_fiducials(bright_game_board())
    scr[:, BOARD_PX:] = (70, 50, 40)
    cv2.imwrite(str(tex / "screen_bright.png"), scr)
    cv2.imwrite(str(tex / "screen_dark.png"), np.full((2160, 3840), F.SCAN_BG, np.uint8))
    cv2.imwrite(str(tex / "screen_charuco.png"), calib.screen_target_image() // 2 + 8)
    a4 = calib.a4_board_image(10.0)
    cv2.imwrite(str(tex / "a4_charuco.png"), a4)
    rng = np.random.default_rng(seed)
    specs = []
    # calibration captures per lens: screen target + A4 target in many poses
    for lens, H in (("lens95", 780), ("lens88", 840)):
        pose = Pose.looking_down((BOARD_MM / 2, BOARD_MM / 2, -H))
        fr = [{"file": f"calib_{lens}_screen.jpg", "cam_pos_mm": pose.centre.tolist(), "cam_R": cam_matrix_world(pose),
               "boxes": [], "arms": []}]
        size = (calib.A4_SQUARES[0] * calib.A4_SQUARE_MM, calib.A4_SQUARES[1] * calib.A4_SQUARE_MM)
        spots = [(-0.36, -0.3), (0.36, -0.3), (0.36, 0.3), (-0.36, 0.3), (0, 0), (-0.2, 0), (0.2, 0), (0, -0.28),
                 (0, 0.28), (-0.4, 0), (0.4, 0), (-0.22, 0.2), (0.22, -0.2), (0.12, 0.12)]
        Wv = 2 * H * math.tan(math.radians(43))
        Hv = 2 * H * math.tan(math.radians(26))
        for k, (sx, sy) in enumerate(spots):
            zl = rng.uniform(60, 320)
            sc = (H - zl) / H
            c = [BOARD_MM / 2 + sx * Wv * sc, BOARD_MM / 2 + sy * Hv * sc, -zl]
            rx, ry, rz = rng.uniform(-35, 35), rng.uniform(-35, 35), rng.uniform(0, 360)
            R = _rot(rx, ry, rz)
            axes = (R @ np.array([[1, 0, 0], [0, 1, 0], [0, 0, -1.0]]).T).T
            box = _box(c, axes, [size[0] / 2, size[1] / 2, 1.0], {"2,1": ["a4_charuco.png", 0, 1, 1, 1]}, "target")
            fr.append({"file": f"calib_{lens}_a4_{k:02d}.jpg", "cam_pos_mm": pose.centre.tolist(),
                       "cam_R": cam_matrix_world(pose), "boxes": [box], "arms": []})
        specs.append({"name": f"calib_{lens}", "kind": "calib", "lens": lens, "screen": "screen_charuco.png",
                      "screen_first_only": True, "screen_rest": "screen_dark.png", "sheet_t": 3.0, "lux": 500, "cct": 5000,
                      "glare": False, "frames": fr})
    for (name, lens, H, yaw, tilt, off, placement, n, lux, cct, glare, arms, screen, sheet_t, expect, nfr) in SCANS:
        base = sheet_t + FELT
        ids = [int(i) for i in rng.permutation(50)]
        pieces = []
        if placement in ("random", "toppled_missing"):
            for k, p in enumerate(_place_random(rng, n)):
                pieces.append(PieceGT(ids[k], float(p[0]), float(p[1]), float(rng.uniform(0, 360)),
                                      marker_dx=float(rng.normal(0, 0.3)), marker_dy=float(rng.normal(0, 0.3)),
                                      marker_rot=float(rng.normal(0, 0.7))))
        elif placement == "edges":
            e = FACE_MM / 2 + 1
            k_per = n // 4
            ring = []
            for i in range(k_per):
                a = e + (BOARD_MM - 2 * e) * (i + 0.5) / k_per
                ring += [(a, e), (BOARD_MM - e, a), (BOARD_MM - a, BOARD_MM - e), (e, BOARD_MM - a)]
            ring[:4] = [(e, e), (BOARD_MM - e, e), (BOARD_MM - e, BOARD_MM - e), (e, BOARD_MM - e)]
            for k, (x, y) in enumerate(ring[:n]):
                pieces.append(PieceGT(ids[k], x, y, float(rng.choice([0, 90, 180, 270]))))
        elif placement == "touching":
            ox, oy = rng.uniform(130, 200, 2)
            for k in range(n):
                r, c = divmod(k, 5)
                pieces.append(PieceGT(ids[k], ox + c * 30.4, oy + r * 30.4, float(rng.choice([0, 90, 180, 270]))))
        expected = sorted(p.id for p in pieces)
        if placement == "toppled_missing":
            pieces[0].present = False
            pieces[1].upright = False
        pose0 = Pose.looking_down((BOARD_MM / 2 + off[0], BOARD_MM / 2 + off[1], -H), yaw_deg=yaw, tilt_x_deg=tilt[0], tilt_y_deg=tilt[1])
        boxes = [piece_spec(p, base, tex) for p in pieces if p.present]
        frames = []
        for k in range(nfr):
            C = pose0.centre + rng.normal(0, 0.05, 3)
            dR = cv2.Rodrigues(np.radians(rng.normal(0, 0.02, 3)).reshape(3, 1))[0]
            R = dR @ pose0.R
            pose = Pose(R, -R @ C)
            arm_list = []
            if arms and k != 0:
                for _ in range(2):
                    t = pieces[int(rng.integers(0, len(pieces)))]
                    hand = np.array([t.x + rng.normal(0, 15), t.y + rng.normal(0, 15), -(base + 100 + rng.uniform(30, 110))])
                    side = rng.choice(["b", "l", "r", "t"])
                    sh = {"b": [hand[0], BOARD_MM + 350], "t": [hand[0], -350], "l": [-350, hand[1]], "r": [BOARD_MM + 350, hand[1]]}[side]
                    shoulder = np.array([sh[0], sh[1], hand[2] - 120])
                    arm_list.append({"p0": shoulder.tolist(), "p1": hand.tolist(), "r": 40.0})
            frames.append({"file": f"{name}_{k}.jpg", "cam_pos_mm": pose.centre.tolist(), "cam_R": cam_matrix_world(pose),
                           "boxes": boxes, "arms": arm_list})
        specs.append({"name": name, "kind": "scan", "lens": lens, "screen": f"screen_{screen}.png", "sheet_t": sheet_t,
                      "lux": lux, "cct": cct, "glare": glare, "expect": expect, "expected_ids": expected,
                      "piece_top_mm": 100 + base,
                      "gt": [{"id": p.id, "x": p.x, "y": p.y, "heading": p.heading, "upright": p.upright, "present": p.present}
                             for p in pieces], "frames": frames})
    (out / "scenes.json").write_text(json.dumps({"lenses": LENSES, "board_mm": BOARD_MM, "pitch_mm": PITCH_MM,
                                                 "screen_px": [3840, 2160], "specs": specs}, indent=1))
    n_frames = sum(len(s["frames"]) for s in specs)
    print(f"wrote {len(specs)} specs, {n_frames} frames to {out}")


def _rot(rx, ry, rz):
    rx, ry, rz = (math.radians(a) for a in (rx, ry, rz))
    Rx = np.array([[1, 0, 0], [0, math.cos(rx), -math.sin(rx)], [0, math.sin(rx), math.cos(rx)]])
    Ry = np.array([[math.cos(ry), 0, math.sin(ry)], [0, 1, 0], [-math.sin(ry), 0, math.cos(ry)]])
    Rz = np.array([[math.cos(rz), -math.sin(rz), 0], [math.sin(rz), math.cos(rz), 0], [0, 0, 1]])
    return Rz @ Ry @ Rx


# ------------------------------------------------------------------ evaluation of the Blender renders
def evaluate(render_dir: Path, out: Path) -> dict:
    from ..detect import Detector
    from ..geometry import Geometry, heading_diff
    from ..scan import ScanAccumulator
    from .evaluate import _stats
    out.mkdir(parents=True, exist_ok=True)
    meta = json.loads((render_dir / "scenes.json").read_text())
    gt_export = {}
    p = render_dir / "renders" / "gt_export.json"
    if p.exists():
        gt_export = json.loads(p.read_text())
    intrs, cal_info = {}, {}
    for s in meta["specs"]:
        if s["kind"] != "calib":
            continue
        views = []
        size = None
        for fr in s["frames"]:
            img = cv2.imread(str(render_dir / "renders" / fr["file"]), cv2.IMREAD_GRAYSCALE)
            if img is None:
                continue
            size = (img.shape[1], img.shape[0])
            kind = "screen" if "screen" in fr["file"] else "a4"
            v = calib.detect_view(img, kind, PITCH_MM)
            if v is not None:
                views.append(v)
        intr, info = calib.calibrate(views, size, Geometry(sheet_thickness_mm=s["sheet_t"]))
        intrs[s["lens"]] = intr
        cal_info[s["lens"]] = {"rms_px": round(info["rms_px"], 4), "views": info["views"],
                               "max_view_rms_px": round(max(info["per_view_rms_px"]), 4)}
        calib.save_intrinsics(out / f"calib_{s['lens']}.json", intr, info)
    det = Detector()
    results = []
    for s in meta["specs"]:
        if s["kind"] != "scan" or s["lens"] not in intrs:
            continue
        geo = Geometry(piece_top_mm=s["piece_top_mm"], sheet_thickness_mm=s["sheet_t"], camera_height_mm=round(-s["frames"][0]["cam_pos_mm"][2], -1))
        acc = ScanAccumulator(intrs[s["lens"]], geo)
        first = None
        for fr in s["frames"]:
            img = cv2.imread(str(render_dir / "renders" / fr["file"]))
            if img is None:
                continue
            acc.add(det.detect(img))
            first = first if first is not None else img
        if not acc.frames:
            continue
        res = acc.finalize(s["expected_ids"], debug=True)
        gts = {g["id"]: g for g in s["gt"] if g["present"] and g["upright"]}
        # prefer the ground truth exported from the Blender scene (object transforms)
        exp = gt_export.get(s["name"], {})
        for pid, g in gts.items():
            if str(pid) in exp:
                g["x"], g["y"] = exp[str(pid)]["x"], exp[str(pid)]["y"]
        errs = []
        for pc in res["pieces"]:
            g = gts.get(pc["id"])
            if g is None:
                continue
            e = {"id": pc["id"], "dist_c": math.hypot(g["x"] - BOARD_MM / 2, g["y"] - BOARD_MM / 2),
                 "heading": abs(heading_diff(pc["heading_deg"], g["heading"]))}
            for m, xy in pc["methods"].items():
                e[m] = math.hypot(xy[0] - g["x"], xy[1] - g["y"])
            errs.append(e)
        det_ids = {pc["id"] for pc in res["pieces"]}
        problem = any(not g["present"] or not g["upright"] for g in s["gt"])
        false_ok = bool(res["ok"] and (problem or set(gts) - det_ids or any(e["ray_plane"] > 10 for e in errs)))
        ex = s["expect"]
        dec = res["ok"] if ex == "ok" else (not res["ok"] if ex in ("not_ok", "any_error") else True)
        r = {"scenario": s["name"], "expect": ex, "ok": res["ok"], "error_code": res["error_code"], "errors": res["errors"],
             "decision_correct": bool(dec), "false_ok": false_ok, "tp": len(det_ids & set(gts)), "fn": len(set(gts) - det_ids),
             "fp": len(det_ids - set(gts)), "missed": sorted(set(gts) - det_ids), "frames": len(acc.frames),
             "fiducials_seen": res["camera_pose"].get("fiducials_seen"), "residuals": res["residuals"],
             "pos_ray_plane_mm": _stats([e["ray_plane"] for e in errs]), "pos_marker_pnp_mm": _stats([e["marker_pnp"] for e in errs]),
             "pos_scale_centre_mm": _stats([e["scale_centre"] for e in errs]), "heading_deg": _stats([e["heading"] for e in errs]),
             "errors_mm": errs}
        results.append(r)
        if first is not None:
            from ..geometry import project
            small = cv2.resize(first, None, fx=0.5, fy=0.5, interpolation=cv2.INTER_AREA)
            cv2.putText(small, f"{s['name']} ok={res['ok']} {res['error_code']} found {len(res['pieces'])}/{len(s['expected_ids'])}",
                        (10, 30), cv2.FONT_HERSHEY_SIMPLEX, 0.9, (0, 255, 255), 2)
            for pc in res["pieces"]:
                pass
            (out / "frames").mkdir(exist_ok=True)
            cv2.imwrite(str(out / "frames" / f"{s['name']}.jpg"), small, [cv2.IMWRITE_JPEG_QUALITY, 85])
            r["frame"] = f"frames/{s['name']}.jpg"
        print(f"{s['name']}: ok={res['ok']} {res['error_code']} dec={'OK' if dec else 'WRONG'} tp={r['tp']} fn={r['fn']} fp={r['fp']} "
              f"pos={r['pos_ray_plane_mm']} hd={r['heading_deg'].get('p95')}")
    acc_errs = [e for r in results if r["expect"] == "ok" for e in r["errors_mm"]]
    overall = {
        "frames_rendered": sum(len(s["frames"]) for s in meta["specs"]),
        "scan_frames": sum(len(s["frames"]) for s in meta["specs"] if s["kind"] == "scan"),
        "pos": {m: _stats([e[m] for e in acc_errs]) for m in ("ray_plane", "marker_pnp", "scale_centre")},
        "heading_deg": _stats([e["heading"] for e in acc_errs]),
        "false_ok_total": sum(r["false_ok"] for r in results),
        "decision_correct": f"{sum(r['decision_correct'] for r in results)}/{len(results)}",
        "nominal_id_recall": round(sum(r["tp"] for r in results if r["expect"] == "ok") /
                                   max(1, sum(r["tp"] + r["fn"] for r in results if r["expect"] == "ok")), 4),
        "calibration": cal_info,
    }
    rep = {"overall": overall, "scans": results}
    (out / "blender_report.json").write_text(json.dumps(rep, indent=1))
    L = ["# Blender (Cycles) independent validation", "",
         f"Frames rendered: {overall['frames_rendered']} (scan frames {overall['scan_frames']}). Lens: fisheye-polynomial "
         "(not an OpenCV model); intrinsics calibrated from the rendered ChArUco views only.", "",
         f"- calibration: {cal_info}", f"- decisions correct: {overall['decision_correct']}, false ok: {overall['false_ok_total']}",
         f"- nominal id recall: {overall['nominal_id_recall']}",
         f"- position (expect=ok scans): {overall['pos']}", f"- heading: {overall['heading_deg']}", "",
         "| scan | expect | ok | code | tp/fn/fp | missed | pos p95/max mm (ray_plane) | marker_pnp p95 | scale_centre p95 | heading p95 |",
         "|---|---|---|---|---|---|---|---|---|---|"]
    for r in results:
        L.append(f"| {r['scenario']} | {r['expect']} | {r['ok']} | {r['error_code']} | {r['tp']}/{r['fn']}/{r['fp']} | {r['missed']} | "
                 f"{r['pos_ray_plane_mm'].get('p95')}/{r['pos_ray_plane_mm'].get('max')} | {r['pos_marker_pnp_mm'].get('p95')} | "
                 f"{r['pos_scale_centre_mm'].get('p95')} | {r['heading_deg'].get('p95')} |")
    (out / "blender_report.md").write_text("\n".join(L) + "\n")
    return rep


def main(argv=None):
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest="cmd", required=True)
    p = sub.add_parser("make")
    p.add_argument("--out", required=True)
    p = sub.add_parser("eval")
    p.add_argument("--dir", required=True)
    p.add_argument("--out", required=True)
    a = ap.parse_args(argv)
    if a.cmd == "make":
        make(Path(a.out))
    else:
        rep = evaluate(Path(a.dir), Path(a.out))
        print(json.dumps(rep["overall"], indent=1))


if __name__ == "__main__":
    main()
