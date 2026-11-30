"""Contact sheets + videos of the headless opening/ending renders (frames saved by CinematicsHost at 4 fps of
sequence time, 1920×1080 JPEG). Usage: python cine_report.py <run dir>"""
import glob, json, os, subprocess, sys
from PIL import Image, ImageDraw, ImageFont
run = sys.argv[1]
font = ImageFont.truetype('/usr/share/fonts/opentype/noto/NotoSansCJK-Regular.ttc', 22)
out = {}
for seq in ('opening', 'ending'):
    fs = sorted(glob.glob(os.path.join(run, seq, 'f_*.jpg')))
    if not fs: continue
    subprocess.run(['ffmpeg', '-loglevel', 'error', '-y', '-framerate', '4', '-pattern_type', 'glob', '-i', os.path.join(run, seq, 'f_*.jpg'),
                    '-vf', 'scale=1280:720', '-c:v', 'libx264', '-pix_fmt', 'yuv420p', '-crf', '28', os.path.join(run, f'{seq}.mp4')], check=False)
    n = 20; cols = 5; tw, th = 640, 360
    pick = [fs[int(i * (len(fs) - 1) / (n - 1))] for i in range(n)] if len(fs) >= n else fs
    rows = (len(pick) + cols - 1) // cols
    sheet = Image.new('RGB', (cols * tw, rows * (th + 30)), (12, 14, 20)); d = ImageDraw.Draw(sheet)
    for i, f in enumerate(pick):
        x, y = (i % cols) * tw, (i // cols) * (th + 30)
        sheet.paste(Image.open(f).resize((tw, th)), (x, y + 30))
        k = int(os.path.basename(f)[2:7]); d.text((x + 8, y + 2), f'{seq}  t≈{k / 4:.1f}s', fill=(230, 230, 240), font=font)
    sheet.save(os.path.join(run, f'{seq}_sheet.jpg'), quality=82)
    out[seq] = {'frames': len(fs), 'seconds': round(len(fs) / 4, 1)}
json.dump(out, open(os.path.join(run, 'cine_summary.json'), 'w'), indent=1)
print(json.dumps(out))
