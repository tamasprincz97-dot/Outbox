"""Merge static traces, fable verdicts and merged areas into one inventory (step 1).

usage: python merge.py <data dir> [work dir]   writes inventory_raw.json (pre-measurement) to the work dir, by default this folder

Two areas can report the same file, line and allocation type. The first entry wins, and the areas are read in a fixed order:
the already merged areas (merged_*.json), then the traces (trace_*.json), each by file name. The other entry stays under
`duplicates` with its own verdict, frequency and bytes; reconcile.py lists the pairs whose frequencies differ.
"""
import glob, json, os, re, sys

D = sys.argv[1]
W = sys.argv[2] if len(sys.argv) > 2 else os.path.dirname(os.path.abspath(__file__))
S = os.path.join(D, 'static')
load = lambda p: json.load(open(p, encoding='utf-8'))

entries, refuted = [], []


def add(f, area, verdict, reason, source):
    e = dict(f)
    e.pop('area', None)
    e['areas'] = [area]
    e['ids'] = [f['id']]
    e['verdict'] = verdict
    e['verdictReason'] = reason
    e['source'] = source
    entries.append(e)


merged_areas = {}
for p in sorted(glob.glob(os.path.join(S, 'merged_*.json'))):  # glob order depends on the file system
    m = load(p)
    merged_areas[m['area']] = m
    for f in m['findings']:
        v = f.get('verdict') or 'unverified'
        add(f, m['area'], v, f.get('verdictReason'), 'added-by-reviewer' if v == 'added-by-reviewer' else 'static')
    for r in m.get('refuted', []):
        refuted.append(dict(r, area=m['area']))

for p in sorted(glob.glob(os.path.join(S, 'trace_*.json'))):
    area = os.path.basename(p)[6:-5]
    if area in merged_areas:
        continue
    t = load(p)
    vp = os.path.join(S, f'fable-verify_{area}.json')
    ver = load(vp) if os.path.exists(vp) else None
    vmap = {v['id']: v for v in (ver or {}).get('verdicts', [])}
    for f in t['findings']:
        v = vmap.get(f['id'])
        if v is None:
            add(f, area, 'unverified', None, 'static')
            continue
        if v['verdict'] == 'refuted':
            refuted.append(dict(f, area=area, verdict='refuted', verdictReason=v.get('reason')))
            continue
        f2 = dict(f)
        if v['verdict'] == 'corrected':
            f2.update(v.get('corrected') or {})
        add(f2, area, v['verdict'], v.get('reason'), 'static')
    for m in (ver or {}).get('missed', []):
        add(m, area, 'added-by-reviewer', None, 'added-by-reviewer')

# dedupe by file + line + allocType
norm = lambda s: re.sub(r'\s+', ' ', str(s or '')).strip().lower()
byk, out = {}, []
for e in entries:
    k = (norm(e.get('file')), e.get('line'), norm(e.get('allocType')))
    if k in byk:
        o = byk[k]
        for a in e['areas']:
            if a not in o['areas']:
                o['areas'].append(a)
        o['ids'] += [i for i in e['ids'] if i not in o['ids']]
        o.setdefault('duplicates', []).append({'id': e['id'], 'area': e['areas'][0], 'verdict': e['verdict'],
                                               'frequency': e.get('frequency'), 'bytesEach': e.get('bytesEach')})
        continue
    byk[k] = e
    out.append(e)

UNIT = re.compile(r'(\d[\d,]*(?:\.\d+)?)\s*(?:(?:-|to|–)\s*(\d[\d,]*(?:\.\d+)?))?\s*(KB|MB|B)\b')


def estimate(text):
    """Midpoint of the first 'N B', 'N-M B', 'N KB' figure in bytesEach; None if absent."""
    m = UNIT.search(str(text or ''))
    if not m:
        return None
    lo = float(m.group(1).replace(',', ''))
    hi = float(m.group(2).replace(',', '')) if m.group(2) else lo
    mul = {'B': 1, 'KB': 1024, 'MB': 1 << 20}[m.group(3)]
    return round((lo + hi) / 2 * mul)


NUM = re.compile(r'(\d[\d,]*(?:\.\d+)?)\s*(?:(?:-|to|–)\s*(\d[\d,]*(?:\.\d+)?))?')


def estimate2(text):
    t = str(text or '')
    v = estimate(t)
    if v is None:
        m = NUM.search(t)
        if m and not t.lower().startswith(('unknown', 'managed size', 'below')):
            lo = float(m.group(1).replace(',', ''))
            hi = float(m.group(2).replace(',', '')) if m.group(2) else lo
            v = round((lo + hi) / 2)
    return v


for e in out:
    t = str(e.get('bytesEach') or '')
    e['payloadSized'] = bool(re.search(r'payload|\+ length|length \(|scales with|size of the', t, re.I))
    e['bytesEstimate'] = estimate2(t)
    e['measured'] = None

json.dump({'entries': out, 'refuted': refuted}, open(os.path.join(W, 'inventory_raw.json'), 'w', encoding='utf-8'), indent=1)
print(len(entries), 'findings ->', len(out), 'after dedupe;', len(refuted), 'refuted;', sum(1 for e in out if e['bytesEstimate'] is None), 'without a byte figure')
