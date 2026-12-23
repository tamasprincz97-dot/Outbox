"""Experiment 26: where producer slots spend their time, from --producer-diagnostics 1 reports.

writeAndCommit is one combined span: the outbox insert round trip and COMMIT. It holds no server flush time.
business is one round trip too: the pooled connection's session reset, BEGIN and the business insert.

Each 100 ms offer window is growing (more operations admitted than started), backlog (not growing, but more operations
queued than there are producers; a full queue drops offers and cannot grow) or steady. In stages.csv the percentiles of a
period belong to the operations that started in it, and its shares to the slot time inside its windows.
"""
import argparse
import csv
import json
from collections import Counter, defaultdict
from math import ceil
from pathlib import Path

from queue_timeline import BIN, MS, ticks

STAGES = [('acquire', 'startedMs', 'acquiredMs'), ('prepare', 'acquiredMs', 'preparedMs'),
          ('business', 'preparedMs', 'businessMs'), ('writeAndCommit', 'businessMs', 'committedMs'),
          ('release', 'committedMs', 'releasedMs')]
# Without scheduledMs: the harness waits with 100 ns resolution, so an offer can be recorded just before its schedule.
ORDER = ['offeredMs', 'startedMs', 'acquiredMs', 'preparedMs', 'businessMs', 'committedMs', 'releasedMs']
# The flush position stood still over at least two sampler intervals. They are a little shorter than 10 ms, so the limit
# lies between one and two. A stall runs from the first to the last tick that saw it: a lower bound.
STALL = 15 * MS
PERIODS = ('growing', 'backlog', 'steady')


def rank(values, q):
    return sorted(values)[ceil(len(values) * q) - 1] / MS if values else None


def spread(a, b, add):
    """Split the half-open span a..b over the 100 ms windows."""
    i = a // BIN
    while a < b:
        hi = min(b, (i + 1) * BIN)
        add(i, hi - a)
        a, i = hi, i + 1


def analyze_run(name, report, ops, samples, waits):
    def fail(message):
        raise ValueError(f'{name}: {message}')

    if report['producerDiagnostics'].get('error'):
        fail(f"sampler error: {report['producerDiagnostics']['error']}")
    if report['offeredMessages'] != report['admittedMessages'] + report['droppedBeforeCommit']:
        fail('offered != admitted + dropped')
    if len(ops) != report['producerTransactions']:
        fail(f"{len(ops)} operations, report has {report['producerTransactions']}")
    ops = [{f: ticks(float(row[f])) for f in ORDER} for row in ops]
    if any(any(o[a] > o[b] for a, b in zip(ORDER, ORDER[1:])) for o in ops):
        fail('operation timestamps out of order')
    producers = report['producers']
    active = 0
    # A release and a start at the same time do not overlap: -1 sorts first.
    for _, delta in sorted([(o['startedMs'], 1) for o in ops] + [(o['releasedMs'], -1) for o in ops]):
        active += delta
        if active > producers:
            fail(f'more than {producers} operations active at once')

    end = ticks(report['measurementWindowSeconds'] * 1000)
    if end % BIN or not end:
        fail('expected a whole number of 100 ms offer windows')
    count = ceil(max(end, max(o['releasedMs'] for o in ops) + 1) / BIN)
    windows = [dict(ms=i * BIN / MS, period='', admitted=0, starts=0, commits=0, releases=0,
                    **{f'{s}Ms': 0 for s, _, _ in STAGES}) for i in range(count)]
    index = lambda t: t // BIN
    for o in ops:
        for field, key in ('offeredMs', 'admitted'), ('startedMs', 'starts'), ('committedMs', 'commits'), \
                          ('releasedMs', 'releases'):
            windows[index(o[field])][key] += 1
        for stage, a, b in STAGES:
            def add(i, d, key=f'{stage}Ms'):
                windows[i][key] += d
            spread(o[a], o[b], add)

    rows = sorted(({k: float(v) if k.endswith('Ms') else int(v) for k, v in s.items() if v != ''} for s in samples),
                  key=lambda s: s['beforeMs'])
    for s in rows:
        s['mid'] = ticks((s['beforeMs'] + s['afterMs']) / 2)
    by_window = defaultdict(list)
    for s in rows:
        if 0 <= index(s['mid']) < count:
            by_window[index(s['mid'])].append(s)
    if not any(0 <= s['mid'] < end for s in rows):
        fail('no sampler tick in the offer window')

    stalls, first = [], None
    for prev, s in zip([None] + rows, rows):
        pending = s['insertLsn'] > s['flushLsn']
        if first is not None and not (pending and s['flushLsn'] == prev['flushLsn']):
            stalls.append((first['mid'], prev['mid']))
            first = None
        if first is None and pending:
            first = s
    if first is not None:
        stalls.append((first['mid'], rows[-1]['mid']))
    stalls = [(a, b) for a, b in stalls if b - a >= STALL and a < end]
    stall_ticks = Counter()
    for a, b in stalls:
        spread(a, b, lambda i, d: stall_ticks.update({i: d}))

    queued = active = 0
    last = None
    for i, w in enumerate(windows):
        queued += w['admitted'] - w['starts']
        active += w['starts'] - w['releases']
        stage_total = sum(w[f'{s}Ms'] for s, _, _ in STAGES)
        tick = by_window[i]
        w.update(queuedEnd=queued, activeEnd=active, idleMs=producers * BIN - stage_total,
                 samples=len(tick), flushStallMs=stall_ticks[i])
        for key, field in ('flushedBytes', 'flushLsn'), ('gcPauseMs', 'gcPauseMs'):
            w[key] = tick[-1][field] - (last or tick[0])[field] if tick else None
        w['maxPendingWorkItems'] = max(s['pendingWorkItems'] for s in tick) if tick else None
        last = tick[-1] if tick else last
        w['period'] = ('drain' if i * BIN >= end else 'growing' if w['admitted'] > w['starts']
                       else 'backlog' if queued > producers else 'steady')
        for key in [f'{s}Ms' for s, _, _ in STAGES] + ['idleMs', 'flushStallMs']:
            w[key] /= MS
    label = Path(name).stem
    windows_out = [dict(run=label, **w) for w in windows]

    cohorts = {'all': ops, 'slowest1pct': sorted(ops, key=lambda o: o['startedMs'] - o['releasedMs'])[:ceil(len(ops) / 100)]}
    for period in PERIODS:
        cohorts[period] = [o for o in ops if windows[index(o['startedMs'])]['period'] == period]
    stages = []
    for cohort, members in cohorts.items():
        row = dict(run=label, cohort=cohort, operations=len(members))
        times = {s: sum(w[f'{s}Ms'] for w in windows if w['period'] == cohort) * MS if cohort in PERIODS
                 else sum(o[b] - o[a] for o in members) for s, a, b in STAGES}
        slot = sum(times.values())
        for stage, a, b in STAGES:
            spans = [o[b] - o[a] for o in members]
            row.update({f'{stage}P50Ms': rank(spans, .5), f'{stage}P99Ms': rank(spans, .99),
                        f'{stage}MaxMs': max(spans) / MS if spans else None,
                        f'{stage}Share': times[stage] / slot if slot else None})
        waited = [o['startedMs'] - o['offeredMs'] for o in members]
        row.update(queueWaitP50Ms=rank(waited, .5), queueWaitP99Ms=rank(waited, .99))
        stages.append(row)

    period_of = {s['sample']: windows[index(s['mid'])]['period'] if 0 <= index(s['mid']) < count else None
                 for s in rows}
    backends = Counter()
    for row in waits:
        k = int(row['sample'])
        if k not in period_of:
            fail(f'wait row for unknown sample {k}')
        if period_of[k] in PERIODS:
            backends[period_of[k], row['role'], row['statement'], row['state'], row['wait'], int(row['old'])] += \
                int(row['backends'])
    totals = Counter()
    for key, n in backends.items():
        totals[key[:2]] += n
    wait_rows = [dict(run=label, period=p, role=r, statement=st, state=sa, wait=wt, old=old, backends=n,
                      share=n / totals[p, r]) for (p, r, st, sa, wt, old), n in sorted(backends.items())]

    sampled = lambda period: [i for i, w in enumerate(windows) if w['period'] == period and w['samples']]
    run = dict(run=label, operations=len(ops), samples=len(rows),
               stalls=len(stalls), longestStallMs=max((b - a for a, b in stalls), default=0) / MS,
               **{f'{p}Windows': len(sampled(p)) for p in PERIODS},
               **{f'{p}StallMs': sum(stall_ticks[i] for i in sampled(p)) / MS for p in PERIODS})
    return dict(stages=stages, windows=windows_out, waits=wait_rows, run=run)


def read_csv(path):
    with path.open(newline='') as f:
        return list(csv.DictReader(f))


def overhead(name, r):
    d = r.get('producerDiagnostics') or {}
    pick = lambda key, field: (r.get(key) or {}).get(field)
    return dict(run=name, diagnostics=int(bool(d)), drops=r['droppedBeforeCommit'],
                producerTransactionP50Ms=pick('producerTransactionMs', 'p50'),
                producerTransactionP99Ms=pick('producerTransactionMs', 'p99'),
                producerTransactionMeanMs=r.get('producerTransactionMeanMs'),
                scheduledToProducerCommitP99Ms=pick('scheduledToProducerCommitMs', 'p99'),
                scheduledToBusinessCommitP99Ms=pick('scheduledToBusinessCommitMs', 'p99'),
                cpuMicrosecondsPerMessage=pick('cpu', 'cpuMicrosecondsPerMessage'), durableScreen=r.get('durableScreen'),
                msPerWalSync=pick('postgresDisk', 'msPerWalSync'), walSyncsPerSecond=pick('postgresDisk', 'walSyncsPerSecond'),
                queryP50Ms=d.get('queryP50Ms'), queryP99Ms=d.get('queryP99Ms'), maxGapMs=d.get('maxGapMs'))


def write(path, rows):
    if not rows:
        return
    with path.open('x', newline='') as f:
        out = csv.DictWriter(f, list(rows[0]), lineterminator='\n')
        out.writeheader()
        out.writerows(rows)


def summary(result):
    stages = {row['cohort']: row for row in result['stages']}
    run = result['run']
    print(f"{run['run']}: stalls {run['stalls']}, windows " + ', '.join(f"{run[f'{p}Windows']} {p}" for p in PERIODS))
    print(f"  {'share of slots':<15}" + ''.join(f'{p:>9}' for p in PERIODS))
    for stage, _, _ in STAGES:
        cells = (stages[p][f'{stage}Share'] for p in PERIODS)
        print(f"  {stage:<15}" + ''.join(f'{c:9.3f}' if c is not None else f"{'-':>9}" for c in cells))
    old = [w for w in result['waits'] if w['period'] != 'steady' and (w['role'], w['old']) == ('producer', 1)]
    total = sum(w['backends'] for w in old)
    top = Counter()
    for w in old:
        top[f"{w['statement']} {w['wait']}"] += w['backends']
    print('  old producer waits, growing and backlog: ' + (', '.join(f'{k} {n / total:.2f}' for k, n in top.most_common(3))
                                                 if total else 'none'))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('output', type=Path, help='new directory for the CSV files')
    parser.add_argument('reports', type=Path, nargs='+')
    args = parser.parse_args()
    args.output.mkdir()
    collected = defaultdict(list)
    results = []
    for path in args.reports:
        r = json.loads(path.read_bytes())['report']
        if r.get('status') == 'incomplete':
            print(f'skipped, the run did not finish: {path}')
            continue
        collected['overhead'].append(overhead(path.stem, r))
        if not r.get('producerDiagnostics'):
            continue
        files = [path.with_suffix(f'.producer-{kind}.csv') for kind in ('ops', 'samples', 'waits')]
        result = analyze_run(str(path), r, *map(read_csv, files))
        for key in 'stages', 'windows', 'waits':
            collected[key] += result[key]
        collected['runs'].append(result['run'])
        results.append(result)
    for key, rows in collected.items():
        write(args.output / f'{key}.csv', rows)
    for result in results:
        summary(result)


if __name__ == '__main__':
    main()
