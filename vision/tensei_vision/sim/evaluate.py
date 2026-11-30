"""Ground-truth evaluation harness for the synthetic camera (and shared report helpers).

python -m tensei_vision sim-eval --subset ci --out <dir> [--workers 2]
"""
from __future__ import annotations

import contextlib
import json
import math
import os
import time
from dataclasses import asdict
from pathlib import Path

import cv2
import numpy as np

from .. import calib
from ..detect import Detector
from ..geometry import BOARD_PX, PITCH_MM, Geometry, Intrinsics, heading_diff, undistort_px
from ..scan import ScanAccumulator
from .render import CameraPipe, Lighting, Renderer, Scene, Screen
from .scenarios import BOARD_MM, CAMERAS, FELT_MM, SCENARIOS, build, cv2_rot, frame_scene
from .scene import screen_texture, target_box

TARGETS = {"id_accuracy_nominal": 1.0, "pos_p95_mm": 3.0, "pos_max_mm": 6.0, "heading_p95_deg": 3.0, "false_ok": 0}
NOMINAL = ["nominal_95", "nominal_88", "nominal_95_yaw90", "rotations", "touching", "edges_corners", "crowded_30"]
DIST_BINS = [(0, 100), (100, 200), (200, 300), (300, 450)]

_renderers: dict = {}


def renderer_for(cam_name: str, ss: int = 2) -> Renderer:
    key = (cam_name, ss)
    if key not in _renderers:
        _renderers[key] = Renderer(CAMERAS[cam_name].intrinsics(), ss=ss)
    return _renderers[key]


# ------------------------------------------------------------------ simulated installation calibration
def simulate_calibration(cam_name: str, out_dir: Path, seed: int = 7, n_a4: int = 16, sheet_t: float = 3.0,
                         save_views: bool = False, capture_dir: Path | None = None) -> tuple[Intrinsics, dict]:
    """Renders what the installer captures (full-screen ChArUco + A4 target held in many poses)
    and calibrates from the rendered 8-bit images only."""
    path = out_dir / f"calib_{cam_name}.json"
    if path.exists():
        d = json.loads(path.read_text())
        return Intrinsics.from_json(d), d.get("info", {})
    cam = CAMERAS[cam_name]
    r = renderer_for(cam_name)
    rng = np.random.default_rng(seed)
    from ..geometry import Pose
    H = cam.rec_height
    pose = Pose.looking_down((BOARD_MM / 2, BOARD_MM / 2, -H))
    geo = Geometry(sheet_thickness_mm=sheet_t, sheet_index=1.5)
    lighting = Lighting()
    pipe = CameraPipe(jpeg_quality=cam.jpeg_quality, auto_exposure=cam.auto_exposure)
    views = []
    t0 = time.time()
    # 1) full-screen target on the display
    tex = calib.screen_target_image()
    scr = Screen(np.repeat((tex // 2 + 8)[..., None], 3, axis=2), sheet_thickness=sheet_t)
    img = r.render(Scene(scr, [], [], lighting), pose, pipe, rng)
    if capture_dir is not None:
        capture_dir.mkdir(parents=True, exist_ok=True)
        cv2.imwrite(str(capture_dir / "cap_00_screen.png"), img)
    v = calib.detect_view(img, "screen", PITCH_MM)
    if v is not None:
        views.append(v)
    if save_views:
        cv2.imwrite(str(out_dir / f"calib_{cam_name}_screen.jpg"), cv2.resize(img, None, fx=0.5, fy=0.5), [cv2.IMWRITE_JPEG_QUALITY, 80])
    # 2) A4 target held over the board at many positions/tilts (dark scan screen below)
    a4 = calib.a4_board_image(10.0)
    size = (calib.A4_SQUARES[0] * calib.A4_SQUARE_MM, calib.A4_SQUARES[1] * calib.A4_SQUARE_MM)
    dark = Screen(screen_texture("dark"), sheet_thickness=sheet_t)
    W = 2 * H * cam.width / 2 / cam.intrinsics().K[0, 0]
    Hh = 2 * H * cam.height / 2 / cam.intrinsics().K[1, 1]
    spots = [(-0.38, -0.33), (0.38, -0.33), (0.38, 0.33), (-0.38, 0.33), (0, 0), (-0.2, 0), (0.2, 0), (0, -0.3),
             (0, 0.3), (-0.42, 0), (0.42, 0), (-0.25, -0.2), (0.25, 0.2), (-0.25, 0.25), (0.25, -0.25), (0.1, 0.1)]
    for k in range(n_a4):
        fx, fy = spots[k % len(spots)]
        zlift = rng.uniform(60, 320)
        scale = (H - zlift) / H
        cx = BOARD_MM / 2 + fx * W * scale
        cy = BOARD_MM / 2 + fy * Hh * scale
        rot = (rng.uniform(-35, 35), rng.uniform(-35, 35), rng.uniform(0, 360))
        box = target_box(a4, size, (cx, cy, -zlift), rot)
        img = r.render(Scene(dark, [box], [], lighting), pose, pipe, rng)
        if capture_dir is not None:
            cv2.imwrite(str(capture_dir / f"cap_{k + 1:02d}_a4.png"), img)
        v = calib.detect_view(img, "a4", PITCH_MM)
        if v is not None:
            views.append(v)
        if save_views and k < 3:
            cv2.imwrite(str(out_dir / f"calib_{cam_name}_a4_{k}.jpg"), cv2.resize(img, None, fx=0.5, fy=0.5), [cv2.IMWRITE_JPEG_QUALITY, 80])
    intr, info = calib.calibrate(views, (cam.width, cam.height), geo)
    # compare with the true lens: reprojection difference over the image
    true = cam.intrinsics()
    info["render_s"] = round(time.time() - t0, 1)
    info["lens_error_px"] = lens_difference(true, intr)
    # where the board and the pieces can appear (central part of the long side)
    info["lens_error_board_px"] = lens_difference(true, intr, (0.18, 0.0, 0.82, 1.0))
    info["true_K"] = true.K.tolist()
    calib.save_intrinsics(path, intr, info)
    return intr, info


def lens_difference(a: Intrinsics, b: Intrinsics, roi=(0.0, 0.0, 1.0, 1.0)) -> dict:
    """Intrinsic model error over the image in px: rays of model `a` re-projected with model `b`
    after the best-fit camera rotation (a principal-point shift is absorbed by the board pose and
    does not cost accuracy, so it must not count as lens error)."""
    xs, ys = np.meshgrid(np.linspace(roi[0] * (a.width - 1), roi[2] * (a.width - 1), 33),
                         np.linspace(roi[1] * (a.height - 1), roi[3] * (a.height - 1), 19))
    pts = np.stack([xs.ravel(), ys.ravel()], 1).reshape(-1, 1, 2).astype(np.float64)
    na = undistort_px(pts, a.K, a.dist)
    nb = undistort_px(pts, b.K, b.dist)
    ra = np.concatenate([na, np.ones((len(na), 1))], 1)
    rb = np.concatenate([nb, np.ones((len(nb), 1))], 1)
    ra /= np.linalg.norm(ra, axis=1, keepdims=True)
    rb /= np.linalg.norm(rb, axis=1, keepdims=True)
    U, _, Vt = np.linalg.svd(ra.T @ rb)  # Kabsch: R @ ra ~ rb
    Rk = (U @ Vt).T
    if np.linalg.det(Rk) < 0:
        Vt[-1] *= -1
        Rk = (U @ Vt).T
    p3 = (Rk @ ra.T).T
    q, _ = cv2.projectPoints(p3, np.zeros(3), np.zeros(3), b.K, b.dist)
    d = np.linalg.norm(q.reshape(-1, 2) - pts.reshape(-1, 2), axis=1)
    return {"mean": round(float(d.mean()), 3), "max": round(float(d.max()), 3)}


# ------------------------------------------------------------------ one scan
def run_scan(name: str, seed: int, intr_cal: Intrinsics, out_dir: Path | None = None, save_frame: bool = True,
             detect_scale: float = 1.0) -> dict:
    sc = SCENARIOS[name]
    st = build(sc, seed)
    r = renderer_for(sc.camera)
    rng = np.random.default_rng(seed + 99)
    t_cfg = sc.sheet_t if sc.sheet_t_cfg is None else sc.sheet_t_cfg
    geo = Geometry(piece_top_mm=100.0 + sc.sheet_t + FELT_MM if sc.sheet_t_cfg is None else 100.0 + t_cfg + FELT_MM,
                   sheet_thickness_mm=t_cfg, sheet_index=sc.sheet_n,
                   camera_height_mm=round(st.cam.rec_height if sc.height is None else sc.height, -1))
    det = Detector(detect_scale=detect_scale if st.cam.width > 2000 else 1.0)
    acc = ScanAccumulator(intr_cal, geo)
    render_s = 0.0
    gts_last = None
    first_img = None
    for k in range(sc.frames):
        scene, pose, gts = frame_scene(st, k, rng)
        t0 = time.time()
        img = r.render(scene, pose, st.pipe, rng)
        render_s += time.time() - t0
        acc.add(det.detect(img))
        gts_last = gts
        if first_img is None or (sc.hands_frac > 0 and scene.capsules and first_img[1] is False):
            first_img = (img, bool(scene.capsules), pose)
    res = acc.finalize(st.expected_ids, debug=True, duration_s=None)
    m = score(st, res, gts_last)
    m.update({"scenario": name, "seed": seed, "camera": sc.camera, "frames": sc.frames,
              "render_s_per_frame": round(render_s / sc.frames, 2),
              "detect_ms_per_frame": res["frames"].get("per_frame_ms"),
              "result": {k: res[k] for k in ("ok", "error_code", "errors", "warnings", "missing", "unexpected",
                                              "duplicates", "not_upright", "toppled_candidates", "camera_pose", "residuals")}})
    if out_dir is not None and save_frame and first_img is not None:
        p = out_dir / "frames" / f"{name}_s{seed}.jpg"
        p.parent.mkdir(parents=True, exist_ok=True)
        cv2.imwrite(str(p), annotate(first_img[0], res, st, gts_last, intr_cal, first_img[2]), [cv2.IMWRITE_JPEG_QUALITY, 85])
        m["frame"] = str(p.relative_to(out_dir)).replace("\\", "/")
    return m


def score(st, res: dict, gts: list) -> dict:
    sc = st.scenario
    truth_upright = {g.id: g for g in gts if g.upright}
    det_ids = {p["id"] for p in res["pieces"]}
    gt_ids = set(truth_upright)
    tp = det_ids & gt_ids
    errs = []
    for p in res["pieces"]:
        g = truth_upright.get(p["id"])
        if g is None or p["id"] in res["duplicates"]:
            continue
        dist_c = math.hypot(g.x - BOARD_MM / 2, g.y - BOARD_MM / 2)
        e = {"id": p["id"], "dist_c": round(dist_c, 1), "gt": [round(g.x, 2), round(g.y, 2), round(g.heading, 2)]}
        for meth, xy in p["methods"].items():
            e[meth] = round(math.hypot(xy[0] - g.x, xy[1] - g.y), 3)
        e["heading"] = round(abs(heading_diff(p["heading_deg"], g.heading)), 3)
        e["frames_seen"] = p["frames_seen"]
        e["img_side_px"] = p.get("img_side_px")
        errs.append(e)
    problem = (sc.missing > 0 or sc.foreign > 0 or sc.duplicate > 0 or sc.toppled > 0 or sc.screen_mode == "dark")
    pos_bad = any(e["ray_plane"] > 10 for e in errs)
    false_ok = bool(res["ok"] and (problem or pos_bad or (gt_ids - det_ids)))
    exp = sc.expect
    if exp == "ok":
        decision_ok = res["ok"]
    elif exp in ("any_error", "not_ok"):
        decision_ok = not res["ok"]
    elif exp == "any":
        decision_ok = True
    else:
        decision_ok = (not res["ok"]) and exp in res["errors"]
    return {"tp": len(tp), "fp": len(det_ids - gt_ids), "fn": len(gt_ids - det_ids),
            "gt_count": len(gt_ids), "ok": res["ok"], "error_code": res["error_code"],
            "expect": exp, "decision_correct": bool(decision_ok), "false_ok": false_ok, "errors_mm": errs,
            "missed_ids": sorted(gt_ids - det_ids), "false_ids": sorted(det_ids - gt_ids)}


def annotate(img, res, st, gts, intr, pose_true, width=1920) -> np.ndarray:
    from ..geometry import project
    out = img.copy()
    s = width / out.shape[1]
    out = cv2.resize(out, None, fx=s, fy=s, interpolation=cv2.INTER_AREA)
    z = -(st.base_z + 100)
    est = {p["id"]: p for p in res["pieces"]}
    for g in gts:
        gp = project(np.array([[g.x, g.y, z]]), pose_true, st.intr_true)[0] * s
        cv2.drawMarker(out, tuple(int(v) for v in gp), (0, 255, 0), cv2.MARKER_CROSS, 14, 2)
        p = est.get(g.id)
        if p is not None:
            ep = project(np.array([[p["x_mm"], p["y_mm"], z]]), pose_true, st.intr_true)[0] * s
            cv2.circle(out, tuple(int(v) for v in ep), 6, (0, 0, 255), 2)
            cv2.putText(out, str(g.id), (int(gp[0]) + 8, int(gp[1]) - 8), cv2.FONT_HERSHEY_SIMPLEX, 0.5, (0, 255, 255), 1)
        else:
            cv2.putText(out, f"{g.id}?", (int(gp[0]) + 8, int(gp[1]) - 8), cv2.FONT_HERSHEY_SIMPLEX, 0.6, (0, 0, 255), 2)
    bm = BOARD_MM
    poly = project(np.array([[0, 0, 0], [bm, 0, 0], [bm, bm, 0], [0, bm, 0]]), pose_true, st.intr_true) * s
    cv2.polylines(out, [poly.astype(np.int32)], True, (255, 200, 0), 1)
    txt = f"{st.scenario.name} seed={st.seed}  ok={res['ok']} {res['error_code']}  found={len(res['pieces'])}/{len(st.expected_ids)}"
    cv2.rectangle(out, (0, 0), (out.shape[1], 30), (0, 0, 0), -1)
    cv2.putText(out, txt, (8, 21), cv2.FONT_HERSHEY_SIMPLEX, 0.65, (255, 255, 255), 1)
    return out


# ------------------------------------------------------------------ aggregation and report
def _stats(v):
    v = np.asarray([x for x in v if x is not None and not (isinstance(x, float) and math.isnan(x))], float)
    if len(v) == 0:
        return {"n": 0}
    return {"n": int(len(v)), "mean": round(float(v.mean()), 3), "p95": round(float(np.percentile(v, 95)), 3),
            "max": round(float(v.max()), 3)}


def aggregate(results: list[dict]) -> dict:
    by_sc: dict = {}
    for r in results:
        by_sc.setdefault(r["scenario"], []).append(r)
    scen = {}
    for name, rs in by_sc.items():
        errs = [e for r in rs for e in r["errors_mm"]]
        tp = sum(r["tp"] for r in rs)
        fp = sum(r["fp"] for r in rs)
        fn = sum(r["fn"] for r in rs)
        scen[name] = {
            "title_ja": SCENARIOS[name].title_ja, "camera": SCENARIOS[name].camera, "scans": len(rs),
            "expect": SCENARIOS[name].expect,
            "decision_correct": sum(r["decision_correct"] for r in rs), "ok_scans": sum(r["ok"] for r in rs),
            "false_ok": sum(r["false_ok"] for r in rs),
            "error_codes": sorted({r["error_code"] for r in rs}),
            "id_precision": round(tp / max(tp + fp, 1), 4), "id_recall": round(tp / max(tp + fn, 1), 4),
            "missed_ids": sorted({i for r in rs for i in r["missed_ids"]}),
            "pos_ray_plane_mm": _stats([e["ray_plane"] for e in errs]),
            "pos_marker_pnp_mm": _stats([e["marker_pnp"] for e in errs]),
            "pos_scale_centre_mm": _stats([e["scale_centre"] for e in errs]),
            "heading_deg": _stats([e["heading"] for e in errs]),
            "detect_ms_per_frame": _stats([r["detect_ms_per_frame"] for r in rs]),
            "render_s_per_frame": _stats([r["render_s_per_frame"] for r in rs]),
            "accuracy": SCENARIOS[name].accuracy,
            "frames": [r.get("frame") for r in rs if r.get("frame")],
            "notes": SCENARIOS[name].notes,
        }
    acc_errs = [e for r in results if SCENARIOS[r["scenario"]].accuracy and SCENARIOS[r["scenario"]].camera != "phone"
                and SCENARIOS[r["scenario"]].expect in ("ok",) for e in r["errors_mm"]]
    by_dist = {}
    for lo, hi in DIST_BINS:
        sel = [e for e in acc_errs if lo <= e["dist_c"] < hi]
        by_dist[f"{lo}-{hi}"] = {m: _stats([e[m] for e in sel]) for m in ("ray_plane", "marker_pnp", "scale_centre")}
    nominal = [r for r in results if r["scenario"] in NOMINAL]
    ntp = sum(r["tp"] for r in nominal)
    nall = sum(r["gt_count"] for r in nominal)
    nfp = sum(r["fp"] for r in nominal)
    overall = {
        "scans": len(results),
        "nominal_id_accuracy": round(ntp / max(nall, 1), 4) if nominal else None,
        "nominal_false_ids": nfp,
        "nominal_scan_ok_rate": round(sum(r["ok"] for r in nominal) / max(len(nominal), 1), 4) if nominal else None,
        "false_ok_total": sum(r["false_ok"] for r in results),
        "decision_correct_rate": round(sum(r["decision_correct"] for r in results) / max(len(results), 1), 4),
        "pos_4k": {m: _stats([e[m] for e in acc_errs]) for m in ("ray_plane", "marker_pnp", "scale_centre")},
        "heading_4k_deg": _stats([e["heading"] for e in acc_errs]),
        "pos_4k_by_distance_from_centre_mm": by_dist,
        "detect_ms_per_frame_4k": _stats([r["detect_ms_per_frame"] for r in results if r["camera"] != "phone"]),
    }
    pos = overall["pos_4k"]["ray_plane"]
    hd = overall["heading_4k_deg"]
    overall["targets"] = {
        "nominal_ids_100pct": {"target": 1.0, "value": overall["nominal_id_accuracy"],
                               "met": overall["nominal_id_accuracy"] == 1.0 and nfp == 0},
        "pos_p95_le_3mm": {"target": 3.0, "value": pos.get("p95"), "met": pos.get("p95") is not None and pos["p95"] <= 3.0},
        "pos_max_le_6mm": {"target": 6.0, "value": pos.get("max"), "met": pos.get("max") is not None and pos["max"] <= 6.0},
        "heading_p95_le_3deg": {"target": 3.0, "value": hd.get("p95"), "met": hd.get("p95") is not None and hd["p95"] <= 3.0},
        "never_false_ok": {"target": 0, "value": overall["false_ok_total"], "met": overall["false_ok_total"] == 0},
    }
    best = min(("ray_plane", "marker_pnp", "scale_centre"), key=lambda m: overall["pos_4k"][m].get("p95", 1e9))
    overall["most_accurate_method"] = best
    return {"overall": overall, "scenarios": scen}


def markdown_report(rep: dict, title: str) -> str:
    o = rep["overall"]
    L = [f"# {title}", "", f"Generated {rep.get('generated', '')} · commit `{rep.get('commit', '')}` · "
         f"subset `{rep.get('subset', '')}` · seeds {rep.get('seeds', '')}", "", "## Targets", "",
         "| target | value | met |", "|---|---|---|"]
    for k, t in o["targets"].items():
        L.append(f"| {k} | {t['value']} | {'yes' if t['met'] else '**NO**'} |")
    L += ["", f"Most accurate localisation method: **{o['most_accurate_method']}** (default: ray_plane)", "",
          "## Position error at 4K (accuracy scenarios, mm)", "", "| method | n | mean | p95 | max |", "|---|---|---|---|---|"]
    for m, s in o["pos_4k"].items():
        L.append(f"| {m} | {s.get('n')} | {s.get('mean')} | {s.get('p95')} | {s.get('max')} |")
    L += ["", f"Heading error (deg): {o['heading_4k_deg']}", "", "### By distance of the piece from the board centre (ray_plane / scale_centre p95, max)", "",
          "| distance mm | n | ray_plane p95 | ray_plane max | marker_pnp p95 | scale_centre p95 | scale_centre max |", "|---|---|---|---|---|---|---|"]
    for b, s in o["pos_4k_by_distance_from_centre_mm"].items():
        L.append(f"| {b} | {s['ray_plane'].get('n')} | {s['ray_plane'].get('p95')} | {s['ray_plane'].get('max')} | "
                 f"{s['marker_pnp'].get('p95')} | {s['scale_centre'].get('p95')} | {s['scale_centre'].get('max')} |")
    L += ["", f"Detection time per 4K frame (ms): {o['detect_ms_per_frame_4k']}", "", "## Scenarios", "",
          "| scenario | expect | scans | decision ok | ok scans | false ok | codes | id recall | id precision | pos p95/max mm | heading p95 |",
          "|---|---|---|---|---|---|---|---|---|---|---|"]
    for name, s in rep["scenarios"].items():
        pr = s["pos_ray_plane_mm"]
        L.append(f"| {name} ({s['title_ja']}) | {s['expect']} | {s['scans']} | {s['decision_correct']}/{s['scans']} | {s['ok_scans']} | "
                 f"{s['false_ok']} | {' '.join(s['error_codes'])} | {s['id_recall']} | {s['id_precision']} | "
                 f"{pr.get('p95', '-')}/{pr.get('max', '-')} | {s['heading_deg'].get('p95', '-')} |")
    if rep.get("calibration"):
        L += ["", "## Simulated installation calibration", ""]
        for cam, info in rep["calibration"].items():
            L.append(f"- {cam}: rms {info.get('rms_px', 0):.3f} px over {info.get('views')} views; lens model error vs truth "
                     f"(after best-fit rotation) whole image mean {info.get('lens_error_px', {}).get('mean')} / max "
                     f"{info.get('lens_error_px', {}).get('max')} px, board region max {info.get('lens_error_board_px', {}).get('max')} px")
    if rep.get("limits"):
        L += ["", "## Operating limits found", ""] + [f"- {x}" for x in rep["limits"]]
    return "\n".join(L) + "\n"


def _worker(args):
    name, seed, calib_path, out_dir, detect_scale = args
    cv2.setNumThreads(1)
    intr = Intrinsics.from_json(json.loads(Path(calib_path).read_text()))
    try:
        return run_scan(name, seed, intr, Path(out_dir), detect_scale=detect_scale)
    except Exception as e:  # report, never hide
        import traceback
        return {"scenario": name, "seed": seed, "exception": repr(e), "trace": traceback.format_exc()}


def run_eval(names: list[str], seeds: list[int], out_dir: Path, workers: int = 2, detect_scale: float = 1.0,
             progress=print) -> dict:
    out_dir.mkdir(parents=True, exist_ok=True)
    cams = sorted({SCENARIOS[n].camera for n in names})
    calib_info = {}
    for c in cams:
        t0 = time.time()
        _, info = simulate_calibration(c, out_dir, save_views=True)
        calib_info[c] = {k: info[k] for k in ("rms_px", "views", "lens_error_px", "lens_error_board_px") if k in info}
        progress(f"calibrated {c}: rms {info['rms_px']:.3f}px lens err {info.get('lens_error_px')} ({time.time() - t0:.0f}s)")
    tasks = [(n, s, str(out_dir / f"calib_{SCENARIOS[n].camera}.json"), str(out_dir), detect_scale) for n in names for s in seeds]
    results = []
    t0 = time.time()
    with contextlib.ExitStack() as stack:
        if workers <= 1:
            it = map(_worker, tasks)
        else:
            # ProcessPoolExecutor reports a killed worker (BrokenProcessPool) instead of hanging like
            # multiprocessing.Pool did when the kernel killed a worker (max_tasks_per_child broke the run: removed)
            # Workers die with the parent and the pool is torn down on any exit (REQ-0017: orphaned workers ran 13 h).
            from concurrent.futures import as_completed
            from .pool import sweep_pool
            pool = stack.enter_context(sweep_pool(workers))
            futs = {pool.submit(_worker, t): t for t in tasks}

            def _iter():
                for f in as_completed(futs):
                    try:
                        yield f.result()
                    except Exception as e:  # worker died: report, never hang
                        t = futs[f]
                        yield {"scenario": t[0], "seed": t[1], "exception": repr(e), "trace": ""}
            it = _iter()
        for k, r in enumerate(it):
            if "exception" in r:
                progress(f"[{k + 1}/{len(tasks)}] {r['scenario']} s{r['seed']} EXCEPTION {r['exception']}")
                results.append(r)
                continue
            results.append(r)
            pr = [e["ray_plane"] for e in r["errors_mm"]]
            progress(f"[{k + 1}/{len(tasks)}] {r['scenario']} s{r['seed']}: ok={r['ok']} {r['error_code']} "
                     f"decision={'OK' if r['decision_correct'] else 'WRONG'} tp={r['tp']}/{r['gt_count']} fp={r['fp']} "
                     f"max={max(pr) if pr else '-'}mm det={r['detect_ms_per_frame']}ms ({time.time() - t0:.0f}s)")
    good = [r for r in results if "exception" not in r]
    rep = aggregate(good)
    rep["exceptions"] = [r for r in results if "exception" in r]
    rep["calibration"] = calib_info
    rep["results"] = good
    rep["elapsed_s"] = round(time.time() - t0, 1)
    return rep
