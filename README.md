# Princz.Outbox

New performance work: [selectable writers, optional versioned MessagePack/LZ4 and bounded overlapping batches](docs/performance/options.md).

[Remaining performance ideas and validation priorities](docs/performance/remaining-ideas.md).

Feature review: [agent handoff, validation and review priorities](docs/reviews/2026-10-31-agent-review-handoff.md).

Transactional outbox/inbox pattern library for .NET. Provides reliable at-least-once message delivery for microservices using PostgreSQL, MassTransit (RabbitMQ), and Redis.

## Projects

- `Princz.Outbox` — the library
- `Princz.Outbox.Test` — integration tests (Testcontainers: PostgreSQL, Redis)
- `Princz.Outbox.Benchmark` — BenchmarkDotNet benchmarks
- `Princz.Outbox.SampleApplication` — sample host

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
primary key. `IOutboxMessageIdGenerator` and the ULID generators are no longer used and are
removed in 2.0.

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
`Princz.Outbox/outbox.sql` contains the idempotent deployment script. Bring-your-own
contexts need the corresponding model migration in their own migration assembly.
`EFCoreOutboxUnitOfWorkProvider` doesn't work with a retrying execution strategy such as
`EnableRetryOnFailure()`: EF rejects the commit because the transaction was opened outside
the strategy. Register a context without one for producing, or use the Npgsql writer.

Both normal registrations use `OutboxDispatcher`. Each batch is one PostgreSQL transaction:
`SELECT … FOR UPDATE SKIP LOCKED` takes up to `OutboxProcessorBatchSize` rows, the batch
publishes them with bounded concurrency while holding that transaction, then saves the
confirmed successes and the failures and commits, in one round trip. No claim is written:
other workers simply skip the locked rows, and rows left unfinished are readable again the
moment the transaction ends. A count check inside the transaction rolls the batch back if any
outcome fails to update its row, so a reported acknowledgement is always durable.

Because a batch holds a connection while it publishes, each phase has a limit:
`BatchReadTimeout` (connection wait and read), `PublishBatchTimeout`, and a fixed 30-second
save. Size the dispatch pool for `ConcurrentBatches` connections, preferably with a separate
`dispatchDataSource`, and keep PostgreSQL's `idle_in_transaction_session_timeout` above
`PublishBatchTimeout`. A process crash or lost connection rolls the batch back; anything it had
already published is published again, so consumers must handle duplicates. Delivery is at least
once.

Upgrading from the lease-based dispatcher: stop every old worker, then apply the migrations and
start new ones. The `DropLegacyLeaseColumns` migration removes the `locked_by` and `leased_until`
columns, so an old worker cannot run against the new schema. Rows an old worker was publishing
when it stopped are dispatched again at once; delivery is at least once.

A broker outage does not spend retries. When no message in a batch succeeds and the
failures are `PublishBatchTimeout` expiries or `OutboxPublisherUnavailableException`,
the rows return to the queue and the worker retries with a growing pause of up to 30
seconds, then resumes on its own. Other exceptions always count against their message,
so custom publishers should throw that exception when the broker is unreachable, and
`OutboxPublishInterruptedException` when a failure may belong to another message.
If a batch had a success, those failures count against their messages too, unless the
exception sets `IndependentOfMessage`. Retries are therefore reserved for messages that fail while the broker is working.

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
PostgreSQL without Redis. The Redis overloads, which add a best-effort completed-message
cache and advisory lock, are obsolete: deduplication lives entirely in the database
transaction, and the layer is removed in 2.0. Derive consumers from the
`InboxConsumer<T>(IInboxRepository, ILogger)` constructor. The durable marker stays uncommitted during processing.
Failure, disposal or connection loss rolls it back so redelivery can retry.

Override `ConsumeMessage(T message, IInboxProcessingSession session, CancellationToken ct)`
for atomic business writes. EF handlers use `session.DbContext`; direct Npgsql handlers
enlist commands in `session.Transaction` on its connection. The consumer saves and
commits the marker and enlisted business writes together. Handlers must not commit or
dispose that transaction/context themselves. The older handler override remains
supported; unrelated connections and external effects require their own idempotency.
Custom inbox repositories must implement `BeginProcessingAsync`; the default fails
explicitly instead of committing a marker before processing.

With a retrying EF execution strategy such as `EnableRetryOnFailure()`, `InboxConsumer`
runs the claim, handler and commit as one retriable unit. A transient failure can therefore
run the handler again within one delivery, with its database writes rolled back first, so
external effects need the same idempotency that redelivery already requires. Code calling
`BeginProcessingAsync` directly must do so inside `ExecuteProcessingAsync`.

## Faster dispatch commits

Each batch's outcome commit waits for the disk. For a higher dispatch rate,
give the dispatcher its own data source that does not wait:

```csharp
var dispatch = new NpgsqlDataSourceBuilder(connectionString);
dispatch.ConnectionStringBuilder.Options = "-c synchronous_commit=off";
await using var dispatchDataSource = dispatch.Build();

services.AddNpgsqlOutboxServices(dataSource, dispatchDataSource: dispatchDataSource);
```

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

- `singleDispatcher: true` and `OutboxWriterMode.PublishAfterCommit` now throw at registration.
  Row locks already let several workers dispatch safely, and publish-after-commit depended on
  persisted leases. Use `OutboxWriterMode.Array` and `ConcurrentBatches` instead.
- `OutboxOptions.LeaseDuration`, `CommittedBatchCapacity` and `MaxCommittedBatchBytes` were removed.
- Custom `IOutboxStore` implementations now implement `ReadBatchAsync` and return an
  `IOutboxReadBatch` whose `SaveAsync` commits on the reading transaction. See
  [the release notes](docs/performance/release-notes.md).

## Direct RabbitMQ publishing

For new direct RabbitMQ setups, reference the optional
[MessagePack integration](integrations/Princz.Outbox.MessagePack/README.md) and call
`services.AddRabbitMqOutboxSerializer()`. It defaults to versioned MessagePack with
LZ4, supports public event classes without attributes, and can decode existing JSON
rows. Pass the resolved `IOutboxSerializer` as `RabbitMqOutboxPublisherOptions.Serializer`
so each stored row gets the matching content type. Explicit JSON and MemoryPack
registrations remain supported; the first serializer registration wins. MemoryPack
requires generated event contracts. See the [codec and incremental-reader measurements](docs/performance/rabbitmq-codecs-streaming-2026-11-05.md), including the large-message allocation fix and compression tradeoffs.

Create `RabbitMqOutboxPublisher` at asynchronous host startup using a caller-owned
`RabbitMQ.Client.IConnection` and `RabbitMqOutboxPublisherOptions`. Register the
result as `IOutboxPublisher` before the normal outbox helpers. A singleton DI factory
returning the created instance lets the container own its asynchronous disposal;
dispose the publisher before the connection.

The adapter shares a fixed set of channels (default four) between concurrent
publishes, with persistent messages, mandatory routing, and broker confirmation
tracking. `OutboxProcessorMaxParalleism` (default 4), not `ChannelCount`, sets how many
publishes each batch has in flight; with `ConcurrentBatches` above one, the batches add up. 64 is about 2x faster for small messages in batches, but a broker
stall after a success charges a retry to everything in flight, so up to 64 messages per stall
rather than 4. See [the measurements](docs/reviews/2026-11-03-wolverine-performance-options.md). Mandatory returns and nacks fail only
their own publish. A closed channel fails everything in flight on it: those messages
are republished one at a time, which can produce duplicates, and only a message that
closes a channel while alone spends a retry. A closed connection, or a missing or
forbidden exchange, counts as an outage and pauses dispatch until it is fixed, even if
earlier messages in the batch were confirmed, so alert on `PublisherOutages`. It sends stored bytes without deserializing and serializing again. The
application owns topology declarations/bindings and supplies a valid routing key.
Broker-closed channels are recreated on the next attempt, so a repaired exchange or
binding can recover through the same publisher instance.

An explicit `ContentType` overrides serializer metadata for every row; leave it unset
for mixed JSON/MessagePack tables. Existing calls without a serializer or override
retain their JSON content type. This adapter uses raw bytes rather than
MassTransit's envelope: configure compatible consumers, including raw JSON options
when using MassTransit receivers. Keep the default `MassTransitOutboxPublisher` for
existing normal MassTransit consumers.

## Performance choices and evidence

The compatibility Npgsql producer remains the default. `useArrayInsert: true` selects
typed-list UNNEST; `useBinaryCopy: true` selects binary COPY. They are mutually
exclusive and keep business/outbox writes on the same transaction. Reduced allocation
can come with a throughput cost, so select using workload measurements. The
compatibility writer prepares its statements, so `OutboxWriterMode.Prepared`, which
measured slower, now selects it. `NpgsqlOutboxUnitOfWorkV2` is obsolete and removed in 2.0.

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

