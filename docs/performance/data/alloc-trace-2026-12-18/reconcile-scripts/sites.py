"""Per arm: library-attributable stacks (owner library or 3rd-party<-library, plus no-caller transport/Npgsql I/O loops) grouped by path, first non-BCL frame, nearest Princz frame and type."""
import collections, json, sys, os
D = sys.argv[1]
sys.path.insert(0, os.path.join(D, 'e2e', 'scripts'))
import analyze as A
COUNTS = {'rabbit': (117600, 117500, 95761), 'rabbit-copy': (67700, 63600, 44154), 'rabbit-msgpack': (83500, 82600, 64084),
          'rabbit-b512': (120300, 120300, 120230), 'rabbit-ef': (74800, 73900, 53150), 'amqp10': (95600, 95500, 70662),
          'amqp10-rerun': (120300, 120200, 106724), 'kafka': (117800, 117800, 90472), 'dekaf': (119700, 119600, 108233),
          'jetstream': (67400, 67300, 40219)}
out = {}
for arm, (p, d, c) in COUNTS.items():
    rows, meta = [], {}
    for line in open(os.path.join(D, 'e2e', 'stacks', arm + '.stacks.tsv'), encoding='utf-8'):
        line = line.rstrip('\n')
        if line.startswith('#'):
            h = line[1:].split('\t'); meta = dict(zip(h[::2], h[1::2])); continue
        x = line.split('\t'); rows.append((int(x[0]), x[2], x[3:]))
    total = sum(r[0] for r in rows); exact = float(meta['counter_alloc_bytes'])
    per = {'write': p, 'dispatch': d, 'inbox': c, 'unattributed': p}
    agg = collections.Counter()
    for b, t, fr in rows:
        own, site = A.classify(fr)
        pth = A.path(fr)
        lib = next((A.short(f) for f in fr if A.LIB.match(f)), '')
        agg[(pth, own, site, lib, t)] += exact * b / total / per[pth]
    out[arm] = [[k[0], k[1], k[2], k[3], k[4], round(v, 1)] for k, v in agg.most_common()]
json.dump(out, open('sites.json', 'w'), indent=0)
