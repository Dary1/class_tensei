"""Provenance tag for files derived from a VRM avatar (REQ-0019 D6).

Every render, thumbnail, preview and PDF made from a unit's VRM carries a tag: a PNG text chunk (keyword `tensei`)
and the PDF keywords. `tools/secrecy/avatar_leaks.py` looks for these tags (and for exact hashes) in the class repo,
the public export kit and the dashboard data, so a private avatar's artefact that slips into a public place is caught
even after renaming. The tag strings are assembled at run time so that no source file contains them verbatim (the
scanners would otherwise flag their own source).
"""
from __future__ import annotations

from pathlib import Path

PNG_KEY = "tensei"
PNG_VALUE = "private" + "-avatar"
PDF_KEYWORD = "tensei" + "-" + PNG_VALUE
# raw byte patterns the scanners look for
PNG_NEEDLE = PNG_KEY.encode() + b"\x00" + PNG_VALUE.encode()
PDF_NEEDLE = PDF_KEYWORD.encode()


def tag_png(path: str | Path) -> None:
    """Rewrite a PNG with the provenance text chunk (pixels and dpi unchanged)."""
    from PIL import Image
    from PIL.PngImagePlugin import PngInfo
    p = Path(path)
    with Image.open(p) as im:
        im.load()
        info = PngInfo()
        info.add_text(PNG_KEY, PNG_VALUE)
        kw = {"pnginfo": info}
        if "dpi" in im.info:
            kw["dpi"] = im.info["dpi"]
        im.save(p, format="PNG", **kw)


def is_tagged(path: str | Path) -> bool:
    data = Path(path).read_bytes()
    return PNG_NEEDLE in data or PDF_NEEDLE in data
