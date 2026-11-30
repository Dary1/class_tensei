"""Check a headless Linux-player run (tools/unity/run_linux_headless.sh) and prepare dashboard artifacts.

  python check_artifacts.py <run_dir> --suite unity-linux-headless --reference <scan_board_2160.png> --junit out.xml --sheet sheet.jpg

Checks (in addition to the protocol double's own checks in scenario.json):
  * scan_screen.png: columns 0–2159 equal the vision reference byte for byte; pane columns 2160–2399 are SCAN_BG
    (16,16,16) and the rest of the pane is ≤ (64,64,64) (vision-interface §2.1)
  * every capture is 3840×2160
  * layout rectangles (from the double)
Writes a JUnit file and a contact sheet (JPEG) of all captures.
"""
import argparse, json, os, sys, time
import numpy as np
from PIL import Image, ImageDraw, ImageFont

ap = argparse.ArgumentParser()
ap.add_argument('run')
ap.add_argument('--suite', default='unity-linux-headless')
ap.add_argument('--reference', required=False)
ap.add_argument('--junit', required=True)
ap.add_argument('--sheet', required=False)
ap.add_argument('--cols', type=int, default=4)
a = ap.parse_args()

checks = []
sc = json.load(open(os.path.join(a.run, 'scenario.json'), encoding='utf-8')) if os.path.exists(os.path.join(a.run, 'scenario.json')) else {'checks': [], 'captures': {}}
for c in sc.get('checks', []):
    checks.append((c['name'], c['ok'], c.get('detail', '')))

pngs = sorted(f for f in os.listdir(a.run) if f.endswith('.png'))
for f in pngs:
    im = Image.open(os.path.join(a.run, f))
    checks.append((f'{f} is 3840×2160', im.size == (3840, 2160), str(im.size)))

if a.reference and os.path.exists(os.path.join(a.run, 'scan_screen.png')):
    shot = np.asarray(Image.open(os.path.join(a.run, 'scan_screen.png')).convert('RGB'))
    ref = np.asarray(Image.open(a.reference).convert('RGB'))
    board = shot[:, :2160, :]
    diff = int(np.count_nonzero(np.any(board != ref, axis=2)))
    checks.append(('scan screen board area byte-identical to vision reference', diff == 0, f'{diff} differing pixels'))
    strip = shot[:, 2160:2400, :]
    checks.append(('scan screen pane x 2160–2399 is SCAN_BG (16,16,16)', bool(np.all(strip == 16)), f'{int(np.count_nonzero(np.any(strip != 16, axis=2)))} px off'))
    checks.append(('scan screen pane ≤ (64,64,64)', int(shot[:, 2160:, :].max()) <= 64, f'max {int(shot[:, 2160:, :].max())}'))
    # the whole-window reference of the vision track, if present next to the board reference
    full = os.path.join(os.path.dirname(a.reference), 'scan_screen_3840x2160.png')
    if os.path.exists(full):
        fr = np.asarray(Image.open(full).convert('RGB'))
        d2 = int(np.count_nonzero(np.any(shot[:, :2400, :] != fr[:, :2400, :], axis=2)))
        checks.append(('scan screen x 0–2399 identical to scan_screen_3840x2160.png', d2 == 0, f'{d2} px'))

# JUnit
with open(a.junit, 'w', encoding='utf-8') as f:
    fails = sum(1 for _, ok, _ in checks if not ok)
    f.write(f'<?xml version="1.0" encoding="UTF-8"?>\n<testsuite name="{a.suite}" tests="{len(checks)}" failures="{fails}" time="0">\n')
    for name, ok, detail in checks:
        n = name.replace('&', '&amp;').replace('<', '&lt;').replace('"', '&quot;')
        if ok:
            f.write(f'  <testcase classname="{a.suite}" name="{n}"/>\n')
        else:
            d = str(detail).replace('&', '&amp;').replace('<', '&lt;').replace('"', '&quot;')
            f.write(f'  <testcase classname="{a.suite}" name="{n}"><failure message="{d}"/></testcase>\n')
    f.write('</testsuite>\n')

# contact sheet
if a.sheet and pngs:
    tw, th = 960, 540
    cols = a.cols
    rows = (len(pngs) + cols - 1) // cols
    sheet = Image.new('RGB', (cols * tw, rows * (th + 44)), (12, 14, 20))
    d = ImageDraw.Draw(sheet)
    try:
        font = ImageFont.truetype('/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc', 26)
    except Exception:
        font = ImageFont.load_default()
    for i, f in enumerate(pngs):
        im = Image.open(os.path.join(a.run, f)).convert('RGB').resize((tw, th), Image.LANCZOS)
        x, y = (i % cols) * tw, (i // cols) * (th + 44)
        sheet.paste(im, (x, y + 44))
        d.text((x + 12, y + 8), f[:-4], fill=(230, 230, 240), font=font)
    sheet.save(a.sheet, quality=82)

for name, ok, detail in checks:
    if not ok: print('FAIL', name, detail)
print(f'{sum(1 for c in checks if c[1])}/{len(checks)} checks passed')
sys.exit(0 if all(ok for _, ok, _ in checks) else 1)
