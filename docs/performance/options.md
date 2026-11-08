# Performance options introduced after main 3419ffb

These options are explicit choices. They preserve durable initial saves, persistent mandatory broker confirmations, token-fenced outcomes, and at-least-once recovery. They do not provide global message ordering.

## Producer selection

```csharp
services.AddNpgsqlOutboxServices(dataSource, writerMode: OutboxWriterMode.Prepared);
```

Factory-created Npgsql writers expose `INpgsqlOutboxUnitOfWork.Connection` and `.Transaction` for business commands. Cast the returned unit, enlist commands in that transaction, and finish with the unit's `CommitAsync`. Do not commit or dispose those resources independently. Both rollback and commit of business writes together with the new memory-publish path are covered by integration tests.

Modes are `Compatibility` (existing default), `Prepared` (V2 with pooled metadata/parameter holders), `Array` (typed UNNEST), and `Copy` (binary COPY). `PublishAfterCommit` was removed with persisted leases and now throws at registration. Existing `useArrayInsert` and `useBinaryCopy` flags remain supported; do not combine them with a non-default writer mode.

Prepared statements remain attached to their owning connector; only reusable typed parameter holders are pooled. The optional CommandPool adapter is separate from this producer selection and still cannot join a business transaction.

## Committing in the insert's round trip

```csharp
services.Configure<OutboxOptions>(options => options.CommitWithInsert = true);
```

Off by default. The `Compatibility`, `Prepared` and `Array` writers then send `COMMIT` in one batch with the insert, so a save waits on one round trip instead of two. PostgreSQL still flushes before replying, and a failed insert skips the `COMMIT`. A unit with no messages commits as before. `Copy` has no batch to carry it and is rejected, and the EF writer ignores the option.

Use it when you accept this cost: the ambiguous window now covers the insert as well as the commit. If the client process dies, loses its connection, or gives up without a successful cancel while the insert waits on a lock, such as behind a migration's table lock, the transaction can still commit after the caller stopped waiting. The server has already received `COMMIT`. The save stays atomic and nothing is lost, but a caller that retries can repeat its business writes and message, so use this only where retries are idempotent.

## Publishing committed bytes from memory (removed)

This mode inserted rows with a lease so a local queue could publish them without reading them back. It depended on persisted leases, which the row-lock dispatcher removed, so selecting it now throws. Its measured gain was small outside multi-message transactions. Earlier results remain in [the result notes](results-2026-11-04.md).

## Bounded overlapping dispatch batches

```csharp
services.Configure<OutboxOptions>(options =>
{
    options.ConcurrentBatches = 2; // default 1; at least 1; size the dispatch pool for it
    options.OutboxProcessorMaxParalleism = 8; // per batch: up to 2 × 8 = 16 publishes in flight
});
```

The worker runs up to `ConcurrentBatches` lanes, each repeating read/publish/save in its own DI scope and transaction. Lanes start after a full batch and stop on a partial one, so sparse traffic costs one read and a slow message delays only its own lane. The public `OutboxPipeline.DispatchAsync` remains a finite wave. This allows the database read for one batch to run while another batch waits for broker confirms. Each cycle keeps its own transaction, row locks, outcome commit and payload ownership, and holds one dispatch connection until it commits, so the dispatch pool needs at least `ConcurrentBatches` connections.

Each batch limits only its own publishing to `OutboxProcessorMaxParalleism`; nothing caps batches together, so up to `ConcurrentBatches * OutboxProcessorMaxParalleism` publishes can be in flight. A broker stall therefore charges a retry to more messages, and a closed shared channel can interrupt messages of several batches. An interrupted message is republished without its own batch's siblings, but other batches keep publishing during that retry, so a failure they cause can be charged to it. Messages not started before the batch's publish deadline spend no retry. The shared gate this replaces allocated about 170 B per message under contention (measured 2026-11-07).

This is overlapping batch dispatch, not arbitrary prefetch or an unbounded channel. At most `ConcurrentBatches * OutboxProcessorBatchSize` locked rows are held by the normal pipeline. Custom stores must support the lifetimes/concurrency selected by their DI registration; the EF-backed scoped store holds one batch per scope.

## Direct RabbitMQ binary default and explicit codecs

Reference `integrations/Princz.Outbox.MessagePack/Princz.Outbox.MessagePack.csproj` (package ID `Princz.Outbox.MessagePack`; not published by this change).

```csharp
using Princz.Outbox.Serialization;
using Princz.Outbox.Serialization.MessagePack;

services.AddRabbitMqOutboxSerializer(
    legacySerializer: new SystemTextJsonOutboxSerializer(jsonOptions));
```

The new RabbitMQ helper defaults to MessagePack/LZ4 with a contractless resolver for public event classes. With no explicit legacy serializer, it reads JSON using `JsonSerializerDefaults.Web`; pass the original serializer for custom JSON settings. The first serializer registration wins, so explicit `AddSystemTextJsonSerializer(...)` and `AddMemoryPackSerializer()` remain supported. MemoryPack needs generated event contracts. This helper selects the stored/wire representation for a new RabbitMQ setup; it does not override existing registrations or change MassTransit's transport envelope.

`MessagePackOutboxSerializer.CreateRabbitMqDefault(...)` provides the same selection for constructing a serializer/publisher before building the host; register that serializer instance as `IOutboxSerializer`. The default uses MessagePack's built-in sequence pool backed by `ArrayPool<byte>.Shared`, removing repeated large scratch-buffer allocations at the cost of retaining more reusable memory. See the [paired codec and incremental-reader results](rabbitmq-codecs-streaming-2026-11-05.md) and the integration README for concrete startup code.

The lower-level `AddMessagePackOutboxSerializer(...)` keeps its existing contract-based resolver and explicit legacy-fallback behavior. New payloads carry eight magic bytes, a version byte and a compression byte. The reader accepts both new plain and new compressed rows regardless of its current write option. Unsupported versions or compression values fail explicitly. Both registration helpers use MessagePack's untrusted-data security settings. Set `useLz4: false` for plain MessagePack or supply resolver options for explicit contracts.

The core `IOutboxSerializer.DeserializeMemory` default method preserves existing custom serializers while allowing memory-based codecs to avoid the span-to-array copy. The normal MassTransit publisher now calls that method and continues to produce its usual MassTransit transport envelope.

The direct RabbitMQ adapter sends stored bytes, including the header. Set `RabbitMqOutboxPublisherOptions.Serializer` to the same resolved serializer used by the producer. `IOutboxSerializer.GetContentType` identifies each row, so legacy JSON retains `application/json` and new MessagePack uses `MessagePackOutboxSerializer.ContentType`. An explicit publisher `ContentType` overrides all rows; omit it for mixed tables. Without a serializer or override, payloads starting with `{` or `[` keep JSON metadata and anything else is sent as `application/octet-stream`. That is a first-byte check, so set `Serializer` for binary rows. Receivers need the matching decoder and legacy fallback; a raw MessagePack decoder alone does not understand the outbox version header.

## Payload reads and allocation work

Payloads are read with asynchronous streaming. A synchronous `GetBytes` option was removed: it could block a thread on network I/O and showed no consistent gain.

The dispatcher rents failure scratch arrays only when needed. Existing pooled payloads and struct descriptors remain in use; the old span-based `PooledOutboxMessageStructDto` is not promoted into the asynchronous publishing path.

Metrics include `outbox.read_duration`, `outbox.save_duration` (outcomes and commit), `outbox.rollback_duration` (a batch disposed without a successful save), `outbox.transaction_duration` (from opening the connection until it is returned) and `outbox.messages_acquired`, alongside the publish duration. `outbox.messages_failed_permanently` is exact. The lease-era `outbox.claim_duration`, `outbox.complete_duration`, `outbox.committed_queue_age`, `outbox.messages_claimed` and `outbox.claims_lost` were removed.

For a data source used only for dispatch, `No Reset On Close=true` skips Npgsql's state reset on each pool return. A local run showed about 23% more store operations per second, which matters little at batch 100. Do not set it on a source other code shares.

## Measurement and acceptance

The `benchmarks/Outbox.Tuning` harness:
- Uses real PostgreSQL and RabbitMQ, logged durable saves and confirmed mandatory publishing.
- Decodes consumer payloads and checks message identity, duplicates and completed-row counts.
- Randomizes case order and warms each configuration.
- Records throughput, producer/dispatch time, raw operation latencies, p50/p95/p99, managed allocation, process CPU, WAL bytes and stage times.
- Measures overlapping batches with matching `WorkBatches` controls.
- Supports repetitive and seeded high-entropy payloads.
- Can include the source-pinned optional CommandPool package.

Raw samples, traces and packages go under git-ignored `artifacts/`. Published conclusions must name the machine, exact builds, measured guarantees and limits. These are not sustained-load or power-loss benchmarks.

See [the local evaluation and selected candidates](results-2026-11-04.md) and [preview release notes](release-notes.md).

Future experiments and their acceptance criteria are listed in [remaining performance ideas](remaining-ideas.md).

See [the article review](article-review-2026-11-04.md) for recommendations intentionally not copied.
