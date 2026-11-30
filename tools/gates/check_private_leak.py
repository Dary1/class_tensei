#!/usr/bin/env python3
"""Fails if hidden data of the private repo, or a private avatar, appears in the class repo (spec 3.8, 3.9; D8;
REQ-0008; avatars: REQ-0019 via tools/secrecy/avatar_leaks.py):
  * the production cooldown table (its 10 seconds values as a sequence, any separators), and
  * production stage data (3 consecutive map rows containing road cells, or the first 10 cells of any lane).
Teacher-side check — it needs the private repo, so it runs on devserver: in tools/forgejo/sync.sh before every push to
Forgejo (the push is blocked on a hit) and as a test. It never prints the hidden values.
Usage: check_private_leak.py [--repo DIR] [--private DIR] [--rev HEAD]     exit 1 = leak found
"""
import argparse
import re
import subprocess
import sys
from pathlib import Path

import yaml

SKIP_EXT = (".png", ".jpg", ".jpeg", ".vrm", ".dll", ".ttc", ".ttf", ".wav", ".ogg", ".mp4", ".zst", ".gz")


def class_files(repo: str, rev: str):
    names = subprocess.run(["git", "-C", repo, "ls-tree", "-r", "--name-only", rev],
                           capture_output=True, text=True, check=True).stdout.splitlines()
    for n in names:
        if n.lower().endswith(SKIP_EXT):
            continue
        data = subprocess.run(["git", "-C", repo, "show", f"{rev}:{n}"], capture_output=True).stdout
        if len(data) <= 2_000_000:
            yield n, data.decode("utf-8", "replace")


def block_in(text: str, block: list[str]) -> bool:
    """The three rows appear in order and close together (a copied map), not merely somewhere in the file."""
    start = 0
    while True:
        i = text.find(block[0], start)
        if i < 0:
            return False
        j = text.find(block[1], i + len(block[0]))
        if 0 <= j - (i + len(block[0])) <= 40:
            k = text.find(block[2], j + len(block[1]))
            if 0 <= k - (j + len(block[1])) <= 40:
                return True
        start = i + 1


def needles(priv: Path):
    table = yaml.safe_load((priv / "balance" / "cooldown_seconds.yaml").read_text())["levels"]
    seq = re.compile(r"(?<![0-9])" + r"[^0-9]{1,12}".join(str(v) for v in table) + r"(?![0-9])")
    rows_needles, lane_needles = [], []
    for f in sorted((priv / "stages").rglob("*.yaml")):
        if f.name == "manifest.yaml":
            continue
        try:
            st = yaml.safe_load(f.read_text()) or {}
        except yaml.YAMLError:
            continue
        m = st.get("map") or {}
        rows = m.get("rows") or []
        for i in range(max(0, len(rows) - 2)):
            block = rows[i:i + 3]
            # REQ-0015: a block is evidence only if it is distinctive — lane cells AND a seeded obstacle, never the generic
            # outer ring; obstacle-free blocks ("~..===========...~" under the ring) occur in hand-made test maps too
            # (false positives on unity/…/Tests/Data and golden bundles after the season was regenerated)
            if (sum(r.count("=") for r in block) >= 3 and any("#" in r for r in block)
                    and not any(set(r) == {"~"} for r in block)):
                rows_needles.append(block)
        for lane in m.get("lanes") or []:
            cells = lane.get("cells") or []
            # a distinctive window: 14 consecutive cells with ≥ 3 turns, in [c, r] list syntax (YAML or JSON) — plain
            # straight runs (common in test maps and golden bundles) are not evidence of a leak
            for i in range(max(0, len(cells) - 13)):
                w = cells[i:i + 14]
                turns = sum(1 for k in range(2, 14)
                            if (w[k][0] - w[k - 1][0], w[k][1] - w[k - 1][1]) != (w[k - 1][0] - w[k - 2][0], w[k - 1][1] - w[k - 2][1]))
                if turns >= 3:
                    lane_needles.append(re.compile(r"\s*,\s*".join(rf"\[\s*{c}\s*,\s*{r}\s*\]" for c, r in w)))
                    break
    return seq, rows_needles, lane_needles


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--repo", default=str(Path(__file__).resolve().parents[2]))
    ap.add_argument("--private", default=str(Path.home() / "class_tensei_state" / "private"))
    ap.add_argument("--rev", default="HEAD")
    a = ap.parse_args()
    seq, rows_needles, lane_needles = needles(Path(a.private))
    hits = []
    for name, text in class_files(a.repo, a.rev):
        if seq.search(text):
            hits.append((name, "hidden cooldown table"))
        if any(block_in(text, b) for b in rows_needles):
            hits.append((name, "production map rows"))
        if any(rx.search(text) for rx in lane_needles):
            hits.append((name, "production lane cells"))
    # REQ-0019: private avatars (VRMs and everything rendered from them) never enter the class repo / Forgejo
    sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "secrecy"))
    import avatar_leaks
    for name, why in avatar_leaks.scan_git(a.repo, a.rev, avatar_leaks.store_hashes(avatar_leaks.DEFAULT_STORES)):
        hits.append((name, f"private avatar ({why})"))
    for n, why in hits:
        print(f"LEAK {why}: {n}")
    print(f"checked {a.rev}: {len(hits)} leak(s) ({len(rows_needles)} row blocks, {len(lane_needles)} lanes, 1 table)")
    return 1 if hits else 0


if __name__ == "__main__":
    sys.exit(main())
