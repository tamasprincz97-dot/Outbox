# Princz.Outbox

New performance work: [selectable writers, optional versioned MessagePack/LZ4, publish-after-commit and bounded overlapping batches](docs/performance/options.md).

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

Both normal registrations use `OutboxDispatcher`: atomic claim-and-read, unique claim
tokens, lease renewal, `PublishBatchTimeout`, bounded publish concurrency, and batched
completion/retry with actual affected counts. Connections and readers are released
before broker I/O. A process crash leaves a recoverable lease. A crash after broker
confirmation but before the completion write can redeliver the message; consumers
must handle that case. Delivery is at least once.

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
PostgreSQL without Redis. Existing Redis overloads add a best-effort completed-message
cache and advisory lock. The durable marker stays uncommitted during processing.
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

Each claim and completion is a commit that waits for the disk. For a higher dispatch rate,
give the dispatcher its own data source that does not wait:

```csharp
var dispatch = new NpgsqlDataSourceBuilder(connectionString);
dispatch.ConnectionStringBuilder.Options = "-c synchronous_commit=off";
await using var dispatchDataSource = dispatch.Build();

services.AddNpgsqlOutboxServices(dataSource, dispatchDataSource: dispatchDataSource);
```

Saving keeps using `dataSource`, so saved messages stay as durable as your business
transaction. Leave `synchronous_commit` on there. A PostgreSQL crash or failover can forget the
last moments of claims and completions, so messages already published can be published again,
which at-least-once consumers must handle anyway. `ReplayAsync` still waits for the disk.
Passing this parameter when an `IOutboxStore` is already registered throws, because that
store would win. `Options` is a startup parameter that a
connection pooler may reject or drop. Behind one, use a separate database role for dispatch
and run `ALTER ROLE <dispatch role> SET synchronous_commit = off`. See
[the measurements](docs/reviews/2026-11-03-wolverine-performance-options.md).

## Single active dispatcher

A dispatcher that claims rows commits on every read. If one active dispatcher per database is
enough, it can read with a plain `SELECT` instead:

```csharp
services.AddNpgsqlOutboxServices(dataSource, singleDispatcher: true);
```

The instance holding a session advisory lock dispatches, and the others read nothing until it
stops, so they act as standbys. It keeps one connection for as long as it holds the lock, and
runs its reads and writes on it, so a holder that loses its session can't complete rows.

- **Failover:** a standby takes over on its next poll once the lock frees. That's immediate when
  a process exits. If a whole host or network fails, PostgreSQL drops an idle session after about
  45 seconds, and it can take many minutes if the server was sending to it, because the operating
  system's retransmission limit applies then. Rows sent but not completed are sent again, which
  at-least-once consumers already have to handle.
- **The holder keeps the lock while it's alive:** an instance that can't reach the broker pauses
  and retries, and standbys that could reach it stay idle until it stops. Monitor for this with a
  health check that restarts the instance.
- **Write failures:** a holder that can read but not write saves the failed outcomes before it
  reads again, so it stops sending rather than repeating a batch.
- **All or none:** every instance must set this. A claiming dispatcher takes no lock, so running
  both, as a rolling deployment does, can send a row twice. A live lease is respected, so rows
  aren't lost and its claim stays intact.
- **Connections:** the holder keeps one connection from the dispatch data source even when the
  outbox is empty, so a pool smaller than 2 is rejected. Size a shared pool for the holder plus your
  business transactions. Dispatch can't go through a transaction-mode pooler, because the lock needs the
  session. Through a session pooler, keepalives only cover the link from server to pooler, so a
  dead application host may hold the lock until the pooler notices.

It combines with `dispatchDataSource`. See
[the measurements](docs/reviews/2026-11-03-serialization-and-read-options.md).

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
publishes are in flight. 64 is about 2x faster for small messages in batches, but a broker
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
can come with a throughput cost, so select using workload measurements. V2 reuses
typed parameter holders without moving connector-specific prepared state to another
connection; returned holders clear payload references.
Prepared V2 is available through explicit `NpgsqlOutboxUnitOfWorkV2` construction;
the provider's current flags select compatibility, UNNEST or COPY.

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

