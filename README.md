# Princz.Outbox

New performance work: [selectable writers, optional versioned MessagePack (LZ4 opt-in) and bounded overlapping batches](docs/performance/options.md).

[Remaining performance ideas and validation priorities](docs/performance/remaining-ideas.md).

[Monitoring and troubleshooting](docs/monitoring.md): long transactions, dead tuples, lanes, pg_stat_statements, bloat.

Status and breaking changes: [release notes](docs/performance/release-notes.md). Dated handovers under `docs/` are historical.

Transactional outbox/inbox pattern library for .NET. Provides reliable at-least-once message delivery for microservices using PostgreSQL and MassTransit (RabbitMQ).

## Projects

- `Princz.Outbox` — the library
- `Princz.Outbox.Test` — integration tests (Testcontainers: PostgreSQL, RabbitMQ)
- `Princz.Outbox.Benchmark` — BenchmarkDotNet benchmarks

## Build

```bash
dotnet build Princz.Outbox.sln
dotnet test Princz.Outbox.sln
```

## Message ids

Every event carries one id from start to finish: `IOutboxEvent.OutboxMessageId` is the
outbox row id, the transport message id (AMQP `message_id`, and MassTransit's `MessageId`)
and the inbox deduplication key. Give each event a new id when you create it, for example
with `Guid.CreateVersion7()`, which also keeps the primary-key index in time order. Writers
and `InboxConsumer` reject `Guid.Empty`, because an unset id would make every later message
look like a duplicate of the first. Adding the same event twice fails the transaction on the
primary key. `IOutboxMessageIdGenerator` and the ULID generators were removed, along with the
writer constructors that took one.

## Register message types

Every event type needs a stable integer id, stored in each row. Register each type once at startup, in every process
that produces or dispatches it, before the first write or dispatch:

```csharp
MessageTypeHelper.Add(1, typeof(ProductAdded));
MessageTypeHelper.Add(2, typeof(ProductRemoved));
```

The library never registers types itself: writing an unregistered type throws. Never reuse or change an id while rows
of it may still exist.

## Guarantees, ordering, tracing and correlation

- **At-least-once, never exactly-once.** A message is published, then its outcome is saved; a crash or a lost reply in between publishes it again. Deduplicate in the consumer with the inbox (the message id is the key).
- **No per-entity ordering.** Batches publish concurrently and retries go to a separate lane, so two events of one aggregate can arrive in either order. Put an aggregate version in the event and let the consumer discard stale ones.
- **Producer clocks.** The id carries the enqueue time, so a producer whose clock runs ahead has its messages claimed later under a backlog, shifts the oldest-pending gauge and the age histogram, and (with partitioning) lands in a later range. Every effect is bounded by `MaxIdClockSkew` (default 1 minute), which writers enforce.
- **Run the dispatcher as its own deployment** when API replicas scale independently: call `AddOutboxProcessorBackgroundService()` only in the dispatcher's host, so scaling the API does not multiply claim queries and broker channels. A commit then cannot wake the dispatcher in-process, so it waits for its poll (`PollInterval`, default 5 s, sub-second allowed) unless you opt in to LISTEN/NOTIFY: `AddOutboxListenNotify(listenDataSource)` in the dispatcher (one held LISTEN connection, reconnected with backoff while the poll carries on) and the same call, or `OutboxOptions.NotifyChannel`, in the producers, whose Npgsql writers (built by `AddNpgsqlOutboxServices`) then send `NOTIFY` inside their transaction (delivered at commit). The EF writers, built by hand, take the channel themselves: the `notifyChannel` argument of `EFCoreOutboxUnitOfWorkProvider` and `OutboxSaveChangesInterceptor` (the interceptor notifies inside the context's transaction, or right after EF's own commit;  experiment E7: p50 2.5 s with the 5 s poll, 4.5 ms with NOTIFY).
- **LISTEN/NOTIFY has costs.** With `NotifyChannel` set, every producer transaction sends a NOTIFY. PostgreSQL takes one cluster-wide lock at the commit of each notifying transaction, so those commits run one at a time; a listening session that stays in a long transaction lets the notification queue grow until notifying commits fail; and LISTEN does not work through PgBouncer in transaction mode (the poll still delivers). Leave it unset when `PollInterval` is fast enough.
- **Tracing.** A message enqueued under a recorded `Activity` stores its W3C traceparent (55 bytes; NULL and free otherwise) and the RabbitMQ publisher forwards it as the `traceparent` header, so the consumer continues the producer's trace. The dispatcher's `outbox.dispatch` span (ActivitySource `Princz.Outbox`) links them.
- **Correlation.** An event implementing `IOutboxCorrelated` stores its `CorrelationId`, sent as the AMQP `correlation-id` (and MassTransit's `CorrelationId`). Use it for a business key that must survive trace sampling; leave it null otherwise.
- **Storage layout.** `SingleTable` (default, one `outbox_messages` table) or `Split` (immutable `outbox_message_records` plus a narrow, mutable `outbox_message_state`, so completions and retries rewrite only the state row) is fixed when the database is created (`outbox.sql` or `outbox-split.sql`, or the `OutboxDbContext` / `OutboxSplitDbContext` migrations); there is no conversion, so a different layout means a new database. Select Split with `AddOutboxStorageLayout(OutboxStorageLayout.Split)` on the Npgsql path; the EF path reads it from the context. SingleTable stays the default: in experiment E12 Split wrote about 22% less WAL at a mixed payload profile, short of the 25% needed to switch, but 32-36% less at 1-4 KiB payloads, where Split is recommended ([results](docs/performance/experiments-2026-11-10-e12.md)). Under Split, raw SQL against `outbox_messages` breaks and EF's `ExecuteDelete` is not supported on the split entity. Optional id-range partitioning (`OutboxPartitioning.EnableSql` on a new database, plus `AddOutboxPartitioning()`) lets retention drop whole partitions. See [docs/storage-layouts.md](docs/storage-layouts.md).

## Synchronization context

The library does not use `ConfigureAwait(false)`. It assumes it runs without a
`SynchronizationContext`, as ASP.NET Core, worker services and console hosts do. Don't block
synchronously (`.Result`, `.Wait()`) on its async APIs under a UI or legacy ASP.NET context.

## Durable processing

Register an `IDbContextFactory<TContext>` for a PostgreSQL context implementing
`IOutboxDbContext`, then call `AddOutboxServices<TContext>()`, configure the serializer
and publisher, and call `AddOutboxProcessorBackgroundService()`. Alternatively,
`AddNpgsqlOutboxServices(dataSource)` registers the direct Npgsql writer and store.
The caller owns a supplied data source. Apply the EF migrations before processing;
`Princz.Outbox/outbox.sql` (SingleTable) and `Princz.Outbox/outbox-split.sql` (Split) are the
idempotent deployment scripts; a test compares them with the migrations. PostgreSQL 14 or later
is required, and the tests run against 17. Bring-your-own contexts call `modelBuilder.AddOutboxEntities(layout)`
(the entity no longer carries `[EntityTypeConfiguration]`), need the corresponding model migration in
their own migration assembly, and run `OutboxSchema.PostCreateSql(layout)` once after it.
`EFCoreOutboxUnitOfWorkProvider` doesn't work with a retrying execution strategy such as
`EnableRetryOnFailure()`: EF rejects the commit because the transaction was opened outside
the strategy. Register a context without one for producing, or use the Npgsql writer.
With the Npgsql writer, enlist business commands on `INpgsqlOutboxUnitOfWork.Connection` and `.Transaction`; that ties
the business code to Npgsql. The EF paths allocate one exact `byte[]` per message, so payloads near or above 85 KB (the
large object heap) belong on the Npgsql writers, which serialize into a pooled buffer.

Both normal registrations use `OutboxDispatcher`. Each batch is one PostgreSQL transaction:
`SELECT … FOR NO KEY UPDATE SKIP LOCKED` takes up to `BatchSize` rows, the batch
publishes them with bounded concurrency while holding that transaction, then saves the
confirmed successes and the failures and commits, in one round trip. No claim is written:
other workers simply skip the locked rows, and rows left unfinished are readable again the
moment the transaction ends. A count check inside the transaction rolls the batch back if any
outcome fails to update its row, so a reported acknowledgement is always durable.

Retries run in their own lane. `AddOutboxProcessorBackgroundService` registers two hosted
services: the fresh drain claims only rows that are not waiting for a retry, in write order
(index `IX_outbox_messages_fresh`; `IX_outbox_message_state_fresh` under Split), and a retry worker
wakes every `RetryPollInterval` (default 1 s) and dispatches the retries whose time has come, earliest
first (`IX_outbox_messages_due` or `IX_outbox_message_state_due`), one batch at a time until a batch comes back short. Both use the
same dispatcher, retry accounting and outage backoff, so a backlog of waiting retries no
longer slows fresh dispatch and a retry burst no longer starves fresh rows (experiment E1:
200k waiting retries cut the single-stream claim to 3.2k msg/s; two lanes kept 22-30k). A
retry is sent up to `RetryPollInterval` after its delay. A replayed dead letter rejoins the
fresh lane.

`RetryIntervals` holds N delays and allows N publish attempts in all, the first one included.
After failed attempt k (k < N) the message waits the k-th delay; when attempt N fails it is
dead-lettered at once, so the last delay is never waited. The default
`[5 s, 30 s, 2 min, 10 min, 30 min]` means 5 attempts with waits of 5 s, 30 s, 2 min and 10 min
(`OutboxOptions.MaxAttempts` = 5); a single entry means one attempt and no retry. The
dispatcher alone applies this rule: it hands the store each failure's delay
(`OutboxRetry.RetryAfter`, null to dead-letter), and the store writes it as given. Custom stores implement `ReadBatchAsync(batchSize, OutboxReadLane, ct)`. The single
`OutboxInitialSchema` migration creates the two partial indexes; databases from earlier
versions must be recreated (see the release notes).

By default (`OutboxCompletion.MarkProcessed`) a published message keeps its row, with
`processed_on_utc` set, until the cleanup service deletes it after `ProcessedRetentionDuration`.
`services.AddOutboxCompletion(OutboxCompletion.DeleteMessage)` deletes the message in the batch's
save instead, with the same count check and in the same commit. In experiment E4 that wrote
35-47% less WAL at 512 B payloads, halved dead tuples and made cleanup almost free, because the
payload is never rewritten. The cost is history: published messages leave no row to audit or
query, and `ProcessedRetentionDuration` has no effect. Under the Split layout,
`OutboxCompletion.DeleteState` deletes only the state row and keeps the immutable record as
history (a record without a state row is processed) until its id time passes
`ProcessedRetentionDuration`. Retries, dead letters and replay are the same in every mode, and
inbox deduplication does not use outbox rows. It works with `AddOutboxServices<T>` and
`AddNpgsqlOutboxServices` in both connection modes; a store you build yourself takes
`Completion = ...`. `DeleteState` with `SingleTable` throws.

The `outbox.oldest_pending_age` gauge reports the age of the oldest message that could be
dispatched now: the oldest fresh one, or the retry due longest. Retries still waiting for their time do
not count, so a growing value means dispatch is stuck or behind, not that retries are waiting.

Because a batch holds a connection while it publishes, each phase has a limit:
`BatchReadTimeout` (connection wait and read), `PublishBatchTimeout`, and a fixed 30-second
save. Size the dispatch pool for `ConcurrentBatches` + 1 connections (the retry lane's), preferably with a separate
`dispatchDataSource`, and keep PostgreSQL's `idle_in_transaction_session_timeout` above
`PublishBatchTimeout` plus the 30-second save. A process crash or lost connection rolls the batch back; anything it had
already published is published again, so consumers must handle duplicates. Delivery is at least
once.

The read transaction stays open while the batch publishes, so it holds back PostgreSQL's xmin
horizon: vacuum cannot remove dead rows newer than the oldest open batch, in any table. With a
stalled broker, up to `ConcurrentBatches` transactions per instance stay open for up to
`PublishBatchTimeout` plus the save each, and every instance adds its own. Alert on the
`outbox.transaction_duration` histogram (from connection open to return) when it nears that
limit, since a longer value means a batch is stuck past its deadlines.

There is no upgrade path from the lease-based dispatcher: let the old workers drain the outbox,
stop them, then drop the `outbox` schema and apply the current migrations. An old worker cannot
run against the new schema.

A publisher reports each message as an `OutboxPublishResult`, and throws only for bugs and
cancellation: `Published`; `Failed` (charged; an optional `RetryAfter` replaces the configured
delay but adds no attempt); `Rejected` (dead-lettered now); `Unavailable` (the broker could not
be reached); `Outage` (broker-wide, never charged); `Interrupted` (another message broke a shared
channel, so the dispatcher republishes this one through `PublishAloneAsync`); `NotSent` (held
back until the deadline); `UnknownType`. An unexpected exception counts as `Failed`. A broker
outage does not spend retries: when no message in a batch succeeds and the failures are
`PublishBatchTimeout` expiries or `Unavailable`, the rows return to the queue and the worker
retries with a growing pause of up to 30 seconds, then resumes on its own. If a batch had a
success, `Unavailable` counts against its message too, while `Outage` never does. Retries are
therefore reserved for messages that fail while the broker is working.

`IOutboxStore` separates persistence from `IOutboxPublisher`. Register a custom store
or publisher before the normal registration helpers. Application-defined stores can
create an owned batch with `OutboxMessageBatch.CopyFrom(...)`. Payload memory remains
valid until batch disposal, after every publisher finishes. Await pooled `ValueTask`
results exactly once. `GetDeadLettersAsync` and `ReplayAsync` support terminal failures;
replay preserves identity/content while resetting retry state.

Npgsql producer units of work signal the worker after successful commit. Periodic
polling recovers missed notifications and externally written rows. The EF interceptor
does not signal from `SavedChanges`: an outer transaction may still be uncommitted.
Prefer `AddPendingMessage(dbContext, message)` for explicit context ownership. The
compatible ambient overload consumes its successful snapshot once. A caller retrying
a rolled-back outer transaction must reconstruct its unit of work and events.

## Inbox transactions

Use `AddInboxServices<TContext>()` for EF or `AddNpgsqlInboxServices(dataSource)` for
direct Npgsql. Deduplication lives entirely in the database transaction; there is no
Redis layer. Derive consumers from the `InboxConsumer<T>(IInboxRepository, ILogger)`
constructor. The durable marker stays uncommitted during processing.
Failure, disposal or connection loss rolls it back so redelivery can retry.

Inbox rows are the deduplication record, so `InboxRetentionDuration` must cover every way a
message can arrive again. `ReplayAsync` can resend any dead letter the producer still stores,
which is `FailedRetentionDuration` (default 30 days). If the consumer's inbox row was already
deleted, the replayed message is processed a second time. Validation rejects an
`InboxRetentionDuration` below `FailedRetentionDuration`, and both now default to 30 days. When
producer and consumer are different services, set the consumer's inbox retention to at least the
producer's failed retention yourself; validation only sees one service's options.

Override `ConsumeMessage(T message, IInboxProcessingSession session, CancellationToken ct)`
for atomic business writes. EF handlers use `session.DbContext`; direct Npgsql handlers
enlist commands in `session.Transaction` on its connection. The consumer saves and
commits the marker and enlisted business writes together. Handlers must not commit or
dispose that transaction/context themselves. Unrelated connections and external effects
require their own idempotency. `AddInboxServices()` (no type argument) shares the scope's
`OutboxDbContext` with the handler, and a failed attempt clears its change tracker; use
`AddInboxServices<TContext>()` for a dedicated context.

The dedup key is the message's outbox id (uuid) plus the consumer's `ConsumerId`, a stable
32-bit hash of its full type name. Renaming or moving a consumer class changes the id, so
messages still inside the inbox retention window would be processed again; two consumers
of one message whose names collide would share markers. Override `ConsumerId` with a fixed
value in either case.

With a retrying EF execution strategy such as `EnableRetryOnFailure()`, `InboxConsumer`
runs the claim, handler and commit as one retriable unit. A transient failure can therefore
run the handler again within one delivery, with its database writes rolled back first, so
external effects need the same idempotency that redelivery already requires. Code calling
`BeginProcessingAsync` directly must do so inside `ExecuteProcessingAsync`.

## Faster dispatch commits

Each batch's outcome commit waits for the disk. For a higher dispatch rate,
give the dispatcher its own data source that does not wait:

```csharp
var dispatch = new NpgsqlDataSourceBuilder(connectionString).UseOutboxDispatchSettings(concurrentBatches: 4, OutboxDispatchConnections.Pooled);
dispatch.ConnectionStringBuilder.Options = "-c synchronous_commit=off";
await using var dispatchDataSource = dispatch.Build();

services.AddNpgsqlOutboxServices(dataSource, dispatchDataSource: dispatchDataSource);
```

`UseOutboxDispatchSettings(concurrentBatches, connections)`, with `Pooled`, keeps one warm connection per lane
(`Minimum Pool Size` = `OutboxOptions.ConcurrentBatches` + 1 for the retry lane, maximum two
more for dead-letter reads, replays and the oldest-pending gauge), sets `No Reset On Close=true`, since the dispatcher leaves no session
state behind, `Enlist=false`, since dispatch never joins a `TransactionScope`, keeps
multiplexing off (the dispatcher prepares statements per connection), sends a keepalive every
30 s to the idle warm connections, and names the sessions `outbox-dispatcher` unless you set
an application name. Pass the
same value as `ConcurrentBatches` and the same `connections` mode as the registration, and use
it only on a data source the dispatcher owns.

Pass `connections: OutboxDispatchConnections.Lanes` (to `AddNpgsqlOutboxServices` or
`AddOutboxServices<T>`) to keep one open connection per lane, `ConcurrentBatches` + 1 of them
(the retry lane keeps one too), each with its statements prepared once (`NpgsqlLaneOutboxStore`). E10 measured no
end-to-end read difference on localhost against the default `Pooled` mode (`NpgsqlPooledOutboxStore`, a pooled connection
per batch on the settings above). Pick `Lanes` when dispatch runs often and can keep its
connections; keep `Pooled` when idle connections are scarce, for example behind a pooler.
With `Lanes`, `UseOutboxDispatchSettings(..., OutboxDispatchConnections.Lanes)` sets
`Minimum Pool Size=0`, since the lanes already are the warm connections, and its keepalive
notices a dead idle lane early.

Saving keeps using `dataSource`, so saved messages stay as durable as your business
transaction. Leave `synchronous_commit` on there. A PostgreSQL crash or failover can forget the
last moments of outcome commits, so messages already published can be published again,
which at-least-once consumers must handle anyway. `ReplayAsync` still waits for the disk.
Passing this parameter when an `IOutboxStore` is already registered throws, because that
store would win. `Options` is a startup parameter that a
connection pooler may reject or drop. Behind one, use a separate database role for dispatch
and run `ALTER ROLE <dispatch role> SET synchronous_commit = off`. See
[the measurements](docs/reviews/2026-11-03-wolverine-performance-options.md).

## Retired options

- The `singleDispatcher` parameter, the `useArrayInsert`/`useBinaryCopy` flags and `AddOutboxCleanupService<T>` were
  removed. Row locks already let several workers dispatch safely (use `ConcurrentBatches`); pick the writer with
  `OutboxWriterMode`.
- `OutboxWriterMode.PublishAfterCommit` and `OutboxWriterMode.Prepared` were removed. Publish-after-commit
  depended on persisted leases; use `OutboxWriterMode.Array` instead. `Prepared` already selected the
  per-message batch writer, now `OutboxWriterMode.Batch` (formerly `Compatibility`).
- `IOutboxDbService`, the legacy unprocessed-message readers and `NpgsqlOutboxUnitOfWorkV2` were removed.
  Write through an `IOutboxUnitOfWorkProvider`; the dispatcher reads through `IOutboxStore`.
- `IOutboxPublisher.PublishIsolatedAsync` was renamed `PublishAloneAsync`; it must hold back every other send of the
  publisher until it finishes (override it if you report `OutboxPublishStatus.Interrupted`).
- `IInboxRepository.TryAddAsync`/`RemoveAsync`,
  `OutboxConstants.OutboxMessageTypeName` and the name-based `MessageTypeHelper` methods and `MessageTypeHelper.GetTypeFromId` (use `TryGetTypeFromId`) were removed.
- `OutboxOptions.LeaseDuration`, `CommittedBatchCapacity` and `MaxCommittedBatchBytes` were removed.
- Custom `IOutboxStore` implementations now implement `ReadBatchAsync` and return an
  `IOutboxReadBatch` whose `SaveAsync` commits on the reading transaction. See
  [the release notes](docs/performance/release-notes.md).

## Event contracts and rolling deploys

During a rolling deploy the old and the new version run side by side, so each one reads rows
and messages the other wrote. Every event contract must stay readable in both directions:

- **No `required` members.** A payload written before the member existed does not carry it.
  System.Text.Json rejects such a payload, so the row fails to deserialize and spends its
  retries. Give a new member a default value instead.
- **MemoryPack members are append-only.** MemoryPack writes members by position, not by
  name. Add new members only at the end, and never remove, reorder or change the type of an
  existing one: an older reader then simply ignores the new trailing members, and a newer
  reader gets defaults for members an older writer did not send. If a member has to go, switch
  the contract to `[MemoryPackable(GenerateType.VersionTolerant)]` with explicit
  `[MemoryPackOrder]` numbers first, in a deploy of its own.

A row whose type id this version does not know (the newer version registered it) cannot be
published by `MassTransitOutboxPublisher`. It is released without spending a retry, because
dead-lettering it during a rolling deploy would lose work another instance can publish.
Each such row is counted in `outbox.unknown_type`, tagged with `outbox.type_id`, and each
type id is logged once per process. The counter rising briefly during a deploy is expected;
alert when it keeps rising, because then no running version knows that type.

## Direct RabbitMQ publishing

For new direct RabbitMQ setups, reference the optional
[MessagePack integration](integrations/Princz.Outbox.MessagePack/README.md) and call
`services.AddRabbitMqOutboxSerializer()`. It defaults to versioned plain MessagePack
(pass `useLz4: true` for LZ4), supports public event classes without attributes, and can decode existing JSON
rows. Pass the resolved `IOutboxSerializer` as `RabbitMqOutboxPublisherOptions.Serializer`
so each stored row gets the matching content type. Explicit JSON and MemoryPack
registrations remain supported; the first serializer registration wins. MemoryPack
requires generated event contracts. Payload formats: MemoryPack, MessagePack (Standard or the .NET-only Native
resolver), and either of them with Zstandard level 3 and a trained dictionary through the optional
[Zstd integration](integrations/Princz.Outbox.Zstd/README.md). See the [codec and incremental-reader measurements](docs/performance/rabbitmq-codecs-streaming-2026-11-05.md), including the large-message allocation fix and compression tradeoffs.

Create `RabbitMqOutboxPublisher` at asynchronous host startup using a caller-owned
`RabbitMQ.Client.IConnection` and `RabbitMqOutboxPublisherOptions`. Register the
result as `IOutboxPublisher` before the normal outbox helpers. A singleton DI factory
returning the created instance lets the container own its asynchronous disposal;
dispose the publisher before the connection.

The adapter shares a fixed set of channels (default four) between concurrent
publishes, with persistent messages, mandatory routing, and broker confirmation
tracking. `PublishParallelism` (default 16), not `ChannelCount`, sets how many
publishes each batch has in flight; with `ConcurrentBatches` above one, the batches add up. 16 is about 2x faster than 4 (confirm p99 0.85 -> 1.21 ms on localhost), but a broker
stall charges a retry only to the messages still in flight in a batch that had a confirmed publish,
so up to 16 messages per stalled batch rather than 4. See [the measurements](docs/performance/experiments-2026-11-08.md#e3-publish-parallelism). Mandatory returns and nacks fail only
their own publish, except that a batch where nothing was confirmed and messages came back returned
(a missing binding) counts as an outage and spends no retries. A closed channel fails everything in flight on it: those messages
are republished one at a time, which can produce duplicates, and only a message that
closes a channel while alone spends a retry. A closed connection, or a missing or
forbidden exchange, counts as an outage and pauses dispatch until it is fixed, even if
earlier messages in the batch were confirmed, so alert on `PublisherOutages`. It sends stored bytes without deserializing and serializing again. The
application owns topology declarations/bindings and supplies a valid routing key.
Broker-closed channels are recreated on the next attempt, so a repaired exchange or
binding can recover through the same publisher instance.

An explicit `ContentType` overrides serializer metadata for every row; leave it unset
for mixed JSON/MessagePack tables. Without it, each row's stored format sets the content type;
a custom format needs `Serializer` to map it, or is sent as `application/octet-stream`.
Every message carries `message-id`, `type` (the type id), `timestamp` (the id's time), and,
when stored, `correlation-id` and a `traceparent` header. `RoutingKeyForType` routes by type id,
resolved once per type. This adapter uses raw bytes rather than
MassTransit's envelope: configure compatible consumers, including raw JSON options
when using MassTransit receivers. Keep the default `MassTransitOutboxPublisher` for
existing normal MassTransit consumers. It pays a deserialize, a MassTransit reserialize and one pipe allocation per
message, where `RabbitMqOutboxPublisher` sends the stored bytes as they are: in the publisher comparison (512 B, batch
100, consumer included) MassTransit measured 2,811 msg/s and 27.5 KB per message against 7,408 msg/s and 3.5 KB
(`benchmarks/Outbox.Comparisons/results/publishers-final`).

## Performance choices and evidence

`AddNpgsqlOutboxServices(dataSource, writerMode)` selects the Npgsql producer, all on the business
transaction: `OutboxWriterMode.Array` (the default: one typed UNNEST insert per unit, pooled value
lists and command), `Batch` (one INSERT per message in one `NpgsqlBatch`, one SQL text with every
value a parameter; the batch, its commands and their typed parameters are pooled per provider,
so a warm commit allocates no parameter object per message) or `Copy` (binary COPY). Select by
workload measurements.

## Payload formats

Five stored payload formats are supported. Sizes are means of 2,000 messages per set relative to System.Text.Json
(Mix: 60% small, 30% medium, 10% large events), from `benchmarks/Outbox.PayloadCodecs/results/sizes.md`; encode and
decode times were not measured:

| Format | Small | Mix |
|---|---:|---:|
| MemoryPack | 46% | 72% |
| MessagePack | 50% | 60% |
| MemoryPack + Zstd level 3, trained dictionary | 26% | 20% |
| MessagePack native resolvers + Zstd3 dictionary | 26% | 18% |
| MessagePack standard resolver + Zstd3 dictionary | 28% | 20% |

The trained dictionary is what makes compression pay off on small messages (without one, Zstd does not shrink them), and
with it no message in the sets crossed PostgreSQL's 2 KB TOAST threshold. Every reader of a compressed row needs the
dictionary it was written with. Select MessagePack's resolver with `MessagePackOutboxResolver` and the dictionary
formats with the [Zstd integration](integrations/Princz.Outbox.Zstd/README.md). See [the size results](docs/performance/experiments-2026-11-10-e12.md#payload-sizes).

The [optional CommandPool integration](integrations/Princz.Outbox.CommandPool/README.md)
uses the real source-pinned NuGet dependency. Build and test the local package with:

```powershell
./scripts/Build-CommandPoolPackage.ps1
dotnet test integrations/Princz.Outbox.CommandPool/tests/Princz.Outbox.CommandPool.Tests.csproj `
  -c Release "-p:CommandPoolFeed=$PWD/artifacts/local-packages"
```

The package output is ignored by Git. The default solution does not require the
private dependency. CommandPool bounds retained prepared connections and releases
readers before publishing. Its current API cannot attach to a caller-owned business
transaction, so producer and inbox writes retain their existing transaction boundary.

Payloads currently use `ArrayPool<byte>` without clearing on return. Reusable managed
owners can fit fixed worker slots; variable-length async batches need explicit memory
ownership. Stack memory cannot back an outstanding async publish. No unmanaged
allocator is introduced into the production payload path. See the
[buffer experiments](benchmarks/Outbox.Buffers/README.md),
[library comparison](docs/reviews/2026-10-31-library-comparison.md), and
[implementation record](docs/reviews/2026-10-31-implementation.md) for measurements,
validation, and the distinction between allocation and retained memory.

