#!/usr/bin/env bash
# Render the printable guides to A4 PDF with headless Chromium (REQ-0013).
#   tools/docs/render_pdfs.sh            → docs/guides/student/card-worksheet-ja.pdf, docs/guides/effects-ja.pdf
# Needs: a Chromium/Chrome binary (CHROME, or the Playwright cache under ~/class_tensei_state/cache/ms-playwright),
# pandoc (effect list Markdown → HTML), Noto Sans CJK JP.
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"
chrome="${CHROME:-}"
if [[ -z "$chrome" ]]; then
  for c in "$HOME"/class_tensei_state/cache/ms-playwright/chromium-*/chrome-linux/chrome; do [[ -x "$c" ]] && chrome="$c"; done
fi
[[ -x "$chrome" ]] || { echo "no chromium found (set CHROME)" >&2; exit 2; }
tmp="$(mktemp -d /tmp/tensei-pdf.XXXXXX)"; trap 'rm -rf "$tmp"' EXIT
pdf() {  # $1 = html file, $2 = output pdf
  "$chrome" --headless --no-sandbox --disable-gpu --no-pdf-header-footer --user-data-dir="$tmp/profile" \
    --print-to-pdf="$2" "file://$1" >/dev/null 2>&1
  [[ -s "$2" ]] || { echo "render failed: $2" >&2; exit 1; }
  echo "rendered $2"
}
pdf "$root/docs/guides/student/card-worksheet-ja.html" "$root/docs/guides/student/card-worksheet-ja.pdf"
# Effect list: generated Markdown (never edited by hand) → HTML with print CSS → PDF.
cat > "$tmp/effects.css" <<'CSS'
@page { size: A4; margin: 12mm 11mm; }
body { font-family: "Noto Sans CJK JP", "Noto Sans JP", sans-serif; font-size: 9pt; line-height: 1.4; color: #1d1d1f; background: #fff; }
h1 { font-size: 15pt; margin: 0 0 3mm; } h2 { font-size: 11.5pt; margin: 5mm 0 2mm; border-left: 3px solid #8a5a00; padding-left: 2mm; }
table { border-collapse: collapse; width: 100%; margin-bottom: 2mm; } tr { break-inside: avoid; }
th, td { border: 1px solid #777; padding: 1mm 1.5mm; vertical-align: top; text-align: left; }
th { background: #f3f0e8; } code { font-family: "Noto Sans Mono CJK JP", monospace; font-size: 8pt; }
CSS
pandoc -f gfm -t html5 --standalone --metadata title="効果の一覧" --css "$tmp/effects.css" \
  -V pagetitle="効果の一覧" "$root/docs/guides/effects-ja.md" -o "$tmp/effects.html"
# pandoc adds a title block; the Markdown already has its own H1.
sed -i '/<header id="title-block-header">/,/<\/header>/d' "$tmp/effects.html"
pdf "$tmp/effects.html" "$root/docs/guides/effects-ja.pdf"
