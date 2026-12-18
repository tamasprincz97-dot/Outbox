"""Steps 2-4: attach measurements, add measured-only items, mark contradictions, rank, write inventory.json and tables.md.

usage: python reconcile.py <data dir>   (after merge.py, sites.py, match.py)
"""
import collections, json, os, re, statistics, sys

D = sys.argv[1]
H = os.path.dirname(os.path.abspath(__file__))
inv = json.load(open(os.path.join(H, 'inventory_raw.json'), encoding='utf-8'))
E, refuted = inv['entries'], inv['refuted']
byid = {}
for e in E:
    for i in e['ids']:
        byid[i] = e
match = json.load(open(os.path.join(H, 'match.json')))

ARMS = ['rabbit', 'rabbit-copy', 'rabbit-msgpack', 'rabbit-b512', 'rabbit-ef', 'amqp10', 'amqp10-rerun', 'kafka', 'dekaf', 'jetstream']
# Library-attributable totals per path from the 2026-12-18 e2e report (write / dispatch / inbox), B per message.
REPORTED = {'rabbit': (18, 220, 956), 'rabbit-copy': (19, 176, 808), 'rabbit-msgpack': (73, 188, 806), 'rabbit-b512': (8, 183, 1292),
            'rabbit-ef': (7248, 204, 41968), 'amqp10': (0, 9953, 974), 'amqp10-rerun': (0, 9943, 1032), 'kafka': (42, 342, 1732),
            'dekaf': (22, 144, 1757), 'jetstream': (0, 1452, 1165)}
PAYLOAD = {'rabbit-msgpack': 4096, 'kafka': 4096, 'dekaf': 4096, 'rabbit-b512': 512}  # others: 8 KB JSON

# ---- measured-only items (step 3), traced to file and line ----
NEW = {
    'NEW:inbox-begintx-closure': dict(
        id='M-01', file='Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxRepository.cs', line=25,
        member='NpgsqlInboxRepository.BeginProcessingAsync',
        what='connection.BeginTransactionAsync allocates Npgsql\'s BeginTransaction closure on every delivery, although it completes synchronously; the store-side twin is ST-03, the inbox side was not in the inventory. Line 57 (group path) does the same.',
        allocType='Npgsql.NpgsqlConnection+<>c__DisplayClass167_0', bytesEach='about 24-40 B; measured 13-55 B per consumed message',
        frequency='per-message', condition='Npgsql inbox repository, every first delivery and every duplicate', confidence='high',
        owner='third-party', fixIdea='none in the library short of sending BEGIN as SQL with the insert', fixEffort='M',
        evidence='e2e stacks: <>c__DisplayClass167_0 <- NpgsqlConnection.<BeginTransaction>d__86 <- NpgsqlInboxRepository.BeginProcessingAsync in all ten arms'),
    'NEW:inbox-rowdescription': dict(
        id='M-02', file='Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxInsert.cs', line=46,
        member='NpgsqlInboxInsert.TryInsertAsync',
        what='Npgsql parses a RowDescription and allocates its column-name strings for some inbox inserts, which a prepared statement on a connector that already holds it does not do; the rows are the executions on connectors that have not prepared the statement yet (IN-46) or lost it.',
        allocType='System.String (RowDescriptionMessage.Load)', bytesEach='measured 2-6 B per consumed message', frequency='per-message',
        condition='first insert per physical connection, or after the prepared statement was dropped', confidence='medium', owner='third-party',
        fixIdea='none needed at this size', fixEffort='none',
        evidence='e2e stacks rabbit-copy, rabbit-ef, jetstream: System.String <- RowDescriptionMessage.Load <- ReadMessageLong <- NpgsqlInboxInsert.TryInsertAsync'),
    'NEW:nats-exceptions': dict(
        id='M-03', file='(third-party) NATS.Client.Core ReplyTask<T>.SetResult -> NatsMsg<T>.BuildInternal', line=None,
        member='NATS reply deserialization (no Princz or harness frame on the stack)',
        what='For some replies NATS builds the message through NatsRawSerializer -> NatsUtf8PrimitivesSerializer, which throws and catches NatsException / NatsDeserializeException (plus FirstChanceExceptionEventArgs) per reply. Not the library publisher: NatsOutboxPublisher.cs:211 passes NatsPubAckReader.Default as the reply deserializer, which never reaches NatsUtf8PrimitivesSerializer; the harness consumer\'s ack round trips are the likely source.',
        allocType='NATS.Client.Core.NatsDeserializeException + NatsException + FirstChanceExceptionEventArgs + stack trace', bytesEach='measured about 130 B per produced message',
        frequency='per-message', condition='JetStream arm; source request not identified (no managed caller frame)', confidence='medium', owner='third-party',
        fixIdea='find the request that uses the default reply serializer (likely harness ack) before attributing it to the library', fixEffort='S',
        evidence='e2e jetstream stacks: NatsDeserializeException 47 samples, NatsException 36, FirstChanceExceptionEventArgs 8, all under NatsReadProtocolProcessor.ReadLoopAsync -> ReplyTask.SetResult'),
}

new_entries = {}
for key, n in NEW.items():
    e = dict(n)
    e.update(ids=[n['id']], areas=['measured'], verdict='measured', verdictReason=None, source='measured', measured=None,
             bytesEstimate=None, payloadSized=False)
    new_entries[key] = e
    byid[n['id']] = e

# Matcher keys that are aliases of inventory ids.
ALIAS = {'NEW:dotnext-resize': 'WN-16'}

# ---- step 2: attach e2e measurements ----
meas = collections.defaultdict(list)  # id -> list of {report, arm, path, bytes}
for arm in ARMS:
    for k, ids in match[arm]['matched'].items():
        path, bucket = k.split('|')
        for i, b in ids.items():
            if i == 'UNMATCHED' or b < 0.5:
                continue
            i = ALIAS.get(i, i)
            tgt = new_entries[i]['ids'][0] if i in new_entries else i
            if tgt not in byid:
                print('unmapped matcher key', tgt, arm, path, round(b, 1))
                continue
            meas[tgt].append({'report': f'e2e/{arm}.analysis.md (stacks/{arm}.stacks.tsv)', 'arm': arm, 'path': path,
                              'caller': 'library' if bucket == 'lib' else 'no managed caller (I/O loop)', 'bytesPerMessage': round(b, 1)})

MICRO = {
    'DB-01': ('micro/probe.txt', 'dispatcher batch of 100, PublishParallelism 1 and 16, synchronous stub publisher', '0 B per batch'),
    'DB-02': ('micro/probe.txt', 'dispatcher batch of 100, PublishParallelism 16 (window)', '0 B per batch'),
    'DB-08': ('micro/probe.txt', 'dispatcher untraced batch of 100 (listener on) / traced batch of 100', '856 B per batch untraced; 21,688 B per traced batch = about 888 B fixed + 208 B per row'),
    'DB-06': ('micro/probe.txt', 'dispatcher traced batch of 100 (listener on)', 'about 208 B per traced row (144 B ids + 64 B link node)'),
    'DB-07': ('micro/probe.txt', 'dispatcher traced batch of 100 (listener on)', 'included in the 208 B per traced row'),
    'DB-24': ('micro/probe.txt', 'OutboxMessageBatch.CopyFrom 10 and 100 rows of 512 B + Dispose', '72 B per copy'),
    'SE-01': ('micro/probe.txt', 'serializer Json FormatOrderPlaced Serialize<T> (IBufferWriter, reused)', '312 B per call'),
    'SE-02': ('micro/probe.txt', 'serializer Json FlatEvent Serialize<T> (array)', '456 B = 24 + 425 B row; 0 B to a reused IBufferWriter'),
    'SE-03': ('micro/probe.txt', 'serializer MemoryPack Serialize<T> (array)', '512 B = 24 + 488 B row; 0 B to a buffer writer'),
    'SE-04': ('micro/probe.txt', 'serializer MessagePack / MessagePackNative / MessagePack+Lz4 Serialize<T> (array)', '424 / 400 / 400 B (24 + row); 0 B to a buffer writer'),
    'SE-05': ('micro/probe2.txt', 'serializer MemoryPack/MessagePack/Native + Zstd Serialize<T> (array)', '160 / 168 / 152 B (24 + compressed row); 0 B to a buffer writer'),
    'AM-03': ('micro/bdn/...Amqp10MessageBenchmark', 'Build, 512 B payload, IdFormat Text / Uuid', '920 / 792 B per message for the whole Amqp10Messages.Create set'),
    'AM-18': ('micro/bdn/...Amqp10MessageBenchmark', 'BuildAndEncode minus Build, 512 B / 64 KB payload', '1,376 B at 512 B (Text), 1,456 B (Uuid); 66,400 B at 64 KB'),
    'KF-01': ('micro/bdn/...N24_KafkaPayloadReuse', 'Jitter / Rotating / LargeBetween per 1,024 messages', '1,020 / 1,217 / 8,396 B per message; 0 B for identical lengths (KafkaClientMessageBenchmark)'),
    'TO-34': ('micro/bdn/...N23_WolverineSendWait', 'Control (library wait) vs NoToken', '192 B vs 88 B floor = 104 B library'),
    'IW-R03': ('micro/bdn/...N23_WolverineSendWait', 'Control vs NoToken', '104 B above the 88 B floor'),
    'DL-02': ('micro/bdn/...N27_SignalDuringRelayedDrain', 'Relayed, 1 and 4 threads', '93-108 B per relayed wake; producer-side signal under 0.1 B'),
    'RQ-01': ('micro (RabbitMQ publish setup)', 'message id string per message', 'under 96 B per message'),
}
for i, (rep, bench, val) in MICRO.items():
    if i in byid:
        meas[i].append({'report': rep, 'benchmark': bench, 'bytes': val})

# ---- static model: what the inventory predicts per path at batch 100 and producer batch 100 ----
def est(i, arm):
    e = byid[i]
    v = e.get('bytesEstimate') or 0
    if i == 'AM-18':
        v = 48 + 256 + PAYLOAD.get(arm, 8192)
    if i == 'ST-01':  # corrected per-message figure (85-100 B at 4-8 KB rows); about 0 at 512 B rows
        v = 92 if PAYLOAD.get(arm, 8192) >= 4096 else 1
    if i == 'AM-22':
        v = 160  # two symbols at minimum, as claimed
    if i == 'KF-03':
        v = 120  # three header keys (IW-22)
    f = e.get('frequency', '')
    if f in ('per-batch', 'per-save', 'per-poll'):
        v /= 100
    return v

STORE = ['ST-01', 'ST-02', 'ST-03', 'ST-04', 'ST-05', 'ST-07', 'ST-10', 'ST-11', 'ST-13', 'DB-01', 'DB-02', 'DL-01']
MODEL = {
    'write': ['WN-01', 'WN-04', 'WN-05', 'WN-06', 'WN-07', 'WN-R04'],
    'inbox': ['IN-15', 'IN-18', 'IN-19', 'IN-20', 'IN-21', 'IN-R02'],
    'dispatch:rabbit': STORE + ['RQ-01', 'RQ-03'],
    'dispatch:kafka': STORE + ['KF-03', 'KF-04', 'DB-05'],
    'dispatch:dekaf': STORE + ['KF-07', 'DL-18'],
    'dispatch:amqp10': STORE + ['AM-01', 'AM-02', 'AM-03', 'AM-04', 'AM-07', 'AM-09', 'AM-14', 'AM-15', 'AM-16', 'AM-17', 'AM-18', 'AM-19', 'AM-20', 'AM-21', 'AM-22', 'AM-23'],
    'dispatch:jetstream': STORE + ['TO-01', 'TO-11', 'TO-12', 'TO-13', 'TO-14', 'TO-15', 'TO-16'],
}
def family(arm):
    return 'rabbit' if arm.startswith('rabbit') else 'amqp10' if arm.startswith('amqp10') else arm

recon = []
for arm in ARMS:
    m = match[arm]['matched']
    for k, (path, rep) in enumerate(zip(('write', 'dispatch', 'inbox'), REPORTED[arm])):
        ids = MODEL['dispatch:' + family(arm)] if path == 'dispatch' else MODEL[path]
        accounted = sum(est(i, arm) for i in ids)
        mlib = sum(v for kk, d in m.items() if kk == f'{path}|lib' for i, v in d.items() if i != 'UNMATCHED')
        um = sum(x[-1] for x in match[arm]['unmatched_lib'] if x[0] == path)
        recon.append(dict(arm=arm, path=path, accounted=round(accounted), measured=rep, matchedToIds=round(mlib), unmatched=round(um)))

# ---- contradictions (step 3) ----
C = {
    'IN-18': ('Pooled box misses measured as 12.7 B per message (RabbitMQ) and 19.2 B (JetStream).',
              'e2e: 72-200 B per consumed message on RabbitMQ, AMQP 1.0 and JetStream arms; 737-752 B on Kafka and Dekaf.',
              'measurement', 'The e2e harness runs 8 consumers and, on the Kafka arms, a Task.WhenAll over deliveries, so continuations hop threads and the one-slot caches miss; the inventory figure came from a lower-concurrency run. The box types (AttemptAsync, BeginProcessingAsync, TryInsertAsync) are sampled directly under those frames.'),
    'AM-22': ('byte[] per symbol encode, about 80 B, two symbols at minimum (about 160 B per message).',
              'e2e amqp10: 1,143 B and 1,304 B per message under Amqp.Types.Encoder.WriteSymbol.',
              'measurement', 'The stacks attribute these arrays directly to WriteSymbol under PublishCoreAsync; the static count of symbols per message (or the size per symbol) is too low by a factor of about 7. Which symbols are written (content-type, message-annotation keys, AMQPNetLite descriptors) was not traced.'),
    'IN-R01': ('Per-delivery OutboxDbContext from a non-pooled factory costs "KBs".',
               'e2e rabbit-ef: about 41,300 B per consumed message under the EF inbox begin path (ResolveService 24 KB, ShouldUseSameServiceProvider 2.9 KB, WithExplicit 2.4 KB, NpgsqlMethodCallTranslatorProvider 1.3 KB).',
               'measurement', 'The finding has the right cause but understates the size by an order of magnitude; the harness registers AddDbContextFactory (non-pooled), so every delivery builds a context and its internal service scope.'),
    'IN-38': ('TDbContext and its EF internals per delivery: "KBs without a pooled factory".',
              'Same samples as IN-R01: about 41 KB per consumed message.', 'measurement', 'Same as IN-R01.'),
    'IN-33': ('EF SaveChanges internals per commit: "small with nothing tracked; tens of KB with tracked entities".',
              'e2e rabbit-ef: about 7.5 KB per consumed message (10.2 KB per commit) under ProcessingSession.CommitAsync, which the path classifier reported as "write".',
              'both', 'The range holds, but the e2e report labelled these 7,248 B as write-path bytes; they belong to the inbox commit (the stack runs through EFCoreInboxRepository ProcessingSession.CommitAsync).'),
    'SE-10': ('PoolingArrayBufferWriter/ArrayBufferWriter growth is once per thread below 1 MiB.',
              'e2e rabbit-msgpack 57 B, kafka 22 B, dekaf 9 B per message of new byte[] from DotNext PoolingArrayBufferWriter.Resize under MessagePackOutboxSerializer.Serialize(T, IBufferWriter) <- NpgsqlArrayOutboxUnitOfWork.AddOutboxMessage.',
              'measurement (attributed to WN-16, not SE-10)', 'The resizing writer is NpgsqlArrayWriteBuffer.Payload, whose growth past the shared pool\'s buckets (a 100-message group of 4 KB rows is about 400 KB) allocates a new array; WN-16 predicts exactly this. SE-10\'s "once per thread" applies to the serializer\'s own t_output, not to the unit of work\'s payload writer.'),
    'ST-01': ('Store totals text (merged store-npgsql): "roughly 3 boxes x 150 B per 8 KB of rows read, so about 55 B per KB of payload" (440 B per message at 8 KB).',
              'e2e: 73-110 B per message at 8 KB JSON, 89-103 B at 4 KB MessagePack (kafka, dekaf, rabbit-msgpack), about 1 B at 512 B (rabbit-b512).',
              'measurement (and the corrected per-message figure of 85-100 B)', 'Only refills that wait for the socket allocate, and the rate of waiting refills does not scale with payload size between 4 and 8 KB; the per-KB rate in the totals text contradicts the same area\'s corrected per-message figure, which the stacks support.'),
    'TO-11': ('NatsConnection.RequestAsync box about 900 B per message (sampled in the ProtoPromise step-0 run).',
              'e2e jetstream: 546 B per message under RequestAsync.', 'measurement',
              'The 2026-12-18 run samples the RequestAsync box directly under NatsOutboxPublisher.SendAsync; the older figure probably included the reply-task objects now counted under TO-12 and TO-13 (115 + 73 and 319 B here).'),
    'RQ-01': ('One 36-char message id string per message, 96 B.',
              'e2e: 54-98 B per dispatched message (rabbit 60, rabbit-copy 65, rabbit-msgpack 54, rabbit-ef 84, rabbit-b512 98).',
              'inventory', 'The code allocates one string per message unconditionally (ConfirmWaiter.Arm); 60-70 samples per arm give about 12% noise, so the low arms are below expectation by more than noise, but nothing in the code skips the string. Treat the measured spread as sampling and window-count error (dispatched counts come from database counters at the window edges).'),
}
for i, (claim, measured, right, why) in C.items():
    byid[i]['contradiction'] = {'claim': claim, 'measured': measured, 'rightSide': right, 'why': why}

for i, ms in meas.items():
    if i in byid:
        byid[i]['measured'] = ms

# ---- step 4: ranking ----
REQUIRED = {'SE-02', 'SE-03', 'SE-04', 'SE-05', 'WE-08', 'TO-30', 'IW-R01', 'IW-R02', 'SE-07', 'TO-21', 'IW-10', 'AM-10', 'SE-12'}
OPTIN = re.compile(r'\bonly\b|tracing|listener|StrictContentLeases|strict lease|ClaimWithSave|BatchPublish|custom|zero.copy|Debug|'
                   r'Split|partition|Copy\b|Batch writer|lock.wait|EnableRetryOnFailure|rare|LISTEN|AddOutboxListenNotify|WAL|'
                   r'MassTransit|Wolverine|EF |EF repository|interceptor|ambient|DeliveryDelay|wire format|traceparent|correlation|retry|'
                   r'Rejected|Failed|duplicate|pool exhausted|more than', re.I)
ALL = E + list(new_entries.values())

def measured_bpm(e):
    vals = [m['bytesPerMessage'] for m in (e.get('measured') or []) if 'bytesPerMessage' in m]
    return statistics.median(vals) if vals else None

def owner_class(e):
    i = e['ids'][0]
    if i in REQUIRED:
        return 'required'
    o = e.get('owner', '')
    return 'library' if o == 'library-code' else 'third-party' if o == 'third-party' else 'runtime'

ERRCOND = re.compile(r'per failed message|Rejected/Failed|Each Rejected|failure path|on failure|error text', re.I)
TRANSPORTS = [('RabbitMQ AMQP 1.0', r'Amqp10|Amqp\.|AMQPNetLite|RabbitMQ.AMQP'), ('RabbitMQ', r'RabbitMq|RabbitMQ|ConfirmWaiter|BasicPublish|BasicAck'),
              ('Kafka (Dekaf)', r'Dekaf'), ('Kafka (Confluent)', r'Kafka|Confluent'), ('NATS', r'Nats|NATS|ReplyTask'),
              ('MassTransit', r'MassTransit'), ('Wolverine', r'Wolverine'), ('EF Core', r'EFCore|EF |EntityFramework|SaveChanges|DbContext|Interceptor|WE-'),
              ('Npgsql inbox', r'Inbox'), ('Npgsql writer', r'UnitOfWork|WriteBuffer|WN-'), ('serializer', r'Serializ'),
              ('store', r'OutboxStore|ReadBatch|OutboxMessageBatch|Purge|Partition'), ('dispatcher', r'Dispatcher|Pipeline|Notifier|BackgroundService|TraceParent')]
def applies(e):
    s_ = ' '.join(str(e.get(k, '')) for k in ('file', 'member', 'allocType')) + ' ' + e['ids'][0] + ' '
    for name, rx in TRANSPORTS:
        if re.search(rx, s_):
            return name
    return 'core'

for i, v in (('IW-R01', 24), ('IW-R02', None)):
    byid[i]['bytesEstimate'] = v
byid['IW-R01']['payloadSized'] = byid['IW-R02']['payloadSized'] = True

rank, idle, err, periodic = [], [], [], []
for e in ALL:
    f = e.get('frequency', '')
    if f == 'startup':
        continue
    est_ = e.get('bytesEstimate')
    row = dict(id='/'.join(e['ids']), areas=','.join(e['areas']), owner=owner_class(e), frequency=f, member=e.get('member', ''),
               allocType=str(e.get('allocType', ''))[:80], estimate=est_, measured=measured_bpm(e), verdict=e['verdict'],
               default=not OPTIN.search(str(e.get('condition', ''))), condition=str(e.get('condition', ''))[:110],
               contradiction='yes' if e.get('contradiction') else '')
    row['applies'] = applies(e)
    if f in ('per-message', 'per-row') and ERRCOND.search(str(e.get('condition', ''))):
        f = row['frequency'] = 'error-path (per failed message)'
        err.append(row)
        continue
    if f in ('per-message', 'per-row', 'per-save', 'per-batch'):
        div = 100 if f in ('per-save', 'per-batch') else 1
        row['bpm'] = round(row['measured'] if row['measured'] is not None else (est_ or 0) / div, 1)
        row['basis'] = ('estimate + payload length' if e.get('payloadSized') and row['measured'] is None else
                        'measured (median of arms)' if row['measured'] is not None else f'estimate / {div}' if div > 1 else 'estimate')
        row['basis_'] = 'measured (median of arms)' if row['measured'] is not None else f'estimate / {div}' if div > 1 else 'estimate'
        rank.append(row)
    elif f in ('per-poll', 'per-wake'):
        idle.append(row)
    elif f == 'error-path':
        err.append(row)
    else:
        periodic.append(row)
rank.sort(key=lambda r: -r['bpm'])
idle.sort(key=lambda r: -(r['estimate'] or 0))
err.sort(key=lambda r: -(r['estimate'] or 0))
periodic.sort(key=lambda r: -(r['estimate'] or 0))

# ---- write inventory.json (one array) ----
out = []
for e in ALL:
    e = dict(e)
    e['id'] = e['ids'][0]
    out.append(e)
for r in refuted:
    out.append(dict(r, ids=[r['id']], verdict='refuted', inInventory=False))
json.dump(out, open(os.path.join(D, 'inventory.json'), 'w', encoding='utf-8'), indent=1, ensure_ascii=False)

# ---- tables for reconcile.md ----
L = []
def t(head, rows):
    L.append('| ' + ' | '.join(head) + ' |')
    L.append('|' + '---|' * len(head))
    for r in rows:
        L.append('| ' + ' | '.join(str(x) for x in r) + ' |')
    L.append('')

L.append('### RECON')
t(['Arm', 'Path', 'Inventory predicts (B/msg)', 'Measured, library-attributable (B/msg)', 'Measured and matched to ids', 'Measured, not matched'],
  [(r['arm'], r['path'], f"{r['accounted']:,}", f"{r['measured']:,}", f"{r['matchedToIds']:,}", r['unmatched']) for r in recon])

L.append('### PERID')
rows = []
for i in sorted(meas, key=lambda x: -max([m.get('bytesPerMessage', 0) for m in meas[x]] or [0])):
    ms = [m for m in meas[i] if 'bytesPerMessage' in m]
    if not ms:
        continue
    e = byid[i]
    arms = ', '.join(f"{m['arm']} {m['bytesPerMessage']:,.0f}" for m in ms)
    rows.append((i, e.get('owner', ''), e.get('frequency', ''), e.get('bytesEach', '')[:60], arms))
t(['Id', 'Owner', 'Frequency', 'Inventory bytes', 'Measured B/msg per arm'], rows)

L.append('### MICRO')
t(['Id', 'Report', 'Benchmark', 'Measured'], [(i, *v) for i, v in MICRO.items()])

for name, rows_, key in (('RANK-library', [r for r in rank if r['owner'] == 'library'], 'bpm'),
                         ('RANK-thirdparty', [r for r in rank if r['owner'] in ('third-party', 'runtime')], 'bpm'),
                         ('RANK-required', [r for r in rank if r['owner'] == 'required'], 'bpm')):
    L.append('### ' + name)
    t(['#', 'Id', 'Applies to', 'Frequency', 'B/msg at batch 100', 'Basis', 'Default options', 'Verdict', 'Member', 'Type'],
      [(n, r['id'], r['applies'], r['frequency'], f"{r['bpm']:,.0f}", r['basis'], 'yes' if r['default'] else 'no: ' + r['condition'][:70].replace('|', '/'),
        r['verdict'], r['member'][:50].replace('|', '/'), r['allocType'][:60].replace('|', '/')) for n, r in enumerate(rows_[:45], 1)])
for name, rows_ in (('IDLE', idle), ('ERROR', err[:30]), ('PERIODIC', periodic[:30])):
    L.append('### ' + name)
    t(['Id', 'Owner', 'Applies to', 'Frequency', 'Bytes each (estimate)', 'Measured B/msg', 'Member', 'Type'],
      [(r['id'], r['owner'], r['applies'], r['frequency'], r['estimate'], r['measured'] or '', r['member'][:50].replace('|', '/'), r['allocType'][:60].replace('|', '/')) for r in rows_])
open(os.path.join(H, 'tables.md'), 'w', encoding='utf-8').write('\n'.join(L))
json.dump({'rank': rank[:60], 'recon': recon}, open(os.path.join(H, 'rank.json'), 'w'), indent=1)
print(len(out), 'inventory rows;', len(new_entries), 'measured-only;', len(C), 'contradictions;', len(rank), 'ranked;', len(idle), 'idle;', len(err), 'error;', len(periodic), 'periodic')
