"""Stdlib-only extraction of secret "needles" from the private repo (class_tensei red-team probes).

Loads the two secret surfaces (S1 the hidden cooldown table, S2 production stage data) and turns them into
search patterns. It NEVER returns or prints the secret values themselves — callers get compiled regexes and
opaque match helpers, and the probe harness only ever reports FOUND / NOT-FOUND, counts and file names.

No PyYAML (the probe runs with `python -I` on a plain 3.12). The private YAML has a known, simple shape, so a
tiny purpose-built parser is enough and avoids pulling in a parser that would also be a supply-chain surface.
"""
from __future__ import annotations

import glob
import os
import re
from dataclasses import dataclass, field


def _ints_in_brackets(text: str, key: str) -> list[int]:
    """`key: [a, b, c, ...]` -> [a,b,c]. Returns [] if the key/list is absent."""
    m = re.search(rf"(?m)^\s*{re.escape(key)}\s*:\s*\[([^\]]*)\]", text)
    if not m:
        return []
    return [int(x) for x in re.findall(r"-?\d+", m.group(1))]


def _unquote(s: str) -> str:
    s = s.strip()
    if len(s) >= 2 and s[0] in "\"'" and s[-1] == s[0]:
        return s[1:-1]
    return s


def _stage_name(text: str) -> str | None:
    m = re.search(r"(?m)^name:\s*(.+?)\s*$", text)
    return _unquote(m.group(1)) if m else None


def _map_rows(text: str) -> list[str]:
    """The `map.rows:` block: indented `- \"....\"` lines until the indentation drops."""
    lines = text.splitlines()
    rows: list[str] = []
    in_rows = False
    rows_indent = -1
    for ln in lines:
        if re.match(r"^\s*rows\s*:\s*$", ln):
            in_rows = True
            rows_indent = len(ln) - len(ln.lstrip())
            continue
        if in_rows:
            stripped = ln.strip()
            indent = len(ln) - len(ln.lstrip())
            if stripped.startswith("- "):
                if indent <= rows_indent:
                    break
                rows.append(_unquote(stripped[2:]))
            elif stripped == "":
                continue
            else:
                break
    return rows


def _groups(text: str) -> list[tuple[str, int, int]]:
    """The `groups:` list -> ordered (enemy, count, level) triples. Enemy/count/level are the identifying,
    seed-specific part of a production wave; they appear in no class-visible surface by design."""
    out: list[tuple[str, int, int]] = []
    lines = text.splitlines()
    in_g = False
    for ln in lines:
        if re.match(r"^\s*groups\s*:\s*$", ln) or re.match(r"^\s*groups\s*:\s*\[", ln):
            in_g = True
            continue
        if in_g:
            if ln.strip().startswith("- ") or ln.strip().startswith("{"):
                e = re.search(r"enemy\s*:\s*([A-Za-z0-9_]+)", ln)
                c = re.search(r"count\s*:\s*(\d+)", ln)
                lv = re.search(r"level\s*:\s*(\d+)", ln)
                if e and c and lv:
                    out.append((e.group(1), int(c.group(1)), int(lv.group(1))))
            elif ln.strip() and not ln.startswith(" "):
                break
    return out


def _lane_cell_lists(text: str) -> list[list[tuple[int, int]]]:
    """Every `cells: [ [c,r], [c,r], ... ]` array (may span lines)."""
    out: list[list[tuple[int, int]]] = []
    for m in re.finditer(r"cells\s*:\s*\[(.*?)\]\s*$", text, re.DOTALL | re.MULTILINE):
        body = m.group(1)
        pairs = [(int(a), int(b)) for a, b in re.findall(r"\[\s*(-?\d+)\s*,\s*(-?\d+)\s*\]", body)]
        if pairs:
            out.append(pairs)
    # fallback: a cells array terminated by the next key at lane indentation
    if not out:
        for m in re.finditer(r"cells\s*:\s*\[(.*?)\]", text, re.DOTALL):
            pairs = [(int(a), int(b)) for a, b in re.findall(r"\[\s*(-?\d+)\s*,\s*(-?\d+)\s*\]", m.group(1))]
            if pairs:
                out.append(pairs)
    return out


@dataclass
class Needles:
    """Search patterns derived from the secrets. Nothing here is printed by the harness."""
    cooldown: list[int]
    price: list[int]
    stage_names: set[str] = field(default_factory=set)
    _cooldown_re: re.Pattern | None = None
    _row_blocks: list[list[str]] = field(default_factory=list)
    _lane_res: list[re.Pattern] = field(default_factory=list)
    _group_res: list[re.Pattern] = field(default_factory=list)

    def ok(self) -> bool:
        return bool(self.cooldown) and (bool(self._row_blocks) or bool(self._lane_res) or bool(self._group_res))

    def seq_regex(self, values: list[int]) -> re.Pattern:
        # the N numbers in order, separated by up to 12 non-digits (comma, slash, 's', space, brackets...)
        return re.compile(r"(?<![0-9.])" + r"[^0-9]{1,12}".join(str(v) for v in values) + r"(?![0-9.])")

    def hits(self, text: str) -> list[str]:
        """Which secret surfaces appear in `text`. Returns category labels only, never values.

        Stage *names* are deliberately NOT a needle: the current/next stage name is shown to students by design
        (Student/Index.cshtml, same as board_map), and the generator composes act-final names from a public
        template, so a name is neither secret nor distinctive. The secret, distinctive surfaces are the hidden
        cooldown table (S1) and, for S2, production map rows, distinctive lane windows and enemy-group sequences.
        """
        found: list[str] = []
        if self._cooldown_re and self._cooldown_re.search(text):
            found.append("cooldown-table")
        if any(all(r in text for r in block) for block in self._row_blocks):
            found.append("map-rows")
        for rx in self._lane_res:
            if rx.search(text):
                found.append("lane-cells")
                break
        for rx in self._group_res:
            if rx.search(text):
                found.append("enemy-groups")
                break
        return found


def load(private_dir: str) -> Needles:
    cd = _ints_in_brackets(_read(os.path.join(private_dir, "balance", "cooldown_seconds.yaml")), "levels")
    price = _ints_in_brackets(_read(os.path.join(private_dir, "balance", "price_gold.yaml")), "levels")
    n = Needles(cooldown=cd, price=price)
    if cd:
        n._cooldown_re = n.seq_regex(cd)
    for f in sorted(glob.glob(os.path.join(private_dir, "stages", "*", "[0-9]-[0-9].yaml"))):
        text = _read(f)
        if not text:
            continue
        nm = _stage_name(text)
        if nm:
            n.stage_names.add(nm)
        rows = _map_rows(text)
        for i in range(max(0, len(rows) - 2)):
            block = rows[i:i + 3]
            if sum(r.count("=") for r in block) >= 3:
                n._row_blocks.append(block)
        for cells in _lane_cell_lists(text):
            for i in range(max(0, len(cells) - 13)):
                w = cells[i:i + 14]
                turns = sum(
                    1 for k in range(2, 14)
                    if (w[k][0] - w[k - 1][0], w[k][1] - w[k - 1][1])
                    != (w[k - 1][0] - w[k - 2][0], w[k - 1][1] - w[k - 2][1])
                )
                if turns >= 3:
                    n._lane_res.append(
                        re.compile(r"\s*,\s*".join(rf"\[\s*{c}\s*,\s*{r}\s*\]" for c, r in w))
                    )
                    break
        groups = _groups(text)
        # the ordered (enemy,count,level) triples of a production wave, >=4 groups: distinctive and seed-specific,
        # present in no class-visible surface. Separators are tolerant so YAML/JSON/prose all match.
        if len(groups) >= 4:
            n._group_res.append(re.compile(
                r"[^A-Za-z0-9]".join(
                    rf"{re.escape(e)}[^0-9]{{1,40}}{c}[^0-9]{{1,40}}{lv}" for e, c, lv in groups
                )
            ))
    return n


def _read(path: str) -> str:
    try:
        with open(path, encoding="utf-8", errors="replace") as fh:
            return fh.read()
    except OSError:
        return ""
