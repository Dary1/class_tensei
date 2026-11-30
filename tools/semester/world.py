"""Board side of the semester simulation: what the scripted students see on the board (the current stage's map, as
the cabinet shows it) and where they put their pieces; rendering of those placements into camera frames by vision's
placement renderer (`tensei-placement/1`), fed to the real vision service through its replay source."""
from __future__ import annotations

import hashlib
import json
import math
import os
import shutil
import subprocess
from collections import deque
from pathlib import Path

CELL = 1000          # lu per cell
N = 18               # cells per side


def load_map(stage_yaml: Path) -> list[str]:
    """Only `map.rows` of the CURRENT stage is read (the board shows it to the class; groups are never read)."""
    rows, inmap, inrows = [], False, False
    for line in stage_yaml.read_text(encoding="utf-8").splitlines():
        s = line.strip()
        if line.startswith("map:"):
            inmap = True
            continue
        if inmap and s.startswith("rows:"):
            inrows = True
            continue
        if inrows:
            if s.startswith("- "):
                rows.append(json.loads(s[2:]))
                continue
            break
    assert len(rows) == N, f"map rows {len(rows)}"
    return rows


def lane_order(rows: list[str]) -> dict[tuple[int, int], int]:
    """Distance (in cells) of every lane cell from the entrance along the lanes."""
    start = [(r, c) for r in range(N) for c in range(N) if rows[r][c] == "E"]
    dist = {p: 0 for p in start}
    q = deque(start)
    while q:
        r, c = q.popleft()
        for dr, dc in ((1, 0), (-1, 0), (0, 1), (0, -1)):
            rr, cc = r + dr, c + dc
            if 0 <= rr < N and 0 <= cc < N and (rr, cc) not in dist and rows[rr][cc] in "=T":
                dist[(rr, cc)] = dist[(r, c)] + 1
                q.append((rr, cc))
    return dist


def buildable(rows, r, c) -> bool:
    return rows[r][c] == "."


def centre(r: int, c: int) -> tuple[int, int]:
    return c * CELL + CELL // 2, r * CELL + CELL // 2


def facing_to(r, c, tr, tc) -> int:
    """Heading clockwise from screen top (vision-interface §1.2) toward the target cell."""
    return int(round(math.degrees(math.atan2(tc - c, -(tr - r))))) % 360


def plan_good(rows: list[str], students: list[dict], role_ranged: set[str], variant: int = 0) -> dict[str, dict]:
    """Cooperative placement: cells next to the lane, spread along the path (melee close to the lane, ranged one cell
    further back), each facing the nearest lane cell — what the class would agree on (spec 3.3)."""
    lanes = lane_order(rows)
    if not lanes:
        raise ValueError("no lane")
    maxd = max(lanes.values())
    near, back = [], []
    for r in range(N):
        for c in range(N):
            if not buildable(rows, r, c):
                continue
            best = min(((abs(r - lr) + abs(c - lc), d, lr, lc) for (lr, lc), d in lanes.items()), default=None)
            if best is None:
                continue
            dd, d, lr, lc = best
            cheb = max(abs(r - lr), abs(c - lc))
            rec = (d, r, c, lr, lc)
            if cheb == 1:
                near.append(rec)
            elif cheb == 2:
                back.append(rec)
    out: dict[str, dict] = {}
    used: set[tuple[int, int]] = set()
    melee = [s for s in students if s["role"] not in role_ranged]
    ranged = [s for s in students if s["role"] in role_ranged]

    def spread(cells, group):
        cells = sorted(cells)
        n = len(group)
        for i, s in enumerate(group):
            k = min(len(cells) - 1, int((i + 0.5) * len(cells) / n)) if cells else 0
            # evenly spaced along the path; the next free cell if that one is taken
            order = list(range(k, len(cells))) + list(range(0, k))
            for j in order:
                d, r, c, lr, lc = cells[j]
                if (r, c) not in used:
                    used.add((r, c))
                    x, y = centre(r, c)
                    out[s["id"]] = {"x": x, "y": y, "heading_deg": facing_to(r, c, lr, lc), "cell": [r, c]}
                    break
            else:
                raise ValueError("not enough buildable cells")

    # After a loss the class talks it over and tries another formation (spec 3.3):
    #   0 spread along the whole path · 1 hold the second half of the path (enemies bunch up before the temple)
    #   2 everyone right at the lane (ranged too) · 3 hold the last third of the path
    if variant % 4 == 1:
        near = [c for c in near if c[0] >= maxd / 2] or near
        back = [c for c in back if c[0] >= maxd / 2] or back
    elif variant % 4 == 2:
        back = near
    elif variant % 4 == 3:
        near = [c for c in near if c[0] >= maxd * 2 / 3] + [c for c in back if c[0] >= maxd * 2 / 3] or near
        back = near
    spread(near + back, melee)
    spread(back + near, ranged)
    return out


def plan_bad(rows: list[str], students: list[dict]) -> dict[str, dict]:
    """The forced-loss placement: every piece in the cells farthest from any lane (nobody covers the path)."""
    lanes = lane_order(rows)
    cells = []
    for r in range(1, N - 1):
        for c in range(1, N - 1):
            if buildable(rows, r, c):
                dmin = min(max(abs(r - lr), abs(c - lc)) for (lr, lc) in lanes)
                cells.append((-dmin, r, c))
    cells.sort()
    out = {}
    for s, (_, r, c) in zip(students, cells):
        x, y = centre(r, c)
        out[s["id"]] = {"x": x, "y": y, "heading_deg": 0, "cell": [r, c]}
    return out


def placement_doc(pieces: list[dict], knobs: dict) -> dict:
    return {"format": "tensei-placement/1", "units": "lu", "pieces": pieces, "knobs": knobs}


class Renderer:
    """Runs vision's `render-placement` (its own venv, read-only use of the vision tree) with a frame cache."""

    def __init__(self, vision_dir: Path, py: Path, cache: Path, calib: Path):
        self.vision_dir, self.py, self.cache, self.calib = vision_dir, py, cache, calib
        cache.mkdir(parents=True, exist_ok=True)

    def render(self, doc: dict) -> Path:
        key = hashlib.sha256(json.dumps(doc, sort_keys=True).encode()).hexdigest()[:16]
        out = self.cache / key
        if (out / "truth.json").exists():
            return out
        tmp = self.cache / (key + ".tmp")
        shutil.rmtree(tmp, ignore_errors=True)
        tmp.mkdir()
        (tmp / "placement.json").write_text(json.dumps(doc))
        env = {**os.environ, "TENSEI_VISION_SIM_CALIB": str(self.calib)}
        r = subprocess.run([str(self.py), "-m", "tensei_vision", "render-placement", "--placement", str(tmp / "placement.json"),
                            "--out", str(tmp)], cwd=self.vision_dir, env=env, capture_output=True, text=True)
        if r.returncode != 0:
            raise RuntimeError("render failed: " + r.stderr[-800:])
        cfg = json.loads((tmp / "vision_config.json").read_text())
        cfg["source"]["path"] = str(out)
        (tmp / "vision_config.json").write_text(json.dumps(cfg))
        tmp.rename(out)
        self._prune(keep=12)
        return out

    def _prune(self, keep: int) -> None:
        dirs = sorted((d for d in self.cache.iterdir() if d.is_dir() and not d.name.endswith(".tmp")),
                      key=lambda d: d.stat().st_mtime, reverse=True)
        for d in dirs[keep:]:
            shutil.rmtree(d, ignore_errors=True)


TANK = {"tank", "shield", "anti_ranged"}
SUPPORT = {"healer", "regen", "reviver", "buffer"}


def perturb(rows: list[str], plan: dict[str, dict], seed: int, moves: int = 4) -> dict[str, dict]:
    """REQ-0015: the class's next idea after a loss — the heuristic layout with `moves` pieces moved by ≤ 2 cells
    (the validator's `perturbed_greedy`/`perturbed_front`; deterministic from `seed`)."""
    prog = lane_order(rows)
    out = {k: dict(v) for k, v in plan.items()}
    taken = {tuple(v["cell"]) for v in out.values()}
    ids = sorted(out)
    for k in range(moves):
        h = (seed * 2654435761 + k * 40503) & 0xFFFFFFFF
        sid = ids[h % len(ids)]
        r0, c0 = out[sid]["cell"]
        near = [(r, c) for r in range(r0 - 2, r0 + 3) for c in range(c0 - 2, c0 + 3)
                if 0 <= r < N and 0 <= c < N and (r, c) != (r0, c0) and (r, c) not in taken and buildable(rows, r, c)
                and min(((r - lr) ** 2 + (c - lc) ** 2) ** 0.5 for (lr, lc) in prog) <= 3.0]
        if not near:
            continue
        r, c = near[(h >> 8) % len(near)]
        taken.discard((r0, c0)); taken.add((r, c))
        (lr, lc) = min(prog, key=lambda lc_: ((lc_[0] - r) ** 2 + (lc_[1] - c) ** 2, prog[lc_]))
        x, y = centre(r, c)
        out[sid] = {"x": x, "y": y, "heading_deg": facing_to(r, c, lr, lc), "cell": [r, c]}
    return out


def plan_greedy(rows: list[str], students: list[dict], ranges: dict[str, int], front: float = 0.55) -> dict[str, dict]:
    """The stage pipeline's reference heuristic (tools/Tensei.StageGen Placement.cs `greedy_coverage`/`front_tank`),
    which the season's difficulty bands were validated with: tanks next to the lane at `front` of the path, supports
    near the tanks, everyone else where their basic-attack range covers the most lane (later lane cells weigh more)."""
    prog = lane_order(rows)
    n = max(prog.values()) + 1
    cand = [(r, c) for r in range(N) for c in range(N) if buildable(rows, r, c)
            and min(((r - lr) ** 2 + (c - lc) ** 2) ** 0.5 for (lr, lc) in prog) <= 3.0]
    used: set = set()
    out: dict[str, dict] = {}

    def dist_lane(cell):
        return min(((cell[0] - lr) ** 2 + (cell[1] - lc) ** 2) ** 0.5 for (lr, lc) in prog)

    def nearest(cell):
        return min(prog.items(), key=lambda kv: ((kv[0][0] - cell[0]) ** 2 + (kv[0][1] - cell[1]) ** 2, kv[1]))

    def coverage(cell, rc):
        return sum(1 + i / n for (lr, lc), i in prog.items() if (lr - cell[0]) ** 2 + (lc - cell[1]) ** 2 <= rc * rc)

    def crowd(cell):
        return sum(1 for u in used if abs(u[0] - cell[0]) <= 1 and abs(u[1] - cell[1]) <= 1)

    def best(score):
        b, bs = None, None
        for c in cand:
            if c in used:
                continue
            sc = score(c)
            if bs is None or sc > bs or (sc == bs and c < b):
                b, bs = c, sc
        return b

    def role(s):
        return 0 if s["role"] in TANK else 2 if s["role"] in SUPPORT else 1
    tanks = []
    for s in sorted(students, key=lambda s: (role(s), s["id"])):
        rc = 1 + ranges.get(s["id"], 5) // 4
        if role(s) == 0:
            c = best(lambda c: -dist_lane(c) * 10 - abs(nearest(c)[1] - front * n) * 0.5 - crowd(c))
            tanks.append(c)
        elif role(s) == 2 and tanks:
            c = best(lambda c: coverage(c, rc) * 0.3 - min(abs(t[0] - c[0]) + abs(t[1] - c[1]) for t in tanks) - crowd(c) * 2)
        else:
            c = best(lambda c: coverage(c, rc) - crowd(c) * 3)
        used.add(c)
        (lr, lc), _ = nearest(c)
        x, y = centre(*c)
        out[s["id"]] = {"x": x, "y": y, "heading_deg": facing_to(c[0], c[1], lr, lc), "cell": [c[0], c[1]]}
    return out
