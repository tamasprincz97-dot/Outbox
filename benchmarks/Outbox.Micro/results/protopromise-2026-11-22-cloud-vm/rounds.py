import sys
import json,glob,re,collections,statistics as st
for f in sorted(glob.glob(sys.argv[1] + '/*P0*-report-full.json')):
    d=json.load(open(f)); rows=collections.defaultdict(dict)
    for b in d['Benchmarks']:
        p=b.get('Parameters','') ; rnd=re.search(r'Round=(\d+)',p).group(1)
        case=re.sub(r'&?Round=\d+','',p).strip('&') or '-'
        rows[case].setdefault(b['Method'],{})[rnd]=(b['Statistics']['Median'], b['Statistics']['StandardDeviation']/b['Statistics']['Mean']*100, b.get('Memory',{}).get('BytesAllocatedPerOperation'))
    print('##',f.split('.')[-2].split('-')[0])
    for case,arms in rows.items():
        c=arms['Control']
        for m,v in arms.items():
            if m=='Control': continue
            r=[v[k][0]/c[k][0] for k in sorted(c) if k in v]
            print(f"{case:28} {m:22} ratios {' '.join(f'{x:.2f}' for x in r)}  cv% {max(v[k][1] for k in v):.1f}/{max(c[k][1] for k in c):.1f}  B {c['1'][2]}->{v['1'][2]}")
