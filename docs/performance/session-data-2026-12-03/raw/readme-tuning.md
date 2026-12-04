## Performance tuning

The defaults target messages of about 4-8 KB: a domain event that a MassTransit consumer reads inside its envelope. Every option below is measured against those defaults, by message size where the data exists. Most numbers come from one host per experiment (a Windows workstation, a quiet 2 vCPU Linux KVM, a shared cloud VM), so read them as leads, not guarantees, and measure on your own host before changing a default. "Not measured" means no run exists. The sources are in [docs/performance](docs/performance/options.md).

| Option | Default | Change it when |
|---|---|---|
| [Completion mode](#completion-mode) | `MarkProcessed` | Messages are small (under about 4 KB of JSON) and you need no history: `DeleteMessage` |
| [Compression](#compression) | none in the app; PostgreSQL's pglz above about 2 KB | Repetitive text bodies over RabbitMQ: MessagePack LZ4. Stable schemas where bytes matter: Zstd with a dictionary |
| [Waking the dispatcher](#waking-the-dispatcher) | in-process signal, plus a 5 s poll | The dispatcher runs in its own process: `AddOutboxListenNotify`, or the WAL watcher |
| [Dispatch data source](#dispatch-data-source-no-reset-on-close) | the shared data source | Always worth it: a separate source with `UseOutboxDispatchSettings` (No Reset On Close, a warm pool) |
| [Async dispatch commits](#async-dispatch-commits) | off | Consumers are idempotent and dispatch commits are the bottleneck |
| [`CommitWithInsert`](#commitwithinsert) | off | Single-message saves over a network, with idempotent retries |
| [`ClaimWithSave`](#claimwithsave) | off | A backlog drains against a database 1.5 ms or more away |
| [`PublishParallelism` and `ConcurrentBatches`](#publishparallelism-and-concurrentbatches) | 16 and 1 | The broker's confirm latency or a backlog is the limit, and consumers tolerate more duplicates |

### What a 4-8 KB message looks like to the outbox

The outbox stores the bare message, not the MassTransit envelope: `MassTransitOutboxPublisher` publishes the row through the bus, and a wire format (`.MassTransit<T>()`) writes the envelope around the stored JSON at send time. Measured on 2026-12-03 with MassTransit 8.5.12's System.Text.Json serializer and an `OrderSubmitted` record with order lines:

| Domain message, bare JSON | MassTransit envelope on the wire | Stored by PostgreSQL (pglz) |
|---:|---:|---|
| 844 B | 2,164 B | 848 B, in the row |
| 2,549 B | 4,859 B | 1,618 B, in the row (compressed) |
| 4,806 B | 8,437 B | 2,757 B, out of line (TOAST) |
| 9,360 B | 15,631 B | 4,973 B, out of line (TOAST) |

MassTransit adds about 1 KB of headers and re-indents the nested message, so a 4-8 KB envelope is a 2.5-4.8 KB stored message. PostgreSQL moves a value out of line once the compressed row passes about 2 KB, and that boundary falls inside the 4-8 KB range. It is the reason the completion mode below depends on size. The existing experiments' "4 KiB JSON" cells were synthetic and compressed enough to stay in the row; no outbox run used envelope-shaped JSON yet.

### Completion mode

After a batch publishes, its save either marks each message processed or deletes it, in the same commit.

| `OutboxCompletion` | Save | History | Cleanup |
|---|---|---|---|
| `MarkProcessed` (default since 0.1.1) | sets `processed_on_utc` | until `ProcessedRetentionDuration` (7 days) | `AddOutboxCleanupService()` deletes expired rows |
| `DeleteMessage` (the 0.1.0 default) | deletes the message | none; read counts from the `outbox.messages_*` metrics | nothing to purge |
| `DeleteInline` | deletes rows up to 2,000 stored payload bytes, marks larger rows | for the larger rows | as `MarkProcessed` |

| Measured, delete against mark | 256-512 B | 1 KiB | 4 KiB JSON (in the row) | 8 KB (out of line) | 64 KiB |
|---|---|---|---|---|---|
| Complete, batch of 100 (quiet Linux KVM) | **1.067** vs 1.823 ms | not measured | not measured | 2.635 vs **1.765** ms | not measured |
| WAL per message (E12, Windows) | **662** vs 1,157 B | **1,452** vs 2,719 B | **1,744** vs 3,290 B | not measured | 76,480 vs **71,643** B |
| Drain (E12, Windows) | 46.9k vs 44.2k msg/s | 49.2k vs 39.7k | 34.4k vs 30.5k | not measured | 4.1k vs **6.0k** |
| Cleanup run (E4, Windows, retention 0) | **28** vs 225 ms | not measured | not measured | **27** vs 1,356 ms | not measured |

For a message kept in the row, a mark rewrites the whole row, payload included, so deleting wins. For a message stored out of line, a mark rewrites only the small row and the payload is not copied, while a delete must also delete its TOAST chunks, so marking wins. With realistic envelope-sized JSON the crossover is around 4.5 KB of bare JSON (see the table above). `DeleteInline` follows that rule per row, but it has only one Windows lead.

Drawbacks: `MarkProcessed` keeps rows for 7 days, so the table is larger and the cleanup service must run, or the table grows without bound; it writes more WAL for rows kept in the row. `DeleteMessage` keeps no history. `DeleteInline`'s 2,000-byte limit approximates "stored in the row" under the default TOAST settings.

```csharp
// Default: no call needed. Run cleanup in one host, or published rows are never deleted.
builder.Services.AddOutboxCleanupService();
builder.Services.Configure<OutboxOptions>(o => o.ProcessedRetentionDuration = TimeSpan.FromDays(1)); // default 7 days

// Small messages, no history needed:
builder.Services.AddOutboxCompletion(OutboxCompletion.DeleteMessage);
// Mixed sizes: delete small rows, mark large ones (measure first):
builder.Services.AddOutboxCompletion(OutboxCompletion.DeleteInline);
```

`AddOutboxCompletion` can be called before or after the outbox registration, and the first call wins. A store you build yourself takes `new NpgsqlPooledOutboxStore(source) { Completion = OutboxCompletion.DeleteMessage }`.

### Compression

Nothing is compressed in the application by default. PostgreSQL compresses a stored payload with pglz once the row passes about 2 KB, which halves JSON (2.06x at 16 KB, E14). Two opt-in layers compress before the insert, so they shrink the row, the WAL and the bytes sent to the broker.

| Payload | MessagePack LZ4, repetitive text | MessagePack LZ4, random data | Zstd with a trained dictionary (stored size) |
|---|---|---|---|
| 512 B | 580 → 87 B; encode 3.3 µs against 1.0 µs | 580 → 596 B (larger); encode 7.0 µs against 0.7 µs | 69-75 B against 94-134 B plain, 26-28% of the JSON |
| 1-4 KB | not measured | not measured | 350-377 B against 1,216 B plain, 17-18% of the JSON |
| 8 KB | 8,260 → 125 B; **1.33x** end to end (5,309 against 4,003 msg/s) | **0.76x** (2,438 against 3,207 msg/s); a second run overlapped | 953-1,051 B against 3,576 B plain, 17-19% of the JSON |
| 128 KB | encode 146-160 µs, no allocation | no gain | not measured |

LZ4 pays off only for compressible bodies: on random or already compressed data it costs CPU and makes the message slightly larger. A JSON event sits between the two columns, and that middle is not measured. LZ4 is applied from `lz4MinBytes` (1,024 by default; the threshold was never swept). Zstd's gains come from the dictionary: without one it does not shrink small messages, and every producer, dispatcher and consumer must have each dictionary that rows were written with (an unknown dictionary id throws). Its CPU cost is not measured. Rows keep their own `content_encoding`, so switching either on or off later leaves old rows readable.

A direct RabbitMQ consumer must understand the `x-msgpack-lz4blockarray` or `x-zstd-dictionary` content encoding. Through `MassTransitOutboxPublisher` the dispatcher decodes the row and the bus sends its usual envelope, so consumers need nothing. A wire format (`.MassTransit<T>()`) needs JSON rows, so it cannot use either.

On the PostgreSQL side, `SET COMPRESSION lz4` did no better than pglz (1.90x against 2.06x at 16 KB), and is not recommended. `SET STORAGE EXTERNAL` (no server compression) cut the dispatch WAL of 3 KB JSON under `MarkProcessed` from 3,555 to 418 B per message, but doubled the table and the insert WAL. It helps only rows whose compressed size is 2-4 KB; larger rows are out of line already.

```csharp
// MessagePack with LZ4 for bodies from 1 KB (Princz.Outbox.Serialization.MessagePack)
builder.Services.AddMessagePackOutboxSerializer(useLz4: true, lz4MinBytes: 1024);

// Zstd with a dictionary trained offline on a few thousand real events (Princz.Outbox.Compression.Zstd)
var inner = new MessagePackOutboxSerializer();
byte[] dictionary = ZstdOutboxDictionaries.Train(inner, sampleEvents);  // once, then ship the file
builder.Services.AddZstdDictionaryOutboxSerializer(inner, File.ReadAllBytes("outbox-v2.zdict"),
    previousDictionaries: [File.ReadAllBytes("outbox-v1.zdict")]);       // still reads v1 rows
```

```sql
-- Only for MarkProcessed with 2-4 KB compressed rows; affects rows written afterwards.
ALTER TABLE outbox.outbox_messages ALTER COLUMN content SET STORAGE EXTERNAL;
```

### Waking the dispatcher

A dispatcher in the same process as the producers is signalled at commit. A dispatcher in its own process learns of new rows in one of three ways, and the poll always runs as the safety net.

| Mode | Wake-up after a commit | Producer cost | Needs |
|---|---|---|---|
| Poll only (default), `PollInterval` 5 s | p50 2,545 ms, p99 4,939 ms end to end (E7) | none | nothing |
| `AddOutboxListenNotify` | about 0.7 ms; 4.5 ms p50 and 7.1 ms p99 end to end (E7) | not resolvable at 100 producers (E13); one NOTIFY per burst, after the commit | a held LISTEN connection, not through PgBouncer in transaction mode |
| `AddOutboxWalWatcher` (WAL watching) | about 0.1 ms | about 8% fewer commits/s at 100 producers on the same box (E13, ranges overlap) | `wal_level = logical`, a `REPLICATION` role, a direct connection to the primary |

Measured on a Windows workstation with small messages. The wake path does not depend on message size: NOTIFY carries no payload. The WAL watcher decodes all of the database's WAL, so its cost follows the write volume, which grows with 4-8 KB messages; that is not measured.

NOTIFY inside the producer's transaction is not offered on purpose: at 100 producers it cut commits from 13,820 to 1,119 per second (E13), because PostgreSQL serializes the commit of every notifying transaction. `AddOutboxListenNotify` sends it after the commit.

**Poll only**: a message waits up to `PollInterval` for a dispatcher in another process. An empty poll is one index probe, so a 1 s poll is cheap.

**LISTEN/NOTIFY** holds one connection per dispatcher. A producer that dies between its commit and its NOTIFY leaves those messages to the poll. A listener stuck in a long transaction lets PostgreSQL's notification queue fill until NOTIFY fails; that failure is logged and the poll still delivers.

**WAL watching** needs a server restart to set `wal_level = logical`, and is not available on every managed PostgreSQL. Each dispatcher instance uses one replication slot and one WAL sender, and the server decodes the database's WAL once per watcher. The slot is temporary, so a stopped dispatcher does not make the server keep WAL. A long open transaction delays the first connect. The publication `outbox_wal` stays when you remove the call: drop it by hand. Use it where `wal_level = logical` is already on, or where PgBouncer in transaction mode rules out NOTIFY for the producers; otherwise prefer LISTEN/NOTIFY.

```csharp
// Poll only: register neither. A shorter poll if seconds are too long:
builder.Services.Configure<OutboxOptions>(o => o.PollInterval = TimeSpan.FromSeconds(1));

// LISTEN/NOTIFY, in the dispatcher AND in every producer. A direct connection, not transaction-mode PgBouncer.
await using var listenDataSource = NpgsqlDataSource.Create(directConnectionString);
builder.Services.AddOutboxListenNotify(listenDataSource);           // channel "outbox"

// WAL watching, in the dispatcher only; producers change nothing.
builder.Services.AddOutboxWalWatcher(replicationConnectionString);  // publication "outbox_wal"
```

### Dispatch data source (No Reset On Close)

Give the dispatcher a data source of its own, built with `UseOutboxDispatchSettings`. It sets `No Reset On Close`, a warm pool sized for `ConcurrentBatches`, no enlisting, no multiplexing and a 30 s keepalive. Without the reset, a connection that returns to the pool skips `DISCARD ALL`, and the statements the dispatcher prepared on it stay prepared for the next batch.

| One-message read | Shared source | `UseOutboxDispatchSettings` |
|---|---:|---:|
| Quiet Linux KVM, localhost | 0.181 ms | 0.084 ms |
| CI runner | 0.182 ms | 0.136 ms |
| 0.5 ms network delay (a lead) | 0.764 ms | 0.724 ms |

These measure the whole bundle, not the reset alone, and none was measured by message size. At 4-8 KB and a batch of 100 the saving is tens of microseconds per batch.

The risk is state left on a connection. The dispatcher sets none: its only settings are `SET LOCAL`, which end with the transaction. So the source must stay the dispatcher's alone: never share it with code that runs session-level `SET`, creates temporary tables, takes session advisory locks or LISTENs, because that state would carry into the next batch. A broken connection is still discarded, not pooled. Through a pooler such as PgBouncer the server-side reset is the pooler's job, and that combination is not measured.

```csharp
var dispatch = new NpgsqlDataSourceBuilder(connectionString)
    .UseOutboxDispatchSettings(concurrentBatches: 1, OutboxDispatchConnections.Pooled); // same values as below
await using var dispatchDataSource = dispatch.Build();
builder.Services.AddNpgsqlOutboxServices(dataSource, dispatchDataSource: dispatchDataSource);
// Only the reset, on a builder of your own: builder.ConnectionStringBuilder.NoResetOnClose = true;
```

### Async dispatch commits

The dispatcher commits one transaction per batch to record its outcomes. With `synchronous_commit = off` on the dispatch data source, those commits return before the WAL is flushed. Producers keep the durable data source, so a saved message is never lost.

| Payload / messages per batch, `PublishParallelism` 64 | Durable | Async | Gain |
|---|---:|---:|---:|
| 512 B / 100 | 14,075 msg/s | 15,861 msg/s | 1.13x, ranges overlap |
| 8 KB / 100 | 4,511 msg/s | 6,285 msg/s | 1.39x, ranges nearly touch |
| 512 B / 1 | 463 msg/s | 642 msg/s | 1.39x |
| 8 KB / 1 | 410 msg/s | 583 msg/s | 1.42x |

One Windows workstation with Docker, OS and disk not recorded. The gain follows the disk's flush time. Production Linux hardware is not measured, and an earlier run on managed Linux found no consistent benefit.

The price: after a PostgreSQL crash, power loss or failover, the outcome commits of the last moments (up to three times `wal_writer_delay`, about 0.6 s by default) are forgotten, and those messages are published again. Delivery is at least once already, so idempotent consumers absorb it, but the number of duplicates after a crash is not measured. With a synchronous standby, the commit stops waiting for the standby too. `ReplayAsync` always commits durably.

It is not the default because the gain is a single-host lead, it adds duplicates after every crash, and turning it on needs a data source of the dispatcher's own, which the library cannot create from yours. Never set it on the producers' data source: a business transaction and its message would be lost together after a crash, after the caller was told they succeeded.

```csharp
var dispatch = new NpgsqlDataSourceBuilder(connectionString)
    .UseOutboxDispatchSettings(concurrentBatches: 1, OutboxDispatchConnections.Pooled);
dispatch.ConnectionStringBuilder.Options = "-c synchronous_commit=off";
await using var dispatchDataSource = dispatch.Build();
builder.Services.AddNpgsqlOutboxServices(dataSource, dispatchDataSource: dispatchDataSource);
```

Behind PgBouncer in transaction mode, `Options` may be dropped: use a dedicated dispatch role with `ALTER ROLE outbox_dispatch SET synchronous_commit = off`. The EF Core registration has no dispatch data source argument, so it needs the role as well.

### CommitWithInsert

A producer's save normally takes two round trips: the insert, then `COMMIT`. With `CommitWithInsert` both go in one batch. PostgreSQL still flushes the WAL before it answers, so the save stays atomic and durable.

| Payload | Messages per commit | Default | With the option |
|---|---:|---:|---:|
| 512 B | 1 | 640 msg/s | **795** msg/s (Array writer) |
| 8 KB | 1 | 607 msg/s | **758** msg/s (Array writer) |
| 512 B | 100 | 41,557 msg/s | **51,908** msg/s (Array writer) |
| 8 KB | 100 | 9,576 msg/s | 10,353 msg/s (Array writer; ranges overlap) |
| 128 KiB | 100 | 212 ms per save | 225 ms per save (benchmark adapter, slower) |

One workstation, OS not recorded, localhost, so one saved round trip is about 0.28 ms; the gain grows with the distance to the database. 4 KB and a remote database are not measured.

The price is a wider ambiguous window: if the caller's connection drops while the insert waits on a lock, the transaction may still commit after the caller gave up, and a caller that retries can then write its business change and its message twice. That case has no integration test yet. The Copy writer cannot carry the commit and is rejected at start-up, and the EF Core writer ignores the option. Business SQL must run on `INpgsqlOutboxUnitOfWork.Connection` and `.Transaction` before `CommitAsync`.

It is not the default because it changes what a lost connection means for every caller's retries, and it would make the Copy writer fail at start-up with default options.

```csharp
builder.Services.AddNpgsqlOutboxServices(dataSource, writerMode: OutboxWriterMode.Array); // or Batch, not Copy
builder.Services.Configure<OutboxOptions>(o => o.CommitWithInsert = true);
```

### ClaimWithSave

While a backlog drains, each full batch costs two round trips: save the outcomes and commit, then claim the next batch. With `ClaimWithSave` the save also claims the next batch in the same command.

| 512 B × 100 per batch | Chained against unchained drain rate |
|---|---|
| Localhost, 1 or 4 lanes | 0.99x and 1.02x, noise |
| 0.66 ms round trip, 1 lane | 1.09x, ahead in 6 of 8 runs, ranges overlap |
| 0.66 ms round trip, 4 lanes | 1.03x |
| 0.76 ms round trip, CI runner | +1% to +5% in most runs |
| 1 ms or more, any size above 512 B | not measured |

A batch of 100 already takes 13-15 ms, so one round trip saved is a few percent, less for larger messages. The next batch's rows stay locked from the save until they are published, so other instances skip them; a claimed batch that is not dispatched is rolled back. A failed claim after the commit only means the lane reads again. A lane's first batch, a partial batch and the retry lane save as before. It is off by default because no measurement met its 10% gate.

```csharp
builder.Services.Configure<OutboxOptions>(o => o.ClaimWithSave = true);
```

### PublishParallelism and ConcurrentBatches

`PublishParallelism` (default 16) is how many messages of one batch wait for a broker confirm at once. `ConcurrentBatches` (default 1, at most 16) is how many batches run at once, each with its own transaction and connection. Up to `ConcurrentBatches × PublishParallelism` publishes are in flight per dispatcher.

| RabbitMQ, end to end | 512 B | 8 KB |
|---|---|---|
| `PublishParallelism` 4 / 16 / 32 / 64 (E3, Windows) | 5,436 / 10,897 / 13,324 / 15,369 msg/s | not measured |
| Confirm p99.9 at 4 / 16 / 32 / 64 (E3) | 1.1-1.3 / 1.6-7.3 / 6.4-15.8 / 8.9-16.9 ms | not measured |
| 16 against 64 (quiet Linux KVM) | 7,808 against 11,529 msg/s | 6,080 against 7,501 msg/s, ranges overlap |
| `ConcurrentBatches` 1 against 4 (E10, Windows, localhost) | 12,103 against 40,196 msg/s | not measured |

The risk grows with both. **Duplicates after a broker stall grow with `PublishParallelism`**: every message in flight when a stall ends the batch is published again, up to p messages, or 2p when the batch had already confirmed one and retries are charged. E3 measured 8 at p4, 16 at p16, 32 at p32 and 64 at p64. Consumers must deduplicate, for example with the [inbox](#consuming-with-the-inbox). The confirm tail grows too, as the table shows. Messages of a batch are published concurrently, so there is no per-key order (put a version in the event). Each concurrent batch holds a transaction, its row locks and a connection until its publishes end, which during a stall lasts up to `PublishBatchTimeout` plus 30 s and holds back vacuum in the whole database. Nothing caps the total across instances: `instances × ConcurrentBatches × PublishParallelism`.

16 is the default because it doubles 4 with a small tail, while 32 and 64 add 1.2x and 1.4x for a ten times longer p99.9 and twice and four times the duplicates. `ConcurrentBatches` stays at 1 because its gain was measured only on Windows against a local database, and each step multiplies open transactions and connections.

```csharp
builder.Services.Configure<OutboxOptions>(o =>
{
    o.PublishParallelism = 32; // default 16: more throughput, more duplicates after a stall, a longer confirm tail
    o.ConcurrentBatches = 2;   // default 1: size the dispatch pool for ConcurrentBatches + 1
});
```

Keep `idle_in_transaction_session_timeout` above `PublishBatchTimeout` plus 30 s, and pass the same `concurrentBatches` to `UseOutboxDispatchSettings`.
