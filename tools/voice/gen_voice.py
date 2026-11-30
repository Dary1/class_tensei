"""King's voice, generated offline (spec 4.7, D10, 50-unity-client §9).

  python tools/voice/gen_voice.py --class-list roster.json --out ~/class_tensei_state/server/voice

Uses the HTTP API of a locally running Style-Bert-VITS2 server (--api; read-only use: only GET /models/info and
GET /voice). Only the nickname reading and fixed king lines are sent, to a local service.
Regenerates a file only when its text or the voice settings change (manifest.json with a hash per line), so a real
class list can be dropped in later: `--class-list` accepts the cabinet roster JSON ({"units":[{"id","display_name",
"reading"?}]}) or a CSV `id,reading`. Fallback when the API is unusable: pyopenjtalk (installed into our own venv under
~/class_tensei_state/venvs/voice) — `--engine openjtalk`.
"""
import argparse, csv, hashlib, io, json, os, sys, time, urllib.parse, urllib.request, wave

KING_LINES = {
    'intro': 'よくぞ参った、異世界の勇者たちよ。',
    'intro2': 'この神殿は、魔王の軍勢に狙われておる。そなたらの力を貸してほしい。',
    'call_all': 'これより、一人ずつ名を呼ぶ。',
    'outro': '神殿を守るのだ。頼んだぞ、勇者たちよ。',
    'ending': 'よくぞ守り抜いた。さあ、元の世界へ帰るがよい。',
    'ending2': 'そなたらのことは、決して忘れぬ。',
}
CALL = '{reading}よ、前へ。'

ap = argparse.ArgumentParser()
ap.add_argument('--class-list', required=True)
ap.add_argument('--out', default=os.path.expanduser('~/class_tensei_state/server/voice'))
ap.add_argument('--api', default='http://127.0.0.1:5000')
ap.add_argument('--model', default='jvnv-M2-jp', help='model directory name as listed by /models/info')
ap.add_argument('--style', default='Neutral')
ap.add_argument('--length', type=float, default=1.15, help='speech length factor (>1 = slower, more solemn)')
ap.add_argument('--engine', default='sbv2', choices=['sbv2', 'openjtalk'])
a = ap.parse_args()


def load_class(path):
    if path.endswith('.csv'):
        return [(r['id'], r.get('reading') or r['id']) for r in csv.DictReader(open(path, encoding='utf-8'))]
    d = json.load(open(path, encoding='utf-8'))
    return [(u['id'], u.get('reading') or u.get('display_name') or u['id']) for u in d['units']]


def model_id():
    info = json.load(urllib.request.urlopen(a.api + '/models/info', timeout=10))
    for k, v in info.items():
        if v['config_path'].split('/')[1] == a.model:
            return int(k)
    raise SystemExit(f'model {a.model} not served; available: ' + ', '.join(v['config_path'].split('/')[1] for v in info.values()))


def sbv2(text, mid):
    q = urllib.parse.urlencode({'text': text, 'model_id': mid, 'style': a.style, 'length': a.length, 'language': 'JP'})
    for attempt in range(3):
        try:
            return urllib.request.urlopen(f'{a.api}/voice?{q}', timeout=120).read()
        except Exception as e:
            if attempt == 2: raise
            time.sleep(2)


def openjtalk(text):
    import numpy as np, pyopenjtalk  # noqa: only in the fallback venv
    x, sr = pyopenjtalk.tts(text)
    buf = io.BytesIO()
    with wave.open(buf, 'wb') as w:
        w.setnchannels(1); w.setsampwidth(2); w.setframerate(sr); w.writeframes(np.clip(x, -32768, 32767).astype('int16').tobytes())
    return buf.getvalue()


os.makedirs(os.path.join(a.out, 'king'), exist_ok=True)
man_path = os.path.join(a.out, 'manifest.json')
manifest = json.load(open(man_path, encoding='utf-8')) if os.path.exists(man_path) else {}
mid = model_id() if a.engine == 'sbv2' else None
jobs = [(f'king/{k}.wav', t) for k, t in KING_LINES.items()] + [(f'{sid}.wav', CALL.format(reading=r)) for sid, r in load_class(a.class_list)]
made = skipped = 0
for rel, text in jobs:
    key = hashlib.sha256(f'{a.engine}|{a.model}|{a.style}|{a.length}|{text}'.encode()).hexdigest()[:16]
    dst = os.path.join(a.out, rel)
    if manifest.get(rel, {}).get('key') == key and os.path.exists(dst):
        skipped += 1; continue
    data = sbv2(text, mid) if a.engine == 'sbv2' else openjtalk(text)
    with wave.open(io.BytesIO(data)) as w:
        dur = w.getnframes() / w.getframerate()
    open(dst + '.tmp', 'wb').write(data); os.replace(dst + '.tmp', dst)
    manifest[rel] = {'key': key, 'text': text, 'seconds': round(dur, 2), 'engine': a.engine, 'model': a.model}
    made += 1
    print(f'{rel}: {dur:.2f}s  {text}', flush=True)
json.dump(manifest, open(man_path, 'w', encoding='utf-8'), ensure_ascii=False, indent=1)
print(f'generated {made}, unchanged {skipped}, total {len(jobs)} → {a.out}')
