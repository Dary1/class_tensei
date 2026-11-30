#!/usr/bin/env python3
"""Check relative links and image/SVG references in the guides (REQ-0013).
Usage: tools/docs/check_links.py [files...]   (default: README.md, hardware/**/*.md|svg, docs/guides/**/*.md|html)
Exit 1 if a relative target does not exist. External links (http, https, mailto) are not fetched."""
import re, sys
from pathlib import Path

root = Path(__file__).resolve().parents[2]
if len(sys.argv) > 1:
    files = [Path(a).resolve() for a in sys.argv[1:]]
else:
    files = [root / "README.md"]
    files += sorted((root / "hardware").glob("**/*.md")) + sorted((root / "docs" / "guides").glob("**/*.md"))
    files += sorted((root / "docs" / "guides").glob("**/*.html"))
md_link = re.compile(r"\]\(([^)\s]+)\)")
html_link = re.compile(r"""(?:href|src)=["']([^"']+)["']""")
bad, n = [], 0
for f in files:
    text = f.read_text(encoding="utf-8")
    # ignore fenced code blocks
    text = re.sub(r"```.*?```", "", text, flags=re.S)
    targets = md_link.findall(text) + (html_link.findall(text) if f.suffix == ".html" else [])
    for t in targets:
        if re.match(r"^(https?:|mailto:|#)", t) or "<" in t:
            continue
        n += 1
        p = (f.parent / t.split("#")[0]).resolve()
        if not p.exists():
            bad.append(f"{f.relative_to(root)} -> {t}")
print(f"checked {n} links in {len(files)} files")
for b in bad:
    print("MISSING", b)
sys.exit(1 if bad else 0)
