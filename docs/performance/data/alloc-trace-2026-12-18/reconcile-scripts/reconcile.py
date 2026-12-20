"""Steps 2-4: attach measurements, apply the review's corrections, mark contradictions, rank, write inventory.json and the tables of reconcile.md.

usage: python reconcile.py <data dir> [work dir]   (after merge.py, sites.py, match.py with the same arguments)

tables.md and rank.json go to the work dir, by default this folder. Each table of tables.md then replaces the lines between
its `<!-- table NAME -->` and `<!-- end NAME -->` markers in <data dir>/reconcile.md. The text around the markers is written by hand.
Only usable windows enter the medians, ranges and rankings. Diagnostic windows have their own table and column.
"""
import collections, csv, json, os, re, statistics, sys

D = sys.argv[1]
W = sys.argv[2] if len(sys.argv) > 2 else os.path.dirname(os.path.abspath(__file__))
inv = json.load(open(os.path.join(W, 'inventory_raw.json'), encoding='utf-8'))
E, refuted = inv['entries'], inv['refuted']
byid = {}
for e in E:
    for i in e['ids']:
        byid[i] = e
match = json.load(open(os.path.join(W, 'match.json'), encoding='utf-8'))

ARMS = ['rabbit', 'rabbit-copy', 'rabbit-msgpack', 'rabbit-b512', 'rabbit-ef', 'amqp10', 'amqp10-rerun', 'kafka', 'dekaf', 'jetstream']
USABLE = [a for a in ARMS if match[a]['window']['status'] == 'usable']
with open(os.path.join(D, 'review', 'process.csv'), encoding='utf-8', newline='') as f:
    PAYLOAD = {x['arm']: int(x['body']) for x in csv.DictReader(f)}
PAYLOAD.update({'rabbit': 8192, 'amqp10': 8192})  # exit 134, so not in process.csv; same body as their repeats
REVIEW = 'docs/performance/allocation-trace-2026-12-18-review.md'


def total(arm, stage, *, i=None, bucket=None, owner=None, linked=True):
    """Normalized tick weight of the rows that fit, or None when the window is invalid."""
    a = match[arm]
    if a['window']['status'] == 'invalid':
        return None
    return sum(x['bytesPerMessage'] for x in a['rows'] if x['stage'] == stage and x['linked'] == linked
               and (i is None or x['id'] == i) and (bucket is None or x['bucket'] == bucket) and (owner is None or x['owner'] == owner))


def span(i, stage, *arms):
    """'low-high' of an id's estimate over the usable arms among the named ones (default: every usable arm that sampled it)."""
    v = [x for x in (total(a, stage, i=i) for a in arms or USABLE if a in USABLE) if x]
    lo, hi = f'{min(v):,.0f}', f'{max(v):,.0f}'
    return lo if lo == hi else f'{lo}-{hi}'


def ticks(arm, i):
    return sum(x['ticks'] for x in match[arm]['rows'] if x['id'] == i)


# ---- measured-only items (step 3), traced to file and line ----
NEW = {
    'M-01': dict(
        id='M-01', file='Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxRepository.cs', line=25,
        member='NpgsqlInboxRepository.BeginProcessingAsync',
        what='connection.BeginTransactionAsync allocates Npgsql\'s BeginTransaction closure on every delivery, although it completes synchronously; the store-side twin is ST-03, the inbox side was not in the inventory. Line 57 (group path) does the same.',
        allocType='Npgsql.NpgsqlConnection+<>c__DisplayClass167_0', bytesEach=f"about 24-40 B; tick-weight estimate {span('M-01', 'inbox')} B per consumed message",
        frequency='per-message', condition='Npgsql inbox repository, every first delivery and every duplicate', confidence='high',
        owner='third-party', fixIdea='none in the library short of sending BEGIN as SQL with the insert', fixEffort='M',
        evidence='e2e stacks: <>c__DisplayClass167_0 <- NpgsqlConnection.<BeginTransaction>d__86 <- NpgsqlInboxRepository.BeginProcessingAsync in the nine arms with the Npgsql inbox; rabbit-ef reaches it through EF (IN-32)'),
    'M-02': dict(
        id='M-02', file='Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxInsert.cs', line=46,
        member='NpgsqlInboxInsert.TryInsertAsync',
        what='Npgsql parses a RowDescription and allocates its column-name strings for some inbox inserts, which a prepared statement on a connector that already holds it does not do; the rows are the executions on connectors that have not prepared the statement yet (IN-46) or lost it.',
        allocType='System.String (RowDescriptionMessage.Load)', bytesEach=f"tick-weight estimate {span('M-02', 'inbox')} B per consumed message", frequency='per-message',
        condition='first insert per physical connection, or after the prepared statement was dropped', confidence='medium', owner='third-party',
        fixIdea='none needed at this size', fixEffort='none',
        evidence='e2e stacks rabbit-copy, rabbit-ef, jetstream: System.String <- RowDescriptionMessage.Load <- ReadMessageLong <- NpgsqlInboxInsert.TryInsertAsync'),
    'M-03': dict(
        id='M-03', file='(third-party) NATS.Client.Core ReplyTask<T>.SetResult -> NatsMsg<T>.BuildInternal', line=None,
        member='NATS reply deserialization of a double acknowledgement (consumer side)',
        what='DoubleAck requests a reply with NatsRawSerializer<object?>. It falls through to NatsUtf8PrimitivesSerializer, which throws for System.Object; NatsMsg catches the exception and records a NatsDeserializeException on the reply headers. In the harness the consumer asks for it (Broker.JetStream.cs:88). The library publisher does not: NatsOutboxPublisher.cs:211 passes NatsPubAckReader.Default.',
        allocType='NATS.Client.Core.NatsDeserializeException + NatsException + FirstChanceExceptionEventArgs + stack trace',
        bytesEach='not measured per acknowledgement; the sampled exception objects are 128 B and 120 B, without stack trace data',
        frequency='per-message', condition='JetStream consumer that confirms with DoubleAck: one caught exception per double acknowledgement', confidence='high', owner='third-party',
        fixIdea='Keep the confirmed settlement. Test an upstream client fix for empty acknowledgement replies that preserves timeouts, protocol errors and cancellation.', fixEffort='S',
        evidence='Reproduced by review/nats: four groups of 32 deliveries with DoubleAck off, on, on, off gave 0, 32, 32, 0 exceptions on receive and acknowledgement, and none on publish. e2e jetstream stacks: NatsDeserializeException 47 samples, NatsException 36, FirstChanceExceptionEventArgs 8, all without the initiating caller, so the exact fraction of those events is unresolved.'),
}

new_entries = {}
for key, n in NEW.items():
    e = dict(n)
    e.update(ids=[n['id']], areas=['measured'], verdict='measured', verdictReason=None, source='measured', measured=None,
             bytesEstimate=None, payloadSized=False)
    new_entries[key] = e
    byid[n['id']] = e

# ---- corrections from the review: id -> (changed fields, reason). The previous values stay under `correction`. ----
GAUGE = 'Direct probe (review/calibration.txt): {} B per pull for the whole callback, which cannot tell which object escaped.'
UNRESOLVED = 'Measured for the whole callback: {} B per pull; which enumerator escaped is unresolved (section 7).'
CORRECTIONS = {
    'WE-03': (dict(
        condition='full cost with AddDbContextFactory (non-pooled); with AddPooledDbContextFactory only the Task<TContext> remains on a warm pool hit. Cold leases, an exhausted pool and the reset of a used context are not measured'),
        'Only a warm pool hit avoids the context construction (section 3).'),
    'ST-05': (dict(
        what="The initial ExecuteReaderAsync waits for the first result. When the server's messages are not yet buffered, Npgsql's NextResult and ReadMessageLong suspend inside ExecuteReader and allocate boxes.",
        condition='when the first messages of the claim result have not arrived yet; disposing the reader may cost the same boxes, but no sample shows it',
        evidence='e2e, ten counted windows: all 42 NextResult and 25 ReadMessageLong samples with ReadBatchAsync as the nearest library frame have NpgsqlCommand.ExecuteReader on the stack'),
        'The samples come from the initial ExecuteReader, not from disposing the reader (section 7).'),
    'ST-11': (dict(
        what="Npgsql's array converter allocates a WriteState while sizing each nonempty array parameter of an execution. A save can bind a completion array, a mark array and four retry arrays (ids, counts, errors, delays).",
        condition='per nonempty array parameter of a save; an all-success batch exercises only a subset, and ArrayConverter.GetSize returns before the allocation for an empty array'),
        'The allocation is per nonempty array parameter, not per save (section 7).'),
    'ST-13': (dict(
        bytesEach='about 150-300 B per box; the number of misses per batch was not measured',
        condition='a miss whenever the box is rented on a thread or core whose one-slot cache is empty. The sampled figures hold only for full batches of 100; empty polls, partial batches, retries and chained saves were not measured separately'),
        'Tick weights cannot give a miss rate, and the sampled windows cover full batches only (sections 5 and 7).'),
    'ST-01': (dict(
        condition='only refills that suspend. The estimate of 85-100 B per message holds only for full batches of 100; empty polls, partial batches, retries and chained saves were not measured separately',
        fixIdea='Not established. A 64 KiB read buffer could hold 100 rows of 512 B but not 100 rows of 8,192 B, and a sequential read can bypass the internal buffer (NpgsqlReadBuffer.ReadAsync). Measure retained memory per connector and the actual waits before changing ReadBufferSize.'),
        'The claimed saving from a larger read buffer does not follow from the code (section 7).'),
    'G2-32': (dict(
        condition='per 1,000-row DELETE batch, until a short or empty batch ends the loop. Plain tables: the whole retention volume (3,000 msg/s x 300 s is about 900 batches per run). Partitioned tables: the two outbox purges pass an upper id bound and see only stragglers, but the inbox purge always passes a null bound (NpgsqlOutboxStore.cs:333) and walks all eligible rows'),
        'The "only stragglers" qualification applies to the bounded outbox purges, not to the inbox purge (section 7).'),
    'G2-20': (dict(
        fixIdea='none. The try-lock result must gate LOCK TABLE: an unconditional batch of SET LOCAL, try-lock and LOCK TABLE could lock the tables while another instance owns the maintenance'),
        'The proposed single batch is withdrawn; keep the failed advisory-lock branch (section 7).'),
    'DB-06': (dict(
        fixIdea='Remember the last parsed traceparent bytes and its ActivityContext, so rows of one request reuse the strings. Do not defer the links until after sampling.'),
        'The dispatcher supplies the links at creation so that samplers can inspect them; adding them later would change the sampling input (section 7).'),
    'DB-07': (dict(
        fixIdea='None in library code. The links must be present at creation, where samplers can inspect them. Capping links, or linking only distinct trace ids, would reduce the cost but changes the same sampling input.'),
        'The links are supplied at creation so that samplers can see them (section 7).'),
    'AM-33': (dict(
        condition='Misses whenever the pool is empty, including a cold start. The pool keeps up to 256 idle boxes per box type; that is a cap on what it retains, not a number of publishes below which it never misses. In amqp10-rerun the publisher missed 16 times during warm-up and not once in the 199,996 rents after it.'),
        'The 256 limits the idle boxes retained; it does not protect smaller loads from misses (section 7).'),
    'G3-01': (dict(bytesEach='32 B by layout. ' + GAUGE.format(32)), UNRESOLVED.format(32)),
    'G3-02': (dict(bytesEach='about 40 B if it escapes. ' + GAUGE.format(32), verdict='uncertain'), UNRESOLVED.format(32)),
    'G3-03': (dict(bytesEach='32 B by layout. ' + GAUGE.format(72)), UNRESOLVED.format(72)),
    'G3-04': (dict(bytesEach='about 40 B if it escapes. ' + GAUGE.format(72), verdict='uncertain'), UNRESOLVED.format(72)),
    'G3-05': (dict(bytesEach='40 B by layout. ' + GAUGE.format(72), verdict='uncertain'), UNRESOLVED.format(72)),
    'G3-06': (dict(bytesEach='about 32 B if it escapes. ' + GAUGE.format(72), verdict='uncertain'), UNRESOLVED.format(72)),
}
for i, (fields, reason) in CORRECTIONS.items():
    fields.setdefault('verdict', 'corrected')
    byid[i]['correction'] = dict(reason=reason, source=REVIEW, previous={k: byid[i][k] for k in fields})
    byid[i].update(fields)

# ---- step 2: attach e2e measurements ----
meas = collections.defaultdict(list)  # id -> list of {report, arm, path, ...}
for arm in ARMS:
    agg = collections.defaultdict(list)
    for x in match[arm]['rows']:
        if x['bucket'] == 'matched':
            agg[x['id'], x['stage'], x['linked']].append(x)
    for (i, stage, linked), xs in agg.items():
        if i not in byid:
            raise ValueError(f'match.py maps to {i}, which is not in the inventory')
        bpm = None if xs[0]['bytesPerMessage'] is None else round(sum(x['bytesPerMessage'] for x in xs), 2)
        meas[i].append({'report': f'e2e/{arm}.analysis.md (stacks/{arm}.stacks.tsv)', 'arm': arm, 'windowStatus': match[arm]['window']['status'],
                        'path': stage, 'caller': 'library' if linked else 'no managed caller (I/O loop)', 'basis': 'sampled tick-weight estimate',
                        'ticks': sum(x['ticks'] for x in xs), 'weight': sum(x['weight'] for x in xs), 'bytesPerMessage': bpm})

MICRO = {
    'DB-01': ('micro/probe.txt', 'dispatcher batch of 100, PublishParallelism 1 and 16, synchronous stub publisher', '0 B per batch'),
    'DB-02': ('micro/probe.txt', 'dispatcher batch of 100, PublishParallelism 16 (window)', '0 B per batch'),
    'DB-08': ('micro/probe.txt', 'dispatcher untraced batch of 100 (listener on) / traced batch of 100', '856 B per batch without stored parents; 21,688 B for 100 linked rows, so 208.32 B more per linked row at that batch size'),
    'DB-06': ('micro/probe.txt', 'dispatcher traced batch of 100 (listener on)', 'about 208 B per traced row (144 B ids + 64 B link node)'),
    'DB-07': ('micro/probe.txt', 'dispatcher traced batch of 100 (listener on)', 'included in the 208 B per traced row'),
    'DB-24': ('micro/probe.txt', 'OutboxMessageBatch.CopyFrom 10 and 100 rows of 512 B + Dispose', '72 B per copy'),
    'SE-01': ('micro/probe.txt', 'serializer Json FormatOrderPlaced Serialize<T> (IBufferWriter, reused)', '312 B per call'),
    'SE-02': ('micro/probe.txt', 'serializer Json FlatEvent Serialize<T> (array)', '456 B = 24 + 425 B row; 0 B to a reused IBufferWriter'),
    'SE-03': ('micro/probe.txt', 'serializer MemoryPack Serialize<T> (array)', '512 B = 24 + 488 B row; 0 B to a buffer writer'),
    'SE-04': ('micro/probe.txt', 'serializer MessagePack / MessagePackNative / MessagePack+Lz4 Serialize<T> (array)', '424 / 400 / 400 B (24 + row); 0 B to a buffer writer'),
    'SE-05': ('micro/probe2.txt', 'serializer MemoryPack/MessagePack/Native + Zstd Serialize<T> (array)', '160 / 168 / 152 B (24 + compressed row); 0 B to a buffer writer'),
    'AM-03': ('micro/bdn/...Amqp10MessageBenchmark', 'Build, 512 B payload, IdFormat Text / Uuid', '920 / 792 B per message for the whole Amqp10Messages.Create set, with a traceparent and a correlation id'),
    'AM-18': ('micro/bdn/...Amqp10MessageBenchmark', 'BuildAndEncode minus Build, 512 B / 64 KB payload', '1,376 B at 512 B (Text), 1,456 B (Uuid); 66,400 B at 64 KB. The public Encode() starts with a growable buffer, so it overstates the send path'),
    'KF-01': ('micro/bdn/...N24_KafkaPayloadReuse', 'Jitter / Rotating / LargeBetween per 1,024 messages', '1,020 / 1,217 / 8,396 B per message; 0 B for identical lengths (KafkaClientMessageBenchmark)'),
    'TO-34': ('micro/bdn/...N23_WolverineSendWait', 'Control (library wait) vs NoToken', '192 B vs 88 B floor = 104 B library'),
    'IW-R03': ('micro/bdn/...N23_WolverineSendWait', 'Control vs NoToken', '104 B above the 88 B floor'),
    'DL-02': ('micro/bdn/...N27_SignalDuringRelayedDrain', 'Relayed, 1 and 4 threads', '93-108 B per relayed wake; producer-side signal under 0.1 B'),
    'RQ-01': ('micro (RabbitMQ publish setup)', 'message id string per message', 'under 96 B per message'),
}
CAL = 'review/calibration.txt'
PROBE = {
    'AM-03': (CAL, 'Amqp10Messages.Create, text id, no correlation id, no traceparent', '432 B for the whole message = AM-03 136 + AM-04 96 + AM-07 88 + AM-09 88 + AM-14 24'),
    'AM-18': (CAL, 'Message.Encode(null, 40), the overload the sender uses, 8,192 B / 512 B body', '8,584 / 904 B including the two symbols of AM-22; array object 8,456 / 776 B'),
    'AM-22': (CAL, 'encode x-basic-type and application/json into a preallocated buffer', '80 B for both symbols'),
    'G3-01': (CAL, 'outbox.dead_letters pull, count known', '32 B per pull, together with G3-02'),
    'G3-03': (CAL, 'outbox.partition.headroom pull, headroom known', '72 B per pull, together with G3-04'),
    'G3-05': (CAL, 'outbox.oldest_pending_age pull', '72 B per pull, together with G3-06'),
}
PROBES = [(i, *v) for d in (MICRO, PROBE) for i, v in d.items()]
for i, rep, bench, val in PROBES:
    meas[i].append({'report': rep, 'benchmark': bench, 'bytes': val})

# Bytes per message that a direct probe, BenchmarkDotNet or the source settles. They replace the tick estimate in the ranking.
MESSAGE = 'direct probe (the 432 B message, split by object layout)'
DIRECT = {
    'AM-18': (8584, 'direct probe at an 8,192 B body, includes AM-22 (904 B at 512 B)'),
    'AM-22': (80, 'direct probe'),
    'AM-03': (136, MESSAGE), 'AM-04': (96, MESSAGE), 'AM-07': (88, MESSAGE), 'AM-09': (88, MESSAGE), 'AM-14': (24, MESSAGE),
    'RQ-01': (96, 'object size; one string per message by code'),
    'TO-34': (104, 'BenchmarkDotNet N23'), 'IW-R03': (104, 'BenchmarkDotNet N23'),
}

# ---- static model: what the inventory predicts per path at batch 100 and producer batch 100 ----
def est(i, arm):
    e = byid[i]
    v = e.get('bytesEstimate') or 0
    if i == 'AM-18':
        v = PAYLOAD[arm] + 392 - 80  # direct probe, without the two symbols of AM-22
    if i == 'ST-01':  # corrected per-message figure (85-100 B at 4-8 KB rows); about 0 at 512 B rows
        v = 92 if PAYLOAD[arm] >= 4096 else 1
    if i == 'AM-22':
        v = 80  # both default symbols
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
EF_INBOX = ('rabbit-ef',)  # the inbox model lists the statements of the Npgsql inbox, so it predicts nothing for these arms


def family(arm):
    return 'rabbit' if arm.startswith('rabbit') else 'amqp10' if arm.startswith('amqp10') else arm

recon = []
for arm in ARMS:
    for path in ('write', 'dispatch', 'inbox'):
        ids = MODEL['dispatch:' + family(arm)] if path == 'dispatch' else MODEL[path]
        recon.append(dict(arm=arm, status=match[arm]['window']['status'], path=path,
                          accounted=None if path == 'inbox' and arm in EF_INBOX else sum(est(i, arm) for i in ids),
                          linked=total(arm, path), libraryOnly=total(arm, path, owner='library'),
                          matched=total(arm, path, bucket='matched'), unmatched=total(arm, path, bucket='unmatched'),
                          ticks=sum(x['ticks'] for x in match[arm]['rows'] if x['stage'] == path and x['linked'])))

# ---- contradictions (step 3) ----
NPGSQL_INBOX = [a for a in ARMS if a not in ('kafka', 'dekaf', 'rabbit-ef', 'jetstream')]
JSON_ARMS, MSGPACK_ARMS = ('rabbit', 'rabbit-copy', 'rabbit-b512', 'rabbit-ef', 'amqp10', 'amqp10-rerun'), ('rabbit-msgpack', 'kafka', 'dekaf')
C = {
    'IN-18': ('Pooled box misses measured as 12.7 B per message (RabbitMQ) and 19.2 B (JetStream).',
              f"e2e tick-weight estimates: {span('IN-18', 'inbox', *NPGSQL_INBOX)} B per consumed message on the RabbitMQ and AMQP 1.0 arms with the Npgsql inbox, {span('IN-18', 'inbox', 'kafka', 'dekaf')} B on Kafka and Dekaf. The sampled boxes are 232 B (AttemptAsync), 256 B (BeginProcessingAsync) and 192 B (TryInsertAsync).",
              'neither as a miss rate', 'One new box of each type costs 680 B for a single attempt, so the Kafka and Dekaf estimates exceed what one attempt would allocate. Tick weights locate the methods but cannot give a miss rate or the saving of another builder. The Kafka consumer starts the inbox chunks of a poll together through Task.WhenAll, so simultaneous suspensions can outpace the per-thread and per-core caches. Count new boxes directly before changing the builder.'),
    'AM-22': ('byte[] per symbol encode, 80 B for the two default symbols.',
              'Direct probe: 80 B for both symbols. The earlier 1,143-1,304 B per message came from tick weights under Encoder.WriteSymbol.',
              'inventory', 'The 1,143-1,304 B estimate is withdrawn. Every sampled object under WriteSymbol and Properties.WriteField is a 40 B array. A tick also carries the bytes allocated since the previous tick, so most of that weight belongs to other allocations, such as the 8,456 B encode array.'),
    'IN-R01': ('Per-delivery OutboxDbContext from the shared registration costs "KBs".',
               'Not exercised. The earlier ledger attached about 41 KB per consumed message here.',
               'no measurement', 'The harness calls AddInboxServices<BenchmarkInboxDbContext>, the generic registration at line 44, so the samples belong to IN-38. The non-generic registration at line 25 ran in no arm.'),
    'IN-38': ('TDbContext and its EF internals per delivery: "KBs without a pooled factory".',
              f"e2e rabbit-ef tick-weight estimate: {span('IN-38', 'inbox')} B per consumed message under the generic registration and the repository's first use of the context. Paired process totals: 74,907 B per admitted message with AddDbContextFactory, 31,146 B with AddPooledDbContextFactory.",
              'measurement', 'The cause is right and the size was understated. The group is inclusive EF work: creating the context, resolving its services and building its model access. The host-level evidence is the paired difference of 43,762 B per admitted message, with one run per setting.'),
    'IN-33': ('EF SaveChanges internals per commit: "small with nothing tracked; tens of KB with tracked entities".',
              f"e2e rabbit-ef tick-weight estimate: {total('rabbit-ef', 'inbox', i='IN-33'):,.2f} B per consumed message for the whole commit group under ProcessingSession.CommitAsync, with the harness's tracked business row.",
              'measurement (about 10.5 KB with one tracked row)', 'The path rule read SaveChanges first and called 5,373 of the 5,562 samples write work. The earlier 7,551 B divided those by produced messages and the rest by consumed messages. The group includes the transaction commit (IN-34) and the business row; an empty handler was not measured.'),
    'SE-10': ('PoolingArrayBufferWriter/ArrayBufferWriter growth is once per thread below 1 MiB.',
              'No sample belongs to SE-10. The sampled growth is in the payload writer of the unit of work, WN-16, and occurs with both codecs.',
              'inventory (the samples belong to WN-16)', "SE-10 describes the serializer's own per-thread buffers. The growing writer is NpgsqlArrayWriteBuffer.Payload."),
    'WN-16': ("A payload above about 85 KB allocates a new large array when the shared pool misses.",
              f"e2e tick-weight estimates of payload writer growth: {span('WN-16', 'write', *JSON_ARMS)} B per produced message with JSON, {span('WN-16', 'write', *MSGPACK_ARMS)} B with MessagePack. The sampled arrays are 32,792 to 1,048,608 B.",
              'measurement (growth occurs); the cause is not established', 'Growth is not specific to MessagePack. With JSON the generated BenchmarkEventSerializeHandler is the nearer caller, so the old rules filed the same growth under the harness. The stacks show that the pool returned a new array but not why. Record requested and returned capacities, concurrent leases and pool misses before choosing a change.'),
    'ST-01': ('Store totals text (merged store-npgsql): "roughly 3 boxes x 150 B per 8 KB of rows read, so about 55 B per KB of payload" (440 B per message at 8 KB).',
              f"e2e tick-weight estimates: {span('ST-01', 'dispatch', 'rabbit', 'rabbit-copy', 'rabbit-msgpack', 'rabbit-ef', 'amqp10', 'amqp10-rerun')} B per message at 8 KB bodies, {span('ST-01', 'dispatch', 'kafka', 'dekaf')} B at 4 KB, about {span('ST-01', 'dispatch', 'rabbit-b512')} B at 512 B.",
              'measurement (and the corrected per-message figure of 85-100 B)', 'Only refills that wait for the socket allocate, and the estimate does not grow with the body between 4 and 8 KB. It holds for full batches of 100 only.'),
    'TO-11': ('NatsConnection.RequestAsync box about 900 B per message (sampled in the ProtoPromise step-0 run).',
              f"e2e jetstream: {ticks('jetstream', 'TO-11')} samples of the publisher's RequestAsync box, each object 576 B. The window is invalid, so there is no figure per message.",
              'measurement for the object size only', 'The earlier 546 B per message is withdrawn, because the counts and the allocation counter cover different time spans. The older 900 B was itself a sampled estimate.'),
    'RQ-01': ('One 36-char message id string per message, 96 B.',
              f"e2e tick-weight estimates: {span('RQ-01', 'dispatch')} B per dispatched message; every sampled string is 96 B.",
              'inventory', 'ConfirmWaiter.Arm allocates the string for every message unconditionally, so 96 B is exact. The spread shows how far a tick-weight estimate can be from a known cost.'),
    'M-03': ('NATS reply exceptions of about 130 B per produced message, source request unknown (the first version of this entry).',
             'Broker probe: 0, 32, 32 and 0 caught exceptions for four groups of 32 deliveries with DoubleAck off, on, on, off.',
             'probe', "The source is the consumer's double acknowledgement, one caught exception each. The per-produced figure is dropped: it used an invalid window and the wrong message count. No allocation per acknowledgement was measured."),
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
    """Median over the arms with a usable window of the tick-weight estimate; rows with and without a managed caller add up within an arm."""
    arms = collections.Counter()
    for m in e.get('measured') or []:
        if m.get('windowStatus') == 'usable':
            arms[m['arm']] += m['bytesPerMessage']
    return statistics.median(arms.values()) if arms else None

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
        direct = DIRECT.get(e['ids'][0])
        tick = row['measured'] is not None
        row['bpm'] = round(direct[0] if direct else row['measured'] if tick else (est_ or 0) / div, 1)
        row['basis'] = (direct[1] if direct else 'tick-weight estimate (median of usable arms)' if tick else
                        'estimate + payload length' if e.get('payloadSized') else f'estimate / {div}' if div > 1 else 'estimate')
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
json.dump(out, open(os.path.join(D, 'inventory.json'), 'w', encoding='utf-8', newline='\n'), indent=1, ensure_ascii=False)

# ---- tables for reconcile.md ----
L = []
def t(head, rows):
    L.append('| ' + ' | '.join(head) + ' |')
    L.append('|' + '---|' * len(head))
    for r in rows:
        L.append('| ' + ' | '.join(str(x) for x in r) + ' |')
    L.append('')

L.append('### WEIGHT')
def weight(arm, bucket, linked=None):
    v = sum(x['weight'] for x in match[arm]['rows'] if x['bucket'] == bucket and linked in (None, x['linked']))
    return f"{v:,} ({100 * v / match[arm]['window']['weight']:.2f}%)"
t(['Arm', 'Window', 'Total weight', 'Matched, library', 'Matched, no managed caller', 'Unmatched, library', 'Unmatched, no managed caller', 'Not library'],
  [(a, match[a]['window']['status'], f"{match[a]['window']['weight']:,}", weight(a, 'matched', True), weight(a, 'matched', False),
    weight(a, 'unmatched', True), weight(a, 'unmatched', False), weight(a, 'not-library')) for a in ARMS])

num = lambda v, n=2: '-' if v is None else f'{v:,.{n}f}'
for name, rows in (('RECON', [r for r in recon if r['status'] != 'diagnostic']), ('RECON-diagnostic', [r for r in recon if r['status'] == 'diagnostic'])):
    L.append('### ' + name)
    t(['Arm', 'Window', 'Path', 'Inventory predicts (B/msg)', 'Library-linked, tick estimate (B/msg)', 'Of it, library frame first', 'Matched to ids', 'Not matched', 'Ticks'],
      [(r['arm'], r['status'], r['path'], 'not modelled' if r['accounted'] is None else num(r['accounted'], 0), num(r['linked']), num(r['libraryOnly']),
        num(r['matched']), num(r['unmatched']), r['ticks']) for r in rows])

L.append('### PERID')
rows = []
of = lambda ms, *status: [m for m in ms if m.get('windowStatus') in status]
for i in sorted(meas, key=lambda x: (-max((m['bytesPerMessage'] for m in of(meas[x], 'usable')), default=0), x)):
    ms = [m for m in meas[i] if 'arm' in m]
    if not ms:
        continue
    e = byid[i]
    arms = lambda ms: ', '.join(f"{m['arm']} " + (f"({m['ticks']} ticks)" if m['bytesPerMessage'] is None else f"{m['bytesPerMessage']:,.0f}") for m in ms)
    rows.append((i, e.get('owner', ''), e.get('frequency', ''), e.get('bytesEach', '')[:60], arms(of(ms, 'usable', 'invalid')), arms(of(ms, 'diagnostic'))))
t(['Id', 'Owner', 'Frequency', 'Inventory bytes', 'Tick-weight estimate, B/msg per arm', 'Diagnostic windows, not ranked'], rows)

L.append('### DUPLICATES')
t(['Kept', 'Frequency', 'Merged into it', 'Its frequency'],
  [(e['ids'][0], e.get('frequency'), d['id'], d['frequency']) for e in E for d in e.get('duplicates', []) if d['frequency'] != e.get('frequency')])

L.append('### MICRO')
t(['Id', 'Report', 'Benchmark', 'Measured'], PROBES)

for name, rows_, key in (('RANK-library', [r for r in rank if r['owner'] == 'library'], 'bpm'),
                         ('RANK-thirdparty', [r for r in rank if r['owner'] in ('third-party', 'runtime')], 'bpm'),
                         ('RANK-required', [r for r in rank if r['owner'] == 'required'], 'bpm')):
    L.append('### ' + name)
    t(['#', 'Id', 'Applies to', 'Frequency', 'B/msg at batch 100', 'Basis', 'Default options', 'Verdict', 'Member', 'Type'],
      [(n, r['id'], r['applies'], r['frequency'], f"{r['bpm']:,.0f}", r['basis'], 'yes' if r['default'] else 'no: ' + r['condition'][:70].replace('|', '/'),
        r['verdict'], r['member'][:50].replace('|', '/'), r['allocType'][:60].replace('|', '/')) for n, r in enumerate(rows_[:45], 1)])
for name, rows_ in (('IDLE', idle), ('ERROR', err[:30]), ('PERIODIC', periodic[:30])):
    L.append('### ' + name)
    t(['Id', 'Owner', 'Applies to', 'Frequency', 'Bytes each (estimate)', 'Tick estimate B/msg', 'Member', 'Type'],
      [(r['id'], r['owner'], r['applies'], r['frequency'], r['estimate'], '' if r['measured'] is None else round(r['measured'], 1), r['member'][:50].replace('|', '/'), r['allocType'][:60].replace('|', '/')) for r in rows_])
tables = '\n'.join(L)
open(os.path.join(W, 'tables.md'), 'w', encoding='utf-8').write(tables)
json.dump({'rank': rank[:60], 'recon': recon, 'contradictions': C}, open(os.path.join(W, 'rank.json'), 'w'), indent=1)
with open(os.path.join(D, 'reconcile.md'), encoding='utf-8') as f:
    text = f.read()
for section in re.split(r'^### ', tables, flags=re.M)[1:]:
    name, body = section.split('\n', 1)
    start, end = f'<!-- table {name} -->\n', f'<!-- end {name} -->\n'
    if text.count(start) != 1 or text.count(end) != 1:
        raise ValueError(f'reconcile.md needs one pair of markers for the table {name}')
    text = text[:text.index(start) + len(start)] + body.strip() + '\n' + text[text.index(end):]
with open(os.path.join(D, 'reconcile.md'), 'w', encoding='utf-8', newline='\n') as f:
    f.write(text)
print(len(out), 'inventory rows;', len(new_entries), 'measured-only;', len(C), 'contradictions;', len(CORRECTIONS), 'corrections;', len(rank), 'ranked;', len(idle), 'idle;', len(err), 'error;', len(periodic), 'periodic')
