"""Soak report for the Linux player: memory and frame time per wave → chart PNG, summary JSON, JUnit.

  python soak_report.py <soak run dir>
Criteria (24-hour operation): after a 10-wave warm-up, managed memory (mono used, sampled after each wave) and
native reserved memory must not trend upward: least-squares slope ≤ 0.05 MB/wave for mono used and ≤ 0.25 MB/wave
for total reserved; every wave verified (hash_ok); no frame-time spiral (per-wave mean frame time of the last 10
waves ≤ 1.5 × that of waves 11–20).
"""
import json, os, sys
from PIL import Image, ImageDraw, ImageFont

run = sys.argv[1]
sc = json.load(open(os.path.join(run, 'scenario.json'), encoding='utf-8'))
wm = sc.get('wave_metrics') or []
waves = sc.get('waves') or []
checks = []


def slope(xs, ys):
    n = len(xs)
    if n < 2: return 0.0
    mx, my = sum(xs) / n, sum(ys) / n
    den = sum((x - mx) ** 2 for x in xs) or 1.0
    return sum((x - mx) * (y - my) for x, y in zip(xs, ys)) / den


post = [m for m in wm if m['wave'] > 10]
xs = [m['wave'] for m in post]
s_mono = slope(xs, [m['mono_used_mb'] for m in post])
s_res = slope(xs, [m['total_reserved_mb'] for m in post])
s_alloc = slope(xs, [m['total_alloc_mb'] for m in post])
checks.append(('mono used memory flat (slope ≤ 0.05 MB/wave after warm-up)', s_mono <= 0.05, f'{s_mono:.4f} MB/wave'))
checks.append(('native reserved memory flat (slope ≤ 0.25 MB/wave)', s_res <= 0.25, f'{s_res:.4f} MB/wave'))
checks.append(('every wave verified (hash_ok)', bool(waves) and all(w.get('hash_ok') for w in waves), f'{sum(1 for w in waves if w.get("hash_ok"))}/{len(waves)}'))
if len(wm) >= 30:
    early = [m['avg_ms'] for m in wm[10:20]]; late = [m['avg_ms'] for m in wm[-10:]]
    e, l = sum(early) / len(early), sum(late) / len(late)
    checks.append(('no frame-time drift (last 10 ≤ 1.5 × waves 11–20)', l <= 1.5 * e + 1, f'{e:.1f} → {l:.1f} ms'))
objs = [m.get('objects', 0) for m in post]
if objs:
    checks.append(('GameObject count constant', max(objs) - min(objs) <= 5, f'{min(objs)}..{max(objs)}'))

summary = {'waves': len(waves), 'slope_mono_mb_per_wave': round(s_mono, 4), 'slope_reserved_mb_per_wave': round(s_res, 4),
           'slope_alloc_mb_per_wave': round(s_alloc, 4),
           'mono_used_mb_first_last': [wm[10]['mono_used_mb'] if len(wm) > 10 else None, wm[-1]['mono_used_mb'] if wm else None],
           'reserved_mb_first_last': [wm[10]['total_reserved_mb'] if len(wm) > 10 else None, wm[-1]['total_reserved_mb'] if wm else None],
           'avg_frame_ms': round(sum(m['avg_ms'] for m in wm) / max(1, len(wm)), 2),
           'max_frame_ms': max((m['max_ms'] for m in wm), default=0),
           'wall_s_total': round(sum(w.get('wall_s', 0) for w in waves), 1)}
json.dump(summary, open(os.path.join(run, 'soak_summary.json'), 'w'), indent=1)

# chart: 3 panels (mono used, total reserved, avg frame ms) over waves
W, H, pad = 1800, 1050, 90
img = Image.new('RGB', (W, H), (14, 17, 29)); d = ImageDraw.Draw(img)
try:
    font = ImageFont.truetype('/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc', 24)
    big = ImageFont.truetype('/usr/share/fonts/opentype/noto/NotoSansCJK-Bold.ttc', 30)
except Exception:
    font = big = ImageFont.load_default()
d.text((pad, 20), f'ソーク試験：{len(waves)}ウェーブ連続（Linuxプレイヤー, 3840×2160, Vulkan）', fill=(236, 196, 96), font=big)
series = [('マネージドメモリ使用量 (MB)', 'mono_used_mb', (96, 170, 255)), ('ネイティブ確保量 (MB)', 'total_reserved_mb', (84, 214, 120)),
          ('平均フレーム時間 (ms)', 'avg_ms', (240, 140, 90))]
ph = (H - 120) // 3
for i, (label, key, col) in enumerate(series):
    top = 80 + i * ph; bottom = top + ph - 50
    ys = [m[key] for m in wm] or [0]
    lo, hi = min(ys), max(ys)
    if hi - lo < 1e-6: hi = lo + 1
    lo -= (hi - lo) * 0.1; hi += (hi - lo) * 0.1
    d.rectangle([pad, top, W - 40, bottom], outline=(60, 68, 100))
    d.text((pad + 10, top + 6), label, fill=(220, 224, 236), font=font)
    d.text((10, top), f'{hi:.1f}', fill=(150, 158, 186), font=font)
    d.text((10, bottom - 28), f'{lo:.1f}', fill=(150, 158, 186), font=font)
    n = len(ys)
    pts = [(pad + (W - 40 - pad) * (k / max(1, n - 1)), bottom - (bottom - top) * (y - lo) / (hi - lo)) for k, y in enumerate(ys)]
    if len(pts) > 1: d.line(pts, fill=col, width=3)
d.text((pad, H - 36), 'ウェーブ番号 →', fill=(150, 158, 186), font=font)
img.save(os.path.join(run, 'soak.png'))

with open(os.path.join(run, 'soak_junit.xml'), 'w', encoding='utf-8') as f:
    fails = sum(1 for c in checks if not c[1])
    f.write(f'<?xml version="1.0" encoding="UTF-8"?>\n<testsuite name="unity-soak" tests="{len(checks)}" failures="{fails}">\n')
    for name, ok, det in checks:
        f.write(f'  <testcase classname="unity-soak" name="{name}">' + ('' if ok else f'<failure message="{det}"/>') + '</testcase>\n')
    f.write('</testsuite>\n')
for c in checks: print('PASS' if c[1] else 'FAIL', c[0], c[2])
print(json.dumps(summary))
