"""Turns analyzer stack dumps (<arm>.stacks.tsv) into markdown tables: types, owners, call sites, paths.

usage: python analyze.py <arm.stacks.tsv> <produced> <dispatched> <consumed> [top]
  counts are the messages produced, dispatched and consumed in the trace window (database counts before and after).
  B/msg columns: the alloc-rate counter's exact bytes for the window x share, each stack divided by the message count
  of its path (write: produced, dispatch: dispatched, inbox: consumed).
Owner rules (frames read from the allocation site upward; BCL frames are skipped):
  library            first non-BCL frame is Princz.*
  harness            first non-BCL frame is harness code (Outbox.EndToEnd, Experiments)
  3rd-party<-library first non-BCL frame is a third-party package and the nearest Princz/harness frame above it is Princz
  3rd-party<-harness same, nearest is harness
  3rd-party (no caller) no Princz or harness frame on the stack (an async continuation or an I/O loop)
Path rules: the frame nearest the allocation site that matches a path marker decides; no match = unattributed.
"""
import collections, re, sys

BCL = re.compile(r'^(System\.|Microsoft\.Win32|Interop|Internal\.|\?!|<Module>|Microsoft\.CSharp)')
LIB = re.compile(r'^Princz\.')
HARNESS = re.compile(r'^(Outbox\.EndToEnd|Experiments)')
PATHS = [
    ('inbox', re.compile(r'Inbox|Workload\.Validate|Workload\+<ProcessAsync>|HandleBasicDeliver|AsyncConsumerDispatcher|'
                         r'Consume|Subscribe|Receiver|ReceiveAsync|FetchAsync|DeliverAsync|<RunRabbitAsync>b__|'
                         r'<RunKafka|<RunJetStream|<RunAmqp|Settle')),
    ('dispatch', re.compile(r'OutboxDispatcher|OutboxPipeline|OutboxStore|Publish|ConfirmedChannel|HandleBasicAck|'
                            r'OutboxProcessor|Dispatch(?!er\+<ProcessChannel)|Produce(?!Paced)|Sender|SendAsync|Flush')),
    ('write', re.compile(r'OutboxUnitOfWork|AddOutboxMessage|OutboxWriter|Serializer\.Serialize|ProducePacedAsync|'
                         r'CommitGroupAsync|WriteProducerBusiness|OutboxInterceptor|SaveChanges|BinaryImport|Copy')),
]


def short(frame):
    f = frame.split('(')[0]
    f = re.sub(r'`\d+(\[[^\]]*\])?', '', f)
    f = re.sub(r'\+<([^>]+)>d__\d+', r'.\1', f)
    f = re.sub(r'<([^>]+)>g__(\w+)\|[\w]+', r'\1.\2', f)
    f = re.sub(r'\.MoveNext$', '', f)
    return f


def package(frame):
    parts = frame.split('.')
    return '.'.join(parts[:2]) if parts[0] in ('Microsoft', 'Npgsql') and len(parts) > 1 and parts[0] == 'Microsoft' else parts[0]


def classify(frames):
    # The test consumer's check decodes every delivered body through the library serializer (inlined, so no Princz
    # frame) into a BenchmarkEvent; kept apart because it is harness work that dominates every arm.
    caller0 = next((f for f in frames if LIB.match(f) or HARNESS.match(f)), '')
    decoding = any(f.startswith('MessagePack.') or (f.startswith('System.Text.Json') and ('Deserialize' in f or 'ReadCore' in f))
                   for f in frames)
    if any('Workload.Validate' in f for f in frames) or (decoding and HARNESS.match(caller0)):
        first = next((f for f in frames if not BCL.match(f)), '')
        return 'harness: payload decode (Validate)', f'{package(first)}: {short(first)}'
    first = next((f for f in frames if not BCL.match(f)), None)
    if first is None:
        return 'BCL/runtime only', '(no user frame)'
    if LIB.match(first):
        return 'library', short(first)
    if HARNESS.match(first):
        return 'harness', short(first)
    caller = next((f for f in frames if LIB.match(f) or HARNESS.match(f)), None)
    pkg = package(first)
    if caller is None:
        return '3rd-party (no caller)', f'{pkg}: {short(first)}'
    return ('3rd-party<-library' if LIB.match(caller) else '3rd-party<-harness'), f'{pkg}: {short(first)} <- {short(caller)}'


def path(frames):
    for f in frames:
        for name, rx in PATHS:
            if rx.search(f) and not BCL.match(f):
                return name
    return 'unattributed'


def main():
    tsv = sys.argv[1]
    produced, dispatched, consumed = (int(x) for x in sys.argv[2:5])
    top = int(sys.argv[5]) if len(sys.argv) > 5 else 25
    header, rows = None, []
    for line in open(tsv, encoding='utf-8'):
        line = line.rstrip('\n')
        if line.startswith('#'):
            header = line[1:].split('\t')
            continue
        p = line.split('\t')
        rows.append((int(p[0]), int(p[1]), p[2], p[3:]))
    total = sum(r[0] for r in rows)
    meta = dict(zip(header[::2], header[1::2]))
    print(f'Sampled AllocationTick bytes: {total:,} in {sum(r[1] for r in rows):,} events; window {int(meta["window_ms"])/1000:.1f} s; '
          f'alloc-rate counter sum {float(meta.get("counter_alloc_bytes", 0)):,.0f} B over {meta.get("counter_intervals", "?")} intervals; GC starts {meta["gc_starts"]}.')
    exact = float(meta.get('counter_alloc_bytes', 0)) or total
    bpm = exact / produced
    print(f'Window messages: produced {produced:,}, dispatched {dispatched:,}, consumed {consumed:,}. '
          f'Whole process: {exact/produced:,.0f} B per produced message, {exact/consumed:,.0f} B per consumed message.\n')

    per = {'write': produced, 'dispatch': dispatched, 'inbox': consumed, 'unattributed': produced}

    def table(title, key, n, extra=None):
        agg, norm = collections.Counter(), collections.Counter()
        for b, c, t, fr in rows:
            agg[key(t, fr)] += b
            norm[key(t, fr)] += exact * b / total / per[path(fr)]
        print(f'#### {title}\n')
        print('| # | ' + ('Owner | Call site' if extra else 'Item') + ' | Share | B/msg |')
        print('|---|' + ('---|---|' if extra else '---|') + '---|---|')
        for i, (k, b) in enumerate(agg.most_common(n), 1):
            cells = ' | '.join(k) if isinstance(k, tuple) else k
            print(f'| {i} | {cells} | {100*b/total:.1f}% | {norm[k]:,.0f} |')
        print()

    table(f'Top {top} allocated types', lambda t, fr: f'`{t}`', top)
    table('Owner groups', lambda t, fr: classify(fr)[0], 10)
    agg = collections.Counter()
    for b, c, t, fr in rows:
        agg[path(fr)] += b
    per = {'write': produced, 'dispatch': dispatched, 'inbox': consumed, 'unattributed': produced}
    print('#### Path split (frame nearest the allocation that names a path)\n')
    print('| Path | Share | Window bytes | Divided by | B/msg |\n|---|---|---|---|---|')
    for k in ('write', 'dispatch', 'inbox', 'unattributed'):
        b = agg.get(k, 0)
        print(f'| {k} | {100*b/total:.1f}% | {exact*b/total:,.0f} | {per[k]:,} | {exact*b/total/per[k]:,.0f} |')
    print()
    po = collections.Counter()
    for b, c, t, fr in rows:
        po[(path(fr), classify(fr)[0])] += b
    print('#### Path x owner (B/msg divided by the path count)\n')
    print('| Path | Owner | Share | B/msg |\n|---|---|---|---|')
    for (pth, own), b in sorted(po.items(), key=lambda x: (x[0][0], -x[1])):
        if 100 * b / total >= 0.1:
            print(f'| {pth} | {own} | {100*b/total:.1f}% | {exact*b/total/per[pth]:,.0f} |')
    print()
    table(f'Top {top} allocating call sites (first non-BCL frame) with owner', lambda t, fr: classify(fr), top, extra=True)
    table('Top 15 call sites with type', lambda t, fr: (classify(fr)[0], f'{classify(fr)[1]} -> `{t}`'), 15, extra=True)
    # Library inclusive: each Princz frame once per stack.
    inc, incn = collections.Counter(), collections.Counter()
    for b, c, t, fr in rows:
        for f in {short(f) for f in fr if LIB.match(f)}:
            inc[f] += b
            incn[f] += exact * b / total / per[path(fr)]
    print('#### Princz.Outbox frames, inclusive (rooted view)\n')
    print('| # | Frame | Share | B/msg |\n|---|---|---|---|')
    for i, (k, b) in enumerate(inc.most_common(20), 1):
        print(f'| {i} | {k} | {100*b/total:.1f}% | {incn[k]:,.0f} |')
    print()


if __name__ == '__main__':
    main()
