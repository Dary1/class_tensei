"""Units to print: unit lists, the id syntax of the admin page / CLI, poses (REQ-0018 D2, D8).

Units file (`tensei-prism-units/1`, written by the game server or by `fixture_units`):
    {"format": "tensei-prism-units/1",
     "units": [{"id": "akane", "display_name": "アカネコ", "marker_id": 0, "vrm": null | "/abs/path.vrm",
                "pose": {"preset": "stand", "expression": "happy", "bones": {...}} | null}]}

Pose (`avatar.pose` in `content/students/<id>/student.yaml`; validated by Tensei.Content and the PR gate):
    preset: stand | wave | point | cheer            (default stand)
    expression: neutral | happy | angry | sad | relaxed | surprised   (VRM avatars only; default neutral)
    bones: {<bone>: [x, y, z]}  degrees, local rotation on the VRM 1.0 normalized humanoid rig (Unity Euler order
           Z, X, Y), replacing the preset's rotation of that bone; bones from BONES; each component -180..180.
"""
from __future__ import annotations

import hashlib
import json
import re
from pathlib import Path

PRESETS = ("stand", "wave", "point", "cheer")
EXPRESSIONS = ("neutral", "happy", "angry", "sad", "relaxed", "surprised")
BONES = ("spine", "chest", "upperChest", "neck", "head", "leftShoulder", "leftUpperArm", "leftLowerArm", "leftHand",
         "rightShoulder", "rightUpperArm", "rightLowerArm", "rightHand", "leftUpperLeg", "leftLowerLeg",
         "rightUpperLeg", "rightLowerLeg")
ID_RE = re.compile(r"^[a-z][a-z0-9_]{1,19}$")
UNITS_FORMAT = "tensei-prism-units/1"


class PoseError(ValueError):
    pass


def canonical_pose(pose: dict | None) -> dict:
    """Validated pose with defaults filled in and numbers rounded to 0.1 degree (what the hash is taken of)."""
    pose = dict(pose or {})
    unknown = set(pose) - {"preset", "expression", "bones"}
    if unknown:
        raise PoseError(f"unknown pose keys: {sorted(unknown)}")
    preset = pose.get("preset", "stand")
    if preset not in PRESETS:
        raise PoseError(f"preset must be one of {PRESETS}")
    expr = pose.get("expression", "neutral")
    if expr not in EXPRESSIONS:
        raise PoseError(f"expression must be one of {EXPRESSIONS}")
    bones = {}
    for k, v in sorted((pose.get("bones") or {}).items()):
        if k not in BONES:
            raise PoseError(f"bone {k!r} is not allowed")
        if not isinstance(v, (list, tuple)) or len(v) != 3 or not all(isinstance(a, (int, float)) for a in v):
            raise PoseError(f"bone {k}: expected [x, y, z] degrees")
        if any(abs(a) > 180 for a in v):
            raise PoseError(f"bone {k}: each angle must be within -180..180")
        bones[k] = [round(float(a), 1) for a in v]
    return {"preset": preset, "expression": expr, "bones": bones}


def pose_hash(pose: dict | None) -> str:
    return hashlib.sha256(json.dumps(canonical_pose(pose), sort_keys=True, separators=(",", ":")).encode()).hexdigest()[:16]


def load_units(path: Path) -> list[dict]:
    d = json.loads(Path(path).read_text(encoding="utf-8"))
    if d.get("format") != UNITS_FORMAT:
        raise ValueError(f"not a {UNITS_FORMAT} file")
    units = d["units"]
    mids = [int(u["marker_id"]) for u in units]
    if len(set(mids)) != len(mids):
        raise ValueError("duplicate marker ids in the unit list")
    for u in units:
        if not ID_RE.match(u["id"]) or not 0 <= int(u["marker_id"]) <= 49:
            raise ValueError(f"bad unit {u!r}")
        u["pose"] = canonical_pose(u.get("pose"))
        u.setdefault("unavailable", None)   # REQ-0019: Japanese reason when the unit's avatar cannot be used
    return units


def write_units(units: list[dict], path: Path) -> Path:
    Path(path).write_text(json.dumps({"format": UNITS_FORMAT, "units": units}, ensure_ascii=False, indent=1),
                          encoding="utf-8")
    return Path(path)


def fixture_units(roster: Path, content: Path | None = None, vrm: dict | None = None, extra: list | None = None) -> list[dict]:
    """The fictional class (tests/fixtures/class25/roster.yaml) with each student's pose from
    `content/students/<id>/student.yaml`. Display name = nickname when public, else the id (spec 1.4).
    vrm: {id: path} avatar overrides; extra: [{"id","display_name","marker_id","vrm","pose"}] added units."""
    import yaml
    r = yaml.safe_load(Path(roster).read_text(encoding="utf-8"))
    out = []
    for s in r["students"]:
        pose = None
        if content is not None:
            sy = Path(content) / s["id"] / "student.yaml"
            if sy.is_file():
                pose = (yaml.safe_load(sy.read_text(encoding="utf-8")).get("avatar") or {}).get("pose")
        out.append({"id": s["id"], "display_name": s["nickname"] if s.get("name_public", True) else s["id"],
                    "marker_id": int(s["marker"]), "vrm": (vrm or {}).get(s["id"]), "pose": canonical_pose(pose)})
    for e in extra or []:
        out.append({"id": e["id"], "display_name": e.get("display_name", e["id"]), "marker_id": int(e["marker_id"]),
                    "vrm": e.get("vrm"), "pose": canonical_pose(e.get("pose"))})
    mids = [u["marker_id"] for u in out]
    if len(set(mids)) != len(mids):
        raise ValueError("duplicate marker ids")
    return out


def parse_ids(text: str, units: list[dict]) -> tuple[list[dict], list[str]]:
    """`1,3,5-9` (marker ids and ranges), `akane mio` (student ids), `all`/`全員`; separators , 、 and spaces.
    Returns (selected units in marker order, Japanese error messages). Any error -> nothing should be printed."""
    by_mid = {int(u["marker_id"]): u for u in units}
    by_id = {u["id"]: u for u in units}
    sel, errs = {}, []
    tokens = [t for t in re.split(r"[,、，\s]+", (text or "").strip()) if t]
    if not tokens:
        return [], ["IDを入力してください（例：1,3,5-9 や akane、全員なら all）。"]
    missing_mids = []
    for t in tokens:
        tl = t.lower()
        if tl in ("all", "全員"):
            sel.update({u["id"]: u for u in units})
        elif re.fullmatch(r"\d{1,2}", t):
            m = int(t)
            (sel.__setitem__(by_mid[m]["id"], by_mid[m]) if m in by_mid else missing_mids.append(m))
        elif re.fullmatch(r"\d{1,2}\s*[-〜~ー－]\s*\d{1,2}", t):
            a, b = (int(v) for v in re.split(r"\s*[-〜~ー－]\s*", t))
            if a > b:
                errs.append(f"範囲「{t}」は小さい番号から書いてください（例：5-9）。")
                continue
            for m in range(a, b + 1):
                (sel.__setitem__(by_mid[m]["id"], by_mid[m]) if m in by_mid else missing_mids.append(m))
        elif ID_RE.fullmatch(tl):
            (sel.__setitem__(tl, by_id[tl]) if tl in by_id else errs.append(f"生徒ID「{t}」は登録されていません。"))
        else:
            errs.append(f"「{t}」は読めません。マーカー番号（0〜49）、範囲（5-9）、生徒ID（英小文字）で書いてください。")
    if missing_mids:
        errs.insert(0, "マーカー番号 " + _ranges(sorted(set(missing_mids))) + " の生徒はいません。")
    return sorted(sel.values(), key=lambda u: int(u["marker_id"])), errs


def _ranges(v: list[int]) -> str:
    out, i = [], 0
    while i < len(v):
        j = i
        while j + 1 < len(v) and v[j + 1] == v[j] + 1:
            j += 1
        out.append(str(v[i]) if i == j else f"{v[i]}〜{v[j]}")
        i = j + 1
    return "、".join(out)


def file_hash(path: str | Path | None) -> str | None:
    if not path:
        return None
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()[:24]
