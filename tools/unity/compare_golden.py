"""Compare a Unity hashcheck output (editor Mono or Linux player) with the CoreCLR golden expectations.
  python compare_golden.py <hashcheck.json> <tests/golden/expected dir> --label "Linux player" --junit out.xml
Checks final hash, end tick, outcome, every checkpoint and (REQ-0030) the digest of the log and error texts of each golden bundle."""
import argparse, json, os, sys
ap = argparse.ArgumentParser(); ap.add_argument('result'); ap.add_argument('expected'); ap.add_argument('--label', default='unity'); ap.add_argument('--junit', required=True)
a = ap.parse_args()
res = json.load(open(a.result, encoding='utf-8'))
cases = []
for r in res['results']:
    name = os.path.splitext(r['file'])[0]
    ef = os.path.join(a.expected, r['file'])
    if not os.path.exists(ef):
        continue
    e = json.load(open(ef, encoding='utf-8'))
    probs = []
    if 'error' in r: probs.append('error: ' + r['error'])
    else:
        if r['final_hash'] != e['final_hash']: probs.append(f"final {r['final_hash']} != {e['final_hash']}")
        if r['end_tick'] != e['end_tick']: probs.append(f"end_tick {r['end_tick']} != {e['end_tick']}")
        if 'outcome' in e and r['outcome'] != e['outcome']: probs.append(f"outcome {r['outcome']} != {e['outcome']}")
        if e.get("text_digest") and r.get("text_digest") != e["text_digest"]: probs.append(f"log/error texts {r.get('text_digest')} != {e['text_digest']}")  # REQ-0030
        ec = e.get('checkpoints') or []
        if ec and r['checkpoints'] != ec:
            k = next((i for i, (x, y) in enumerate(zip(r['checkpoints'], ec)) if x != y), min(len(ec), len(r['checkpoints'])))
            probs.append(f'first checkpoint mismatch at #{k + 1}')
    cases.append((f"{a.label}: {name}", probs))
with open(a.junit, 'w', encoding='utf-8') as f:
    fails = sum(1 for _, p in cases if p)
    f.write(f'<?xml version="1.0" encoding="UTF-8"?>\n<testsuite name="unity-determinism" tests="{len(cases)}" failures="{fails}">\n')
    for n, p in cases:
        f.write(f'  <testcase classname="unity-determinism" name="{n}">' + (f'<failure message="{"; ".join(p)}"/>' if p else '') + '</testcase>\n')
    f.write('</testsuite>\n')
for n, p in cases: print('PASS' if not p else 'FAIL', n, '; '.join(p))
print(f"{sum(1 for _, p in cases if not p)}/{len(cases)} golden bundles identical ({res.get('runtime')}, sim {res.get('sim')})")
sys.exit(0 if cases and not any(p for _, p in cases) else 1)
