"""End-to-end: the real FastAPI service against a live synthetic camera, full scan handshake."""
import threading
import time

import pytest
from fastapi.testclient import TestClient

from tensei_vision.service import VisionService, create_app
from tensei_vision.sim import scenarios as S

pytestmark = pytest.mark.e2e

SCEN = "phone_1080p"  # 1080p keeps the live renderer fast enough for CI


@pytest.fixture()
def service(tmp_path):
    src = {"kind": "synthetic", "scenario": SCEN, "seed": 3, "fps": 6.0, "ss": 1, "screen_mode": "bright_nofid"}
    svc = VisionService(tmp_path / "state", source_override=src)
    # import the lens calibration (the handshake is under test here, not the calibration)
    svc.set_intrinsics(S.CAMERAS[S.SCENARIOS[SCEN].camera].intrinsics())
    svc.config["geometry"]["piece_top_mm"] = 104.0
    svc.config["geometry"]["cover_sheet"] = {"thickness_mm": 3.0, "refractive_index": 1.5}
    for _ in range(100):
        if svc.source.latest() is not None:
            break
        time.sleep(0.1)
    yield svc
    svc.close()


def expected_ids():
    st = S.build(S.SCENARIOS[SCEN], 3)
    return st.expected_ids


def test_health_and_config(service):
    c = TestClient(create_app(service))
    h = c.get("/health").json()
    assert h["api_version"] == "1" and h["calibrated"] and h["source"]["kind"] == "synthetic"
    assert h["source"]["width"] == 1920
    assert c.get("/config").json()["display"]["fid_white"] == 128
    assert c.put("/config/display", json={"fid_white": 140}).json()["fid_white"] == 140
    snap = c.get("/debug/snapshot?scale=0.25")
    assert snap.status_code == 200 and snap.headers["content-type"] == "image/jpeg" and len(snap.content) > 1000


def test_full_handshake(service):
    c = TestClient(create_app(service))
    ids = expected_ids()
    # Unity still shows the game board: the scan must fail with BOARD_NOT_FOUND, never ok
    r = c.post("/scan", json={"expected_ids": ids, "duration_s": 1.0, "settle_s": 0.2, "board_timeout_s": 1.5}).json()
    assert r["ok"] is False and r["error_code"] == "BOARD_NOT_FOUND"
    # server -> Unity scan_begin arrives late (0.8 s after the scan request): vision waits for the board
    def unity_switch():
        time.sleep(0.8)
        service.source.set_screen("scan")
    th = threading.Thread(target=unity_switch)
    th.start()
    t0 = time.time()   # timing-ok: lower bound (> 0.6 s: waited for the late screen) + liveness (the scan ends)
    r = c.post("/scan", json={"expected_ids": ids, "duration_s": 2.5, "settle_s": 0.3, "board_timeout_s": 3.0, "debug": True}).json()
    th.join()
    assert r["ok"] is True, r["error_message"]
    assert r["error_code"] == "OK" and r["missing"] == [] and r["unexpected"] == []
    assert sorted(p["id"] for p in r["pieces"]) == ids
    assert r["frames"]["processed"] >= 3
    # it really waited for the board: found only after Unity switched (0.8 s after the request), measured from the
    # request — REQ-0026 put the wait for the first picture taken after the request (fresh_wait_s) in front of the
    # settle, so the board phase alone no longer starts with the request (REQ-0027); same 0.2 s margin as before
    tm = r["timing"]
    assert tm["fresh_wait_s"] >= 0 and tm["fresh_wait_s"] + tm["settle_s"] + tm["board_wait_s"] > 0.6, tm
    assert time.time() - t0 < 2.5 + 0.3 + 3.0 + 3.0   # timing-ok: liveness — the scan's own timeouts + 3 s (normal ~1.5 s)
    assert r["camera_pose"]["height_mm"] == pytest.approx(S.CAMERAS["phone"].rec_height, abs=30)
    st = S.build(S.SCENARIOS[SCEN], 3)
    gt = {p.id: p for p in st.pieces}
    for p in r["pieces"]:
        g = gt[p["id"]]
        assert abs(p["x_mm"] - g.x) < 6 and abs(p["y_mm"] - g.y) < 6
    # latest / by id
    assert c.get("/scan/latest").json()["scan_id"] == r["scan_id"]
    assert c.get(f"/scan/{r['scan_id']}").json()["ok"] is True
    # an absent student's piece that is not on the board -> MISSING_PIECES (never ok)
    r2 = c.post("/scan", json={"expected_ids": ids + [i for i in range(50) if i not in ids][:1],
                               "duration_s": 1.5, "settle_s": 0.0}).json()
    assert r2["ok"] is False and r2["error_code"] == "MISSING_PIECES" and len(r2["missing"]) == 1
    # a piece that is on the board but not expected -> UNEXPECTED_PIECES
    r3 = c.post("/scan", json={"expected_ids": ids[1:], "duration_s": 1.5, "settle_s": 0.0}).json()
    assert r3["ok"] is False and r3["unexpected"] == [ids[0]]


def test_async_scan_and_conflict(service):
    service.source.set_screen("scan")
    c = TestClient(create_app(service))
    ids = expected_ids()
    a = c.post("/scan", json={"expected_ids": ids, "duration_s": 2.0, "settle_s": 0.0, "wait": False})
    assert a.status_code == 202
    sid = a.json()["scan_id"]
    b = c.post("/scan", json={"expected_ids": ids, "duration_s": 1.0})
    assert b.status_code == 409 and b.json()["error_code"] == "SCAN_IN_PROGRESS"
    states = set()
    for _ in range(200):
        cur = c.get("/scan/current").json()
        states.add(cur["state"])
        if cur["state"] in ("done", "failed"):
            break
        time.sleep(0.05)
    assert "accumulating" in states
    res = c.get(f"/scan/{sid}").json()
    assert res["ok"] is True


def test_bad_requests_and_not_calibrated(tmp_path):
    src = {"kind": "synthetic", "scenario": SCEN, "seed": 3, "fps": 4.0, "ss": 1}
    svc = VisionService(tmp_path / "s2", source_override=src)
    try:
        c = TestClient(create_app(svc))
        assert c.post("/scan", json={"expected_ids": [1, 1]}).status_code == 422
        assert c.post("/scan", json={"expected_ids": [77]}).status_code == 422
        r = c.post("/scan", json={"expected_ids": [1, 2], "duration_s": 1.0}).json()
        assert r["ok"] is False and r["error_code"] == "NOT_CALIBRATED"
        assert c.get("/calibration").json()["calibrated"] is False
    finally:
        svc.close()
