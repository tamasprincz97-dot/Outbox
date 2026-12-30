# Princz.Outbox

A transactional outbox and inbox for .NET 10 on PostgreSQL. Messages are written in the same transaction as your business data, then published to RabbitMQ, MassTransit, Wolverine, Kafka or NATS JetStream.

- **Delivery:** at least once. A crash between publish and commit sends a message again, so consumers deduplicate with the inbox.
- **Storage:** PostgreSQL 14 or later, through EF Core or plain Npgsql.
- **Dispatch:** row locks (`FOR NO KEY UPDATE SKIP LOCKED`), no leases, any number of workers.
- **Speed:** the defaults target messages of about 4-8 KB. The options, with their measurements and limits, are in [Performance tuning](#performance-tuning).

## Requirements and status

| | |
|---|---|
| Status | Preview (`0.2.0`). Reference the projects or [install from nuget.org](#install). |
| Runtime | .NET 10 only (`net10.0`) |
| Database | PostgreSQL 14 or later. The tests run on PostgreSQL 17. |
| RabbitMQ | RabbitMQ.Client 7.3.1 or later. The AMQP 1.0 publisher needs RabbitMQ 4.0 or later (4.4 for delayed delivery). |
| MassTransit | 8.3.6 up to, not including, 9.0 |
| Wolverine | WolverineFx 6.59.1 up to, not including, 7.0 |
| Kafka | Confluent.Kafka 2.16.0, or Dekaf 1.29.0 (tested on Kafka 4.0 to 4.4) |
| NATS | NATS.Client.JetStream 3.3.2 |

### When not to use it

- Your database is not PostgreSQL.
- You need messages for one entity delivered in order. Batches run concurrently and retries take a separate lane.
- You need scheduled delivery. The only delay is per type, on the AMQP 1.0 publisher with quorum queues on RabbitMQ 4.4.
- You need request and response, or messages that expire. [Headers of your own](docs/guide.md#message-headers) and [an id from outside](docs/guide.md#a-message-id-from-outside) are sent.
- You need Azure Service Bus, Amazon SQS or another broker not listed above.
- You want a service bus: sagas, handler routing, a dead-letter UI. Dead letters are reached through `IOutboxStore.GetDeadLettersAsync` and `ReplayAsync`, or for many at once `CountDeadLettersAsync` and `ReplayManyAsync` ([how](docs/guide.md#sending-many-dead-letters-again)). Liveness and readiness checks come from `Princz.Outbox.Diagnostics.HealthChecks` ([health checks](docs/guide.md#health-checks)).

| Read this | For |
|---|---|
| [Documentation index](docs/README.md) | Every page, including the tutorial and integration recipes |
| [User guide](docs/guide.md) | Every option, guarantee and transport limit |
| [Options and measurements](docs/performance/options.md) | The performance options and the measurements behind them |
| [Release notes](docs/performance/release-notes.md) | Changes and breaking changes; before an upgrade, read [Upgrading from 0.2.0](docs/performance/release-notes.md#upgrading-from-020), and from 0.1.x also [Upgrading from 0.1.1](docs/performance/release-notes.md#upgrading-from-011) |
| [Storage layouts](docs/storage-layouts.md) | `SingleTable` vs `Split`, partitioning |
| [Monitoring](docs/monitoring.md) | Metrics, long transactions, bloat |
| [Samples](samples/README.md) | Four runnable apps with a compose file |

## Contents

- [Requirements and status](#requirements-and-status): [when not to use it](#when-not-to-use-it)
- [How it works](#how-it-works): [one batch, one transaction](#one-batch-one-transaction), [message lifecycle](#message-lifecycle)
- [Packages](#packages)
- [Install](#install)
- [Quick start](#quick-start)
- [Guarantees at a glance](#guarantees-at-a-glance)
- [Production checklist](#production-checklist)
- [Choosing a transport](#choosing-a-transport): [publishers compared](#publishers-compared)
- [Hooking up MassTransit and Wolverine](#hooking-up-masstransit-and-wolverine): [wire formats](#route-1-a-direct-publisher-with-wire-formats), [MassTransit bus](#route-2-publish-through-a-masstransit-bus), [Wolverine bus](#route-3-publish-through-a-wolverine-bus)
- [Consuming with the inbox](#consuming-with-the-inbox)
- [Performance tuning](#performance-tuning): [4-8 KB messages](#what-a-4-8-kb-message-looks-like-to-the-outbox), [completion mode](#completion-mode), [compression](#compression), [waking the dispatcher](#waking-the-dispatcher), [dispatch data source](#dispatch-data-source-no-reset-on-close), [async commits](#async-dispatch-commits), [CommitWithInsert](#commitwithinsert), [ClaimWithSave](#claimwithsave), [parallelism](#publishparallelism-and-concurrentbatches)
- [Payload formats](#payload-formats)
- [Build and test](#build-and-test)

## How it works

```mermaid
%%{init: {"htmlLabels": false, "flowchart": {"htmlLabels": false}}}%%
flowchart TB
    subgraph Producer["Your service"]
        App[Business code] -->|one transaction| DB[(PostgreSQL<br/>business rows + outbox rows)]
    end
    DB -->|claim batch, SKIP LOCKED| D[Outbox dispatcher]
    D -->|save outcomes, commit| DB
    D -->|publish| B{{Broker: RabbitMQ, Kafka or NATS}}
    B --> C[Consumer]
    C -->|inbox marker and handler<br/>writes, one transaction| CDB[(Consumer's PostgreSQL)]

    classDef app fill:#dcfce7,stroke:#16a34a,color:#052e16
    classDef db fill:#dbeafe,stroke:#2563eb,color:#0b1f44
    classDef lib fill:#ede9fe,stroke:#7c3aed,color:#2e1065
    classDef broker fill:#fef3c7,stroke:#d97706,color:#451a03
    class App,C app
    class DB,CDB db
    class D lib
    class B broker
    style Producer fill:none,stroke:#16a34a,stroke-dasharray:4 3,color:#16a34a
```

Green is your code, purple the library, blue PostgreSQL, amber the broker.

1. **Write.** Your code adds messages to a unit of work (or the EF interceptor picks them up). They commit with your business rows, or not at all.
2. **Dispatch.** A background service claims a batch of rows, publishes them while it holds the row locks, then saves every outcome and commits in one round trip. Other workers skip the locked rows.
3. **Consume.** The inbox inserts `(message id, consumer id)` with `ON CONFLICT DO NOTHING` inside the handler's transaction. A duplicate is acknowledged without running the handler.

### One batch, one transaction

```mermaid
sequenceDiagram
    participant W as Dispatcher lane
    participant PG as PostgreSQL
    participant MQ as Broker
    rect rgba(37, 99, 235, 0.12)
        W->>PG: BEGIN, SELECT FOR NO KEY UPDATE SKIP LOCKED
        PG-->>W: up to BatchSize rows (locked)
        rect rgba(217, 119, 6, 0.18)
            par bounded by PublishParallelism
                W->>MQ: publish message
                MQ-->>W: confirm / nack / return
            end
        end
        W->>PG: save successes and failures, COMMIT
    end
    Note over W,PG: A crash before COMMIT rolls back.<br/>The rows are claimed again and republished.
```

The transaction stays open while the batch publishes, so each phase has a timeout (`BatchReadTimeout`, `PublishBatchTimeout`, a 30 s save). See [Durable processing](docs/guide.md#durable-processing).

### Message lifecycle

```mermaid
%%{init: {"htmlLabels": false}}%%
stateDiagram-v2
    [*] --> Pending: committed with business data
    Pending --> Published: broker confirmed
    Pending --> WaitingRetry: failed, attempts left (attempt spent), or deferred (none spent)
    WaitingRetry --> WaitingRetry: failed or deferred again
    WaitingRetry --> Published: retry confirmed
    WaitingRetry --> DeadLetter: last attempt failed, or Rejected
    Pending --> DeadLetter: Rejected
    DeadLetter --> Pending: ReplayAsync
    DeadLetter --> WaitingRetry: ReplayManyAsync
    Published --> [*]: deleted after retention (MarkProcessed, the default), or at once with DeleteMessage
    DeadLetter --> [*]: deleted after FailedRetentionDuration

    classDef pending fill:#dbeafe,stroke:#2563eb,color:#0b1f44
    classDef ok fill:#dcfce7,stroke:#16a34a,color:#052e16
    classDef retry fill:#fef3c7,stroke:#d97706,color:#451a03
    classDef dead fill:#fee2e2,stroke:#dc2626,color:#450a0a
    class Pending pending
    class Published ok
    class WaitingRetry retry
    class DeadLetter dead
```

`RetryIntervals` holds N delays and allows N attempts. The last delay is never waited: the default `[5 s, 30 s, 2 min, 10 min, 30 min]` gives 5 attempts with waits of 5 s, 30 s, 2 min and 10 min, 12 min 35 s in all plus the publish time, and then the message is a dead letter. To wait longer, add an entry. A broker outage normally spends no attempt. There are exceptions on the retry lane and with several instances ([durable processing](docs/guide.md#durable-processing)). Rows that this process cannot send can be deferred for 1 to 15 minutes without spending an attempt ([rows that cannot be sent](docs/monitoring.md#rows-that-cannot-be-sent)). Retries run in their own lane, so a retry backlog does not slow fresh messages.

## Packages

Reference only what the host uses. All packages share one version.

```mermaid
%%{init: {"htmlLabels": false, "flowchart": {"htmlLabels": false}}}%%
flowchart LR
    EF[Persistence.EFCore] --> Npg[Persistence.Npgsql] --> Core
    IW[Inbox.Wolverine] --> EF
    T[Transport.*<br/>RabbitMq, RabbitMqAmqp10,<br/>MassTransit, Wolverine,<br/>Kafka, KafkaDekaf, Nats] --> Core
    MSP[Serialization.MessagePack] --> Core
    Core[Princz.Outbox<br/>dispatcher, options,<br/>inbox processor] --> A[Abstractions<br/>interfaces, ids]
    C[Serialization.MemoryPack<br/>Compression.Zstd] --> A
    H[Diagnostics.HealthChecks] --> Core

    classDef core fill:#ede9fe,stroke:#7c3aed,color:#2e1065
    classDef storage fill:#dbeafe,stroke:#2563eb,color:#0b1f44
    classDef transport fill:#fef3c7,stroke:#d97706,color:#451a03
    classDef codec fill:#ccfbf1,stroke:#0d9488,color:#042f2e
    class Core,A,H core
    class EF,Npg storage
    class T,IW transport
    class MSP,C codec
```

An arrow means "references". Purple is the core, blue storage, amber transports, teal codecs.

| Area | Package | Use it for |
|---|---|---|
| Core | `Princz.Outbox.Abstractions` | Event contracts. An assembly that only declares events needs nothing else. |
| | `Princz.Outbox` | Dispatcher, hosted services, options, telemetry, JSON serializer, `InboxProcessor` |
| Storage | `Princz.Outbox.Persistence.Npgsql` | Npgsql writers and stores, LISTEN/NOTIFY, WAL watcher. The schema scripts are in its folder `sql` |
| | `Princz.Outbox.Persistence.EFCore` | `OutboxDbContext`, migrations, the `SaveChanges` interceptor |
| Transport | `Princz.Outbox.Transport.RabbitMq` | RabbitMQ over AMQP 0.9.1 (start here for RabbitMQ) |
| | `Princz.Outbox.Transport.RabbitMqAmqp10` | RabbitMQ over AMQP 1.0: broker refusal reasons, delayed delivery |
| | `Princz.Outbox.Transport.MassTransit` | Publish through a MassTransit 8 bus; `InboxConsumer<T>` |
| | `Princz.Outbox.Transport.Wolverine` | Publish through Wolverine RabbitMQ endpoints |
| | `Princz.Outbox.Inbox.Wolverine` | The inbox around Wolverine handlers, over EF Core, without a fixed transport |
| | `Princz.Outbox.Transport.Kafka` | Kafka via Confluent.Kafka (librdkafka) |
| | `Princz.Outbox.Transport.KafkaDekaf` | Kafka via Dekaf, a pure C# client (opt-in) |
| | `Princz.Outbox.Transport.Nats` | NATS JetStream |
| Codec | `Serialization.MemoryPack`, `Serialization.MessagePack`, `Compression.Zstd` | Smaller payloads |
| Diagnostics | `Princz.Outbox.Diagnostics.HealthChecks` | Backlog, broker and worker health checks that query nothing ([health checks](docs/guide.md#health-checks)) |

The namespace is the package name, except that `Abstractions` and the core share `Princz.Outbox`.

## Install

The packages are on [nuget.org](https://www.nuget.org/packages?q=Princz.Outbox). Add the ones you need:

```bash
dotnet add package Princz.Outbox.Persistence.Npgsql   # or Princz.Outbox.Persistence.EFCore, which brings it
dotnet add package Princz.Outbox.Transport.RabbitMq
```

With Central Package Management, put the version on the `PackageVersion` entry in `Directory.Packages.props` and
reference the package without a version in the project file. Pin an exact version for repeatable builds; floating
versions are disabled by default. Preview versions need `--prerelease` (or an explicit `--version`).

## Quick start

PostgreSQL with the Npgsql writer and the RabbitMQ publisher. The code goes into the `Program.cs` of a host (`builder` is its application builder) and needs `using Npgsql;`, `using RabbitMQ.Client;`, `using System.Text.Json;` and the `Princz.Outbox` namespaces of the packages you installed.

This page describes the `main` branch. Three calls on it are newer than the 0.2.0 packages: `AddRabbitMqOutboxPublisher`, `NpgsqlOutboxWriter` (every `InsertAsync` below) and `CommitAsync(command, expectedRows, ct)`. To use them, reference the projects. With the 0.2.0 packages, follow the [quick start of 0.2.0](https://github.com/tamasprincz97-dot/Outbox/blob/v0.2.0/README.md#quick-start), which creates the publisher with `RabbitMqOutboxPublisher.CreateAsync`.

**1. Create the schema.** Run `outbox.sql` (or apply the EF migrations). It is in the folder `Princz.Outbox.Persistence.Npgsql` of this repository, and from the version after 0.2.0 also in the package, in the folder `sql`. The dispatching host does not start while its tables are missing. When it cannot reach the database at the start, it starts anyway, checks as soon as the database answers, and logs a critical error if a table is missing.

The script creates only the tables of the outbox. The example in step 4 also needs a table of yours: `CREATE TABLE orders (id bigint PRIMARY KEY);`

If several services share the database, give each its own schema with `AddOutboxSchema`
([guide](docs/guide.md#several-services-in-one-database)).

**2. Declare an event and register its type id.**

```csharp
public sealed record OrderPlaced(Guid OutboxMessageId, long OrderId) : IOutboxEvent;

MessageTypeHelper.Add(1, typeof(OrderPlaced)); // once at startup, in every producer and dispatcher
```

Give every event a new `OutboxMessageId` (`Guid.CreateVersion7()`). That id is the row key, the broker message id and the inbox key. Never reuse a type id while rows of it exist.

**3. Register the outbox.**

```csharp
await using var dataSource = NpgsqlDataSource.Create(connectionString); // must outlive the host: keep it in the scope that runs the host
// Made here, so a missing or malformed address fails at startup instead of repeating as an outage.
var rabbitFactory = new ConnectionFactory { Uri = new Uri(rabbitUri) };
// No default publisher. This one connects on its first publish, so the host also starts while RabbitMQ is down.
builder.Services.AddRabbitMqOutboxPublisher(async (_, ct) =>
{
    var connection = await rabbitFactory.CreateConnectionAsync(ct);
    try
    {
        await using var channel = await connection.CreateChannelAsync(cancellationToken: ct);
        await channel.ExchangeDeclareAsync("orders", ExchangeType.Topic, durable: true, cancellationToken: ct); // your topology
        // Normally the consumer declares its queue. Without any queue the broker returns every message and the row stays pending.
        await channel.QueueDeclareAsync("orders", durable: true, exclusive: false, autoDelete: false, cancellationToken: ct);
        await channel.QueueBindAsync("orders", "orders", "order.placed", cancellationToken: ct);
        return connection; // the publisher owns and disposes it
    }
    catch
    {
        await connection.DisposeAsync(); // the publisher never receives it, so nothing else closes it
        throw;
    }
}, o =>
{
    o.Exchange = "orders";
    o.RoutingKey = "order.placed";
});
builder.Services.AddSystemTextJsonSerializer(new(JsonSerializerDefaults.Web)); // how payloads are stored; no default
builder.Services.AddNpgsqlOutboxServices(dataSource);
builder.Services.AddOutboxProcessorBackgroundService();     // only in the dispatching host
builder.Services.AddOutboxCleanupService();                 // in at least one host per database; several replicas are safe: deletes processed rows, dead letters and inbox rows past retention
```

Retention is opt-in. Without `AddOutboxCleanupService()` in some host, published rows (kept with `processed_on_utc` under the default completion, `MarkProcessed`) and dead letters are never deleted and the table grows. `AddOutboxPartitioning` registers it for you.

A published message is marked processed in the same commit that records its publish (`OutboxCompletion.MarkProcessed`, the default) and kept, with `processed_on_utc` set, until `ProcessedRetentionDuration`. To delete it at once instead, with no history: `builder.Services.AddOutboxCompletion(OutboxCompletion.DeleteMessage);`. See [Completion mode](#completion-mode).

**4. Write messages with your business data.**

```csharp
// outbox: an injected IOutboxUnitOfWorkProvider; orderId: the long id of the new order
await using var unitOfWork = (INpgsqlOutboxUnitOfWork)await outbox.CreateUnitOfWorkAsync(ct);
await using var insert = new NpgsqlCommand("INSERT INTO orders (id) VALUES ($1)", unitOfWork.Connection, unitOfWork.Transaction)
    { Parameters = { new() { Value = orderId } } };
await insert.ExecuteNonQueryAsync(ct);

unitOfWork.AddOutboxMessage(new OrderPlaced(Guid.CreateVersion7(), orderId));
await unitOfWork.CommitAsync(ct); // both or neither
```

When the transaction is opened elsewhere, for example by Dapper repositories or an inbox handler, the registered `NpgsqlOutboxWriter` inserts the events in it with `InsertAsync(connection, transaction, events, ct)`, and you commit; see [Events in your own transaction](docs/guide.md#events-in-your-own-transaction). `InsertAsync(batch, events, ct)` sends the statements of your `NpgsqlBatch` in the insert's round trip. A handler on the Npgsql inbox repository passes its session, `InsertAsync(session, events, ct)` or `InsertAsync(session, batch, events, ct)`, and the session wakes the dispatcher after its commit.

With EF Core, derive your context from `OutboxDbContext` (or implement `IOutboxDbContext` and map the tables with `modelBuilder.AddOutboxEntities(layout)`). Register the writer and attach it to the context, then call `OutboxSaveChangesInterceptor.AddPendingMessage(db, message)` before `SaveChangesAsync`:

```csharp
builder.Services.AddOutboxWriter(o => o.Serializer = new SystemTextJsonOutboxSerializer(new(JsonSerializerDefaults.Web)));
builder.Services.AddDbContextFactory<OrdersDbContext>((sp, options) => options.UseNpgsql(connectionString).UseOutbox(sp));
builder.Services.AddOutboxServices<OrdersDbContext>(); // the store, for the dispatcher and the admin calls
```

If your context takes only its options and keeps no state between uses, register it with `AddPooledDbContextFactory` instead: it reuses contexts, which saves about 42 KB of garbage per save ([conditions](docs/performance/options.md#pooled-ef-producer-context)). Like `AddDbContextFactory`, it also registers `OrdersDbContext` as a scoped service, here leased from the pool ([Orders sample](samples/Orders.Api/Program.cs)). In an inbox handler use `session.DbContext`, not an injected context: only the session's context saves together with the marker.

**Indexes on your own foreign keys.** A context that derives from `OutboxDbContext`, or calls `AddOutboxConventions()`, keeps EF Core's automatic indexes on the foreign keys of your own tables. Up to 0.2.0 the library removed them, so the next migration of such an application creates them. Put them in a migration of their own, after the one for the `metadata` column, and look for double rows of one-to-one relations first: [Indexes on your own foreign keys](docs/guide.md#indexes-on-your-own-foreign-keys).

If an interceptor generates domain events, register it before `UseOutbox`. See the [EF Core save rules](docs/guide.md#ef-core-save-rules). With a retrying execution strategy such as `EnableRetryOnFailure()`, follow [Retrying with EF Core](docs/guide.md#retrying-with-ef-core).
The [samples](samples/README.md) show both paths end to end.

## Guarantees at a glance

| Topic | Behaviour | Your part |
|---|---|---|
| Delivery | At least once. A crash between publish and commit republishes. | Deduplicate with the inbox. |
| Ordering | None per entity. Batches run concurrently, retries use a separate lane. | Put a version in the event. Drop a stale one only when each event carries the full state; an event that says what changed must be applied exactly once. Changes whose order matters need more, such as a sequence number and a wait for the missing one. |
| Tracing | The W3C `traceparent` is stored and forwarded. | Listen to the `Princz.Outbox` activity source. |
| Rolling deploys | Old and new versions read each other's rows if the event contract allows it. With a default MemoryPack contract an older reader fails on a row that has an added member. | No `required` members. Change a MemoryPack contract only as described in [Event contracts and rolling deploys](docs/guide.md#event-contracts-and-rolling-deploys). |
| Unknown types, payload encodings and metadata versions | No retry spent, never dead-lettered while no running version knows the type. When they fill half of a full read that this process makes a second time, deferred for 1 to 15 minutes so the rows behind them are published; fewer are released and come back with each batch. | Alert on `outbox.unknown_type` and `outbox.messages_deferred` if they keep rising ([rows that cannot be sent](docs/monitoring.md#rows-that-cannot-be-sent)). |
| Missing destinations | Charged beside a published message, and on the retry lane once charged, so dead-lettered at the retry limit; otherwise deferred for 1 to 15 minutes when they fill half of a full read, and the batch counts as an outage. | Alert on `outbox.dead_letters` and `outbox.messages_deferred` ([rows that cannot be sent](docs/monitoring.md#rows-that-cannot-be-sent)). |

Details: [Guarantees, ordering, tracing and correlation](docs/guide.md#guarantees-ordering-tracing-and-correlation) and [Event contracts and rolling deploys](docs/guide.md#event-contracts-and-rolling-deploys).

## Production checklist

- **Concurrent saves.** Where your code decides how many business transactions run at the same time (an importer, a worker), allow several times the number that the rate needs: events per second ÷ events per transaction × seconds per transaction. At 3,000 events/s, 5 events and 4.9 ms that is 3. Then measure on your own disk. On one WSL2 disk, 4 and 8 concurrent savers kept the p99 from request to commit under 100 ms in 1 of 5 one-minute runs each, and 16 in 4 of 5 (2026-12-07). With other consumer settings and slower syncs, 16 did it in only 2 of 20 (2026-12-25), so more savers help but are not always enough ([how many saves at once](docs/guide.md#how-many-saves-at-once)).
- **Connections.** Size the dispatch pool for `ConcurrentBatches` + 1 connections (the extra one is the retry lane's), ideally on a separate `dispatchDataSource`.
- **Timeouts.** Keep PostgreSQL's `idle_in_transaction_session_timeout` above `PublishBatchTimeout` (30 s) plus the 30 s save. Otherwise the server ends the batch's transaction and its messages are published again.
- **Hosts that vanish.** When a host or its network disappears without closing its connections, PostgreSQL keeps that session's transaction and row locks until TCP keepalive notices, after more than two hours with the usual Linux defaults. Set `tcp_keepalives_idle = 15`, `tcp_keepalives_interval = 5` and `tcp_keepalives_count = 3` on the server, or with `ALTER ROLE <role> SET ...` for the dispatch, producer and inbox roles: the rows are free again after about 30 s. Behind PgBouncer, set its own `tcp_keepidle`, `tcp_keepintvl` and `tcp_keepcnt` as well.
- **Vacuum.** A batch keeps its transaction open while it publishes, which holds back vacuum in every table. Alert on the `outbox.transaction_duration` histogram when it nears that limit.
- **Autovacuum interval.** The table's vacuum thresholds act only once per `autovacuum_naptime` (60 s by default), which is 180,000 completions at 3,000 messages/s. On a small table (short retention or `DeleteMessage`) with a high rate, try 5 to 15 s; the effect is not measured. With a large retained history it does not make the claim cheaper; the fresh claim's lower id bound skips the dead index entries instead, while the statistics say that at most half the rows are pending ([monitoring](docs/monitoring.md#2-dead-tuples-and-autovacuum)).
- **Retention.** Register `AddOutboxCleanupService()` in at least one host for each database. Several replicas may run it at the same time: they skip each other's rows, and more than one only repeats some queries. Give all of them the same retention settings, because the shortest one wins. This also holds for a database that has only an inbox: old inbox markers are not deleted without it ([inbox transactions](docs/guide.md#inbox-transactions)). At a high rate, size the disk first: [Retention at a high rate](docs/guide.md#retention-at-a-high-rate).
- **WAL size.** Measure the database's WAL rate, including cleanup. For an initial `max_wal_size`, multiply the WAL generated during one `checkpoint_timeout` (5 minutes by default) by about 1.9 at the default `checkpoint_completion_target` of 0.9. This allows for WAL generated while a checkpoint runs. Monitor requested checkpoints and set `min_wal_size` high enough to keep segments available for reuse. E22's counts at 8 KB and 3,000 messages/s imply about 13 GB for JSON or 32 GB for random text with `MarkProcessed` (decimal GB), and about half with `DeleteMessage`. Larger checkpoints can increase WAL replay time after a crash. [PostgreSQL WAL configuration](https://www.postgresql.org/docs/17/wal-configuration.html).
- **PgBouncer in transaction mode.** LISTEN/NOTIFY does not work through it (the poll still delivers), and the WAL watcher needs a direct connection. The library prepares its statements, so `max_prepared_statements` must not be 0, the default before PgBouncer 1.24. Connection-string `Options` such as `synchronous_commit=off` may be dropped: set them with `ALTER ROLE <dispatch role> SET ...` instead.
- **Type ids.** Register every type id in the dispatching host before a producer writes it, and alert on `outbox.unknown_type` if it keeps rising. Rows of a type id the host does not know stay pending, not lost: they are released, or deferred when they fill half of a full read. Once the type is registered they are due again within 15 minutes, and a backlog or an outage can add to that. They are due at once after the `UPDATE` in [rows that cannot be sent](docs/monitoring.md#rows-that-cannot-be-sent).
- **Probes.** `AddHealthChecks().AddOutboxChecks()` gives a liveness check for a stalled worker, a broker-outage check to alert on and a backlog check ([health checks](docs/guide.md#health-checks)).

Details: [Durable processing](docs/guide.md#durable-processing), [Faster dispatch commits](docs/guide.md#faster-dispatch-commits) and [Monitoring](docs/monitoring.md).

## Choosing a transport

```mermaid
%%{init: {"htmlLabels": false, "flowchart": {"htmlLabels": false}}}%%
flowchart LR
    Q{Which broker?}
    Q -->|RabbitMQ| RQ{What do you need?}
    RQ -->|Plain consumers| R[RabbitMq publisher]
    RQ -->|MassTransit or<br/>Wolverine consumers| WF[RabbitMq publisher<br/>with WireFormats]
    RQ -->|To publish through<br/>the bus itself| MT[MassTransit or<br/>Wolverine publisher]
    RQ -->|Refusal reasons or<br/>delayed delivery| R10[RabbitMqAmqp10 publisher]
    Q -->|Kafka| KQ{Native library OK?}
    KQ -->|Yes| K[Kafka publisher, Confluent]
    KQ -->|No| KD[KafkaDekaf publisher]
    Q -->|NATS| N[Nats publisher, JetStream]

    classDef ask fill:#f1f5f9,stroke:#64748b,color:#0f172a
    classDef start fill:#dcfce7,stroke:#16a34a,color:#052e16
    classDef pick fill:#fef3c7,stroke:#d97706,color:#451a03
    class Q,RQ,KQ ask
    class R,WF,K,N start
    class MT,R10,KD pick
```

Green is the usual choice, amber a choice for a specific need.

### Publishers compared

| Publisher | Consumers it reaches | Measured | Pick it when | Know before you pick it |
|---|---|---|---|---|
| `RabbitMq` (AMQP 0.9.1) | Any RabbitMQ client; MassTransit and Wolverine with `WireFormats` | 7,408 msg/s, 3.5 KB per message | You use RabbitMQ. Start here. | You declare exchanges, queues and bindings. Has a batch path (`BatchPublish`). |
| `RabbitMqAmqp10` | Same as above; a 0.9.1 reader sees the same message | About 3.3 KB per message at 512 B for the publisher alone (2026-12-02), against about 0.35 KB for AMQP 0.9.1; throughput not separable | You need the broker's refusal reason (full queue), delayed delivery or stream filtering | RabbitMQ 4.0 or later (4.4 for delays). Opens its own connection. No batch path. |
| `MassTransit` | MassTransit consumers | 2,811 msg/s, 27.5 KB per message | The dispatcher already hosts a MassTransit bus and you want its topology and conventions | Deserializes and reserializes each row. One failure on the bus's shared channel is charged to every message in flight. |
| `Wolverine` | Wolverine handlers | Not measured | The dispatcher already hosts Wolverine and you want its endpoint routing | Endpoints must `SendInline()`, with confirms and `UseSyncRetryBlock`. Without `mandatory`, an unroutable message is confirmed. |
| `Kafka` (Confluent) | Any Kafka client; MassTransit riders and Wolverine with `WireFormats` | See [the comparisons](docs/performance/options.md#kafka-and-nats-jetstream-publishers) | You use Kafka. Start here. | Needs librdkafka (native). `acks=all` and idempotence on. No order across partitions. |
| `KafkaDekaf` | Same records as Confluent | Allocation only, 13% to 14% less at 512 B | A native library is not allowed | Opt-in and new. Tested on Kafka 4.0 to 4.4. Messages up to 1 MiB. |
| `Nats` | JetStream consumers; Wolverine with `WireFormats` | See [the comparisons](docs/performance/options.md#kafka-and-nats-jetstream-publishers) | You use NATS JetStream | Waits for each PubAck. `Nats-Msg-Id` deduplicates inside the stream's window. A wildcard stream acknowledges a mistyped subject. |

Throughput is from the publisher comparison ([results](benchmarks/Outbox.Comparisons/results/publishers-final)): 512 B messages, batch 100, consumer included, one workstation. Every publisher reports one outcome per message, so the retry and dead-letter rules are the same for all of them.

See [Direct RabbitMQ publishing](docs/guide.md#direct-rabbitmq-publishing), [Publishing over AMQP 1.0](docs/guide.md#publishing-over-amqp-10) and [Direct Kafka and NATS JetStream publishing](docs/guide.md#direct-kafka-and-nats-jetstream-publishing).

## Hooking up MassTransit and Wolverine

There are three routes. They differ in who builds the message the consumer reads.

```mermaid
%%{init: {"htmlLabels": false, "flowchart": {"htmlLabels": false}}}%%
flowchart LR
    Rows[(Outbox rows,<br/>stored JSON)]
    %% Declared in reverse: the layout stacks the last subgraph on top.
    subgraph Route3["Route 3: Wolverine bus"]
        P3[WolverineOutboxPublisher] -->|Wolverine endpoint| C3[Wolverine handler]
    end
    subgraph Route2["Route 2: MassTransit bus"]
        P2[MassTransitOutboxPublisher] -->|IBus.Publish| C2[MassTransit consumer]
    end
    subgraph Route1["Route 1: wire formats"]
        P1[RabbitMq publisher<br/>with WireFormats] -->|stored bytes,<br/>reshaped per type| C1[MassTransit consumer<br/>or Wolverine handler]
    end
    Rows --> P1
    Rows --> P2
    Rows --> P3

    classDef db fill:#dbeafe,stroke:#2563eb,color:#0b1f44
    classDef fast fill:#dcfce7,stroke:#16a34a,color:#052e16
    classDef bus fill:#fef3c7,stroke:#d97706,color:#451a03
    classDef consumer fill:#ede9fe,stroke:#7c3aed,color:#2e1065
    class Rows db
    class P1 fast
    class P2,P3 bus
    class C1,C2,C3 consumer
    style Route1 fill:none,stroke:#16a34a,stroke-dasharray:4 3,color:#16a34a
    style Route2 fill:none,stroke:#d97706,stroke-dasharray:4 3,color:#d97706
    style Route3 fill:none,stroke:#d97706,stroke-dasharray:4 3,color:#d97706
```

| | Route 1: wire formats | Route 2: MassTransit bus | Route 3: Wolverine bus |
|---|---|---|---|
| Dispatcher needs | RabbitMQ.Client only | A MassTransit bus | A Wolverine host |
| Per message | Sends the stored bytes | Deserialize, reserialize | Sends the stored JSON |
| Who routes | You name the queue or exchange per type | MassTransit's publish topology | Wolverine's endpoint routing |
| Unroutable message | `Failed`, retried, then dead-lettered | On RabbitMQ `Failed`, retried, then dead-lettered; on other transports `Published` silently | Confirmed unless the endpoint sets `mandatory`; a missing exchange is a missing destination |
| One dispatcher, both frameworks | Yes | No | No |

Route 1 is the default. Take route 2 or 3 when the dispatcher already runs that bus and you want its routing.

[Choosing how to publish to MassTransit consumers](docs/guide.md#choosing-how-to-publish-to-masstransit-consumers) compares routes 1 and 2 with the allocation measured on 2026-11-27 and says when each fits.

A service that already runs MassTransit's own outbox and inbox can move over step by step, and back: [Switching from MassTransit's outbox](docs/switch-from-masstransit.md).

Every route needs a registered serializer, for example `AddSystemTextJsonSerializer(new(JsonSerializerDefaults.Web))` as in the quick start; the examples below leave it out. For routes 1 and 3 store the consumed types as plain JSON without a string enum converter, because the consumer reads the stored JSON as it is. Route 2 reads each row with that serializer and MassTransit writes it again, so any stored format works. The examples use these events:

```csharp
public sealed record OrderPlaced(Guid OutboxMessageId, long OrderId) : IOutboxEvent;
public sealed record ShipmentRequested(Guid OutboxMessageId, long OrderId) : IOutboxEvent;
```

### Route 1: a direct publisher with wire formats

**Dispatcher.** One `OutboxWireFormats` instance, registered and passed to the publisher:

```csharp
var formats = new OutboxWireFormats()
    .MassTransit<OrderPlaced>(m => m.SendToQueue("order-placed"))      // MassTransit envelope, to the consumer's queue
    .Wolverine<ShipmentRequested>(w => w.SendToQueue("shipments"));    // stored JSON, Wolverine's type name
builder.Services.AddOutboxWireFormats(formats); // checks each type's serializer at start-up

// CreateAsync needs an open IConnection that you own, so the broker must be up when the host starts. To start without the
// broker, use AddRabbitMqOutboxPublisher as in the quick start and set o.WireFormats = formats.
var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions
{
    Exchange = "events",
    RoutingKey = "events",
    WireFormats = formats, // the same instance, or the start-up check fails
});
builder.Services.AddSingleton<IOutboxPublisher>(_ => publisher);
builder.Services.AddNpgsqlOutboxServices(dataSource);
builder.Services.AddOutboxProcessorBackgroundService();
```

Types without a format go to `Exchange` as before. Once `WireFormats` is set, register every type id in the dispatcher, including the types without a format. `m.Publish()` sends to MassTransit's type exchange instead of a queue, and `w.MassTransitInterop()` or `w.RawJson()` match a Wolverine listener in those modes.

**MassTransit consumer**, deduplicated by the inbox:

```csharp
using System.Net.Sockets;
using Npgsql;

builder.Services.AddNpgsqlInboxServices(dataSource);
builder.Services.AddMassTransit(x =>
{
    x.AddConsumer<OrderPlacedConsumer>();
    x.UsingRabbitMq((context, cfg) =>
        cfg.ReceiveEndpoint("order-placed", e =>
        {
            // Allow up to 30 retries during a database restart, with two seconds between attempts.
            e.UseMessageRetry(r =>
            {
                r.Interval(30, TimeSpan.FromSeconds(2));
                r.Handle<Exception>(DatabaseAway);
            });
            e.ConfigureConsumer<OrderPlacedConsumer>(context);
        }));
});

// The database is away: a socket or IO failure of its connection, or the server shutting down or starting (57P01 to
// 57P03). The walk down InnerException finds it inside EF Core's RetryLimitExceededException and DbUpdateException.
static bool DatabaseAway(Exception? exception) =>
    exception is NpgsqlException { InnerException: SocketException or IOException }
        or PostgresException { SqlState: "57P01" or "57P02" or "57P03" }
    || exception?.InnerException is { } inner && DatabaseAway(inner);

public sealed class OrderPlacedConsumer(IInboxRepository inbox, ILogger<InboxConsumer<OrderPlaced>> logger)
    : InboxConsumer<OrderPlaced>(inbox, logger)
{
    protected override int ConsumerId => 0x42_494C4C; // fixed, so a rename keeps the dedup key

    protected override async Task ConsumeMessage(OrderPlaced message, IInboxProcessingSession session, CancellationToken ct)
    {
        var transaction = (NpgsqlTransaction)session.Transaction; // write here; the inbox commits
        await using var insert = new NpgsqlCommand("INSERT INTO invoices (order_id) VALUES ($1)", transaction.Connection, transaction)
            { Parameters = { new() { Value = message.OrderId } } };
        await insert.ExecuteNonQueryAsync(ct);
    }
}
```

Use the policy on MassTransit endpoints that depend on PostgreSQL. With the default error pipeline, an unhandled database failure sends the delivery to the `_error` queue. [A database restart on a MassTransit endpoint](docs/guide.md#a-database-restart-on-a-masstransit-endpoint).

**Wolverine listener** for the `shipments` queue:

```csharp
builder.Host.UseWolverine(opts =>
{
    opts.UseRabbitMq(new Uri(rabbitUri));
    opts.ListenToRabbitQueue("shipments");
    // Without a rule, every message that arrives while the database is away goes to the dead letter queue.
    // OrInner looks one level down: a failed query wraps the error once, a failed save twice (in DbUpdateException).
    opts.OnException<NpgsqlException>(e => e.IsTransient).OrInner<NpgsqlException>(e => e.IsTransient)
        .OrInner<DbUpdateException>(e => e.InnerException is NpgsqlException { IsTransient: true })
        .PauseThenRequeue(TimeSpan.FromSeconds(3));
});
```

This needs `using Microsoft.EntityFrameworkCore;`, `using Npgsql;` and `using Wolverine.ErrorHandling;`. Without the rule, 20 of 20 messages that arrived while the database was away for 12 s went to the dead letter queue; with it all 20 were handled after the database came back (WolverineFx.RabbitMQ 6.59.1). Do not call `AutoPurgeOnStartup()` in a host that sends outbox events: at its start it can delete messages that wait in the queues, and the outbox already counts them as published.

With EF Core, `opts.UseHandlerInbox<TContext>()` from `Princz.Outbox.Inbox.Wolverine` puts the inbox around every Wolverine handler; see [Wolverine handlers](docs/guide.md#wolverine-handlers) for the settings it needs. Without EF Core, a handler deduplicates with `InboxProcessor.ProcessAsync(inbox, message.OutboxMessageId, consumerId, handler, state, logger, ct)`; see [Consumers on other transports](docs/guide.md#consumers-on-other-transports).

The same formats work on the AMQP 1.0 and Kafka publishers, and the Wolverine ones on NATS ([wire formats on Kafka and NATS](docs/guide.md#wire-formats-on-kafka-and-nats)).

### Route 2: publish through a MassTransit bus

```csharp
builder.Services.AddMassTransit(x => x.UsingRabbitMq((context, cfg) =>
{
    cfg.Host(rabbitUri);
    cfg.Publish<IOutboxEvent>(p => p.Exclude = true);
    cfg.Publish<IOutboxCorrelated>(p => p.Exclude = true);
}));
builder.Services.AddMassTransitOutboxPublisher(); // each row: deserialize, then IBus.Publish with the row id as MessageId
builder.Services.AddNpgsqlOutboxServices(dataSource);
builder.Services.AddOutboxProcessorBackgroundService();
```

Exclude the Outbox marker interfaces to keep MassTransit from declaring shared exchanges for them and binding every event type to those exchanges.

`Princz.Outbox.Transport.MassTransit` supports MassTransit 8 only, because version 9 needs a paid licence. Route 1 references no MassTransit package and writes the envelope itself, so it should also reach version 9 consumers. That is not tested.

Consumers are ordinary MassTransit consumers; derive from `InboxConsumer<T>` as above to deduplicate. A consumer must be bound before the first publish, or MassTransit drops the message and the outbox still records `Published`.

### Route 3: publish through a Wolverine bus

```csharp
builder.Services.AddWolverineOutboxPublisher(o =>
{
    o.EndpointForType[typeof(ShipmentRequested)] = "shipments"; // endpoint name or URI
    o.DefaultEndpoint = "events";                              // types without a mapping
});
builder.Host.UseWolverine(opts =>
{
    opts.Durability.UseSyncRetryBlock = true;                  // required
    var rabbit = opts.UseRabbitMq(new Uri(rabbitUri));
    rabbit.ConfigureChannelCreation(channel =>                 // confirms are required
    {
        channel.PublisherConfirmationsEnabled = true;
        channel.PublisherConfirmationTrackingEnabled = true;
    });
    opts.PublishMessage<ShipmentRequested>().ToRabbitQueue("shipments").SendInline(); // inline is required
    opts.PublishMessage<OrderPlaced>().ToRabbitQueue("events").SendInline();
});
```

The publisher makes every message on these endpoints persistent, also those that your application sends there itself, so a classic queue keeps them when the broker restarts.

**Add no sending failure rule that can match a send of the outbox** (`opts.SendingFailure` or `ConfigureSending`). The outbox counts every send with a failed attempt as failed, also when Wolverine delivered it on a later try, and then sends the event again. The host warns at the start ([details](docs/guide.md#publishing-through-a-wolverine-bus)).

The host checks every route after Wolverine starts and holds sends until the checks pass. Do not use `ServerlessWithOutbox`: it forces durable endpoints, which fail the inline check. See [Publishing through a Wolverine bus](docs/guide.md#publishing-through-a-wolverine-bus).

The full rules for the consuming side (interface consumers, raw JSON, enum encoding, deploy order) are in [MassTransit and Wolverine consumers](docs/guide.md#masstransit-and-wolverine-consumers).

## Consuming with the inbox

```mermaid
sequenceDiagram
    participant MQ as Broker
    participant H as Your consumer
    participant IP as InboxProcessor
    participant PG as PostgreSQL
    MQ->>H: delivery with message id
    H->>IP: ProcessAsync
    IP->>PG: BEGIN, INSERT marker<br/>ON CONFLICT DO NOTHING
    alt new message
        rect rgba(22, 163, 74, 0.15)
            IP->>H: run handler
            H->>PG: writes on session.Transaction
            IP->>PG: COMMIT marker and writes
        end
    else duplicate
        IP-->>H: handler skipped
    end
    H->>MQ: ack
```

With MassTransit, derive from `InboxConsumer<T>`. With any other client, call `InboxProcessor.ProcessAsync`. A handler can also publish events of its own, which commit with the marker and its changes ([example](docs/guide.md#change-data-and-publish-an-event-in-an-ef-core-handler)). It must not catch an SQL error and carry on: the delivery then fails ([why, and what to do instead](docs/guide.md#an-sql-error-in-an-inbox-handler)). Keep `InboxRetentionDuration` (32 days by default) longer than the producer's `FailedRetentionDuration` (30 days), by at least the longest outage, retry and queue time: the marker is written before the message is dead-lettered, so with equal values a dead letter replayed on its last day can be processed twice. Full example: [Consumers on other transports](docs/guide.md#consumers-on-other-transports).

## Performance tuning

The defaults target messages of about 4-8 KB: a domain event that a MassTransit consumer reads inside its envelope. Every option below is measured against those defaults, by message size where the data exists. Most numbers come from one host per experiment (a Windows workstation, a quiet 2 vCPU Linux KVM, a shared cloud VM), so read them as leads, not guarantees, and measure on your own host before changing a default. "Not measured" means no run exists. The sources are in [docs/performance](docs/performance/options.md).

| Option | Default | Change it when |
|---|---|---|
| [Completion mode](#completion-mode) | `MarkProcessed` | Messages are small (under about 4 KB of JSON) and you need no history: `DeleteMessage` |
| [Compression](#compression) | none in the app; PostgreSQL's lz4 above about 2 KB since 0.2.0 (pglz in 0.1.x databases that are not upgraded, or on a server without lz4) | Repetitive text bodies over RabbitMQ: MessagePack LZ4. Stable schemas where bytes matter: Zstd with a dictionary |
| [Waking the dispatcher](#waking-the-dispatcher) | in-process signal, plus a 5 s poll | The dispatcher runs in its own process: `AddOutboxListenNotify`, or the WAL watcher |
| [Dispatch data source](#dispatch-data-source-no-reset-on-close) | the shared data source | Batches are small and the database is close: a separate source with `UseOutboxDispatchSettings` (No Reset On Close, a warm pool) saved 0.05-0.10 ms per one-message read without added network delay. No end-to-end gain is established |
| [Async dispatch commits](#async-dispatch-commits) | off | Consumers are idempotent and dispatch commits are the bottleneck |
| [`CommitWithInsert`](#commitwithinsert) | off | Single-message saves over a network, with idempotent retries |
| [`UseCommitWithInsert()`](#ef-core-usecommitwithinsert) (EF Core) | off | Insert-only `SaveChanges` without a transaction, with idempotent retries |
| [Pooled EF contexts](docs/performance/options.md#pooled-ef-inbox-context) (`AddPooledDbContextFactory`) | off | Your context takes only its options and keeps no state between uses: about 42 KB less garbage per save, and 42-45 KB less per consumed message without groups |
| [`ClaimWithSave`](#claimwithsave) | off | A backlog drains against a database 1.5 ms or more away |
| [`PublishParallelism` and `ConcurrentBatches`](#publishparallelism-and-concurrentbatches) | 16 and 1 | The broker's confirm latency or a backlog is the limit, and consumers tolerate more duplicates |

### End-to-end benchmark timing

The benchmark measures latency from the producer's observed PostgreSQL commit to the first entry into the inbox business handler. The run also checks that the business effect commits and the delivery settles. Publisher confirmation and consumer delivery can overlap.

```mermaid
sequenceDiagram
    participant P as Producer
    participant DB as PostgreSQL
    participant D as Outbox dispatcher
    participant B as Broker
    participant I as Inbox consumer
    P->>DB: Commit business write and outbox row
    DB-->>P: Commit observed (start)
    D->>DB: Claim committed outbox rows
    D->>B: Publish
    par Publisher confirmation
        B-->>D: Confirm publish
    and Consumer delivery
        B-->>I: Deliver
        I->>DB: Claim inbox marker
        Note over I: First business handler entry (stop)
        I->>DB: Commit inbox marker and business write
        I->>B: Settle delivery
    end
```

Measure dispatcher and inbox batching together at a fixed offered rate. The [benchmark guide](benchmarks/Outbox.EndToEnd/README.md) shows how to compare entry latency, backlog growth, and durable delivery under the same settings. The [benchmark diagrams](docs/performance/e2e-batching-diagrams-2026-12-04.md) show the 8 KiB ranking, the RabbitMQ batching and publisher comparisons, and Kafka offset settlement.

### What limits end-to-end throughput

Measured on 2026-12-04 on a Windows workstation with every service in Docker, so read it as a screen: RabbitMQ, 8 KiB JSON, messages per second that reach the inbox handler. The workload is a burst: the producers commit every message as fast as they can, 100 events per producer transaction, and the rate is how fast the pipeline drains that backlog. One inbox worker pays one durable commit per message. Processing up to 16 deliveries in one inbox transaction (`InboxProcessor.ProcessBatchAsync`) is the largest single gain, and `ConcurrentBatches` 4 helps only once the inbox uses such groups.

```mermaid
xychart-beta
    title "Burst, 100 events per producer transaction, RabbitMQ, 8 KiB: messages per second into the inbox handler"
    x-axis ["1 worker", "8 workers", "16 workers", "8 workers, groups of 16"]
    y-axis "messages per second" 0 --> 8000
    bar [531, 2671, 3970, 7554]
```

The chart's runs use `ConcurrentBatches` 4 and 8,000 messages. The table's burst runs use 60,000 messages.

| 8 workers, 8 KiB, burst | `ConcurrentBatches` 1 | `ConcurrentBatches` 4 |
|---|---:|---:|
| One delivery per inbox transaction | 2,723 msg/s | 2,754 msg/s |
| Up to 16 deliveries per inbox transaction | 4,023 msg/s | 6,459 msg/s |

Latency comes from separate paced runs of the same four table settings on 2026-12-04, at 1,500 msg/s offered, a rate every setting held. There, p99 from commit to handler was 25-41 ms, except 349 ms with `ConcurrentBatches` 4 and no groups. In the one paced measurement the results document breaks down (16.3 / 22.5 / 24.7 ms at p50 / p95 / p99 from commit to handler), 75-80% of the time passed before the broker received the message. All brokers, the EF Core inbox, Kafka offsets and partitions, and the open questions are in [the results of 2026-12-04](docs/performance/e2e-matrix-results-2026-12-04.md). The 100-event producer transaction is recorded in [the local results](docs/performance/e2e-local-results-and-decisions-2026-12-04.md).

### What a 4-8 KB message looks like to the outbox

The outbox stores the bare message, not the MassTransit envelope: `MassTransitOutboxPublisher` publishes the row through the bus, and a wire format (`.MassTransit<T>()`) writes the envelope around the stored JSON at send time. Measured on 2026-12-03 with MassTransit 8.5.12's System.Text.Json serializer and an `OrderSubmitted` record with order lines:

| Domain message, bare JSON | MassTransit envelope on the wire | Stored by PostgreSQL (pglz) |
|---:|---:|---|
| 844 B | 2,164 B | 848 B, in the row |
| 2,549 B | 4,859 B | 1,618 B, in the row (compressed) |
| 4,806 B | 8,437 B | 2,757 B, out of line (TOAST) |
| 9,360 B | 15,631 B | 4,973 B, out of line (TOAST) |

These sizes were measured with pglz. Since 0.2.0 the column uses lz4, which stores envelopes within a few percent of pglz ([by payload shape](docs/performance/options.md#payload-column-compression)). The table was not measured again.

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

For a message kept in the row, a mark rewrites the whole row, payload included, so deleting wins. For a message stored out of line, a mark rewrites only the small row and the payload is not copied, while a delete must also delete its TOAST chunks, so marking wins. With realistic envelope-sized JSON the crossover is around 4.5 KB of bare JSON (see the table above). `DeleteInline` follows that rule per row, but there is only one lead from a Windows host, no measurement.

Drawbacks: `MarkProcessed` keeps rows for 7 days, so the table is larger and the cleanup service must run, or the table grows without bound; it writes more WAL for rows kept in the row. `DeleteMessage` keeps no history. `DeleteInline`'s 2,000-byte limit approximates "stored in the row" under the default TOAST settings.

In E22, the purge after a checkpoint recorded full-page images that included the payload. Over a message's whole life, E22 counted these bytes of WAL for 8 KB messages (SingleTable, PostgreSQL 17, [script](benchmarks/Experiments/e22-row-life/run.sh)):

| 8 KB payload | `MarkProcessed`, purged later | `DeleteMessage` |
|---|---:|---:|
| JSON order lines | 7,495 B | **3,870** B |
| Random text | 18,725 B | **9,728** B |

E4 (Windows) saw almost none of this, 4% less WAL with delete at 8 KiB, because it purged seconds after the insert. Weigh it against the faster completion of marking. Disk and WAL at a high rate: [Retention at a high rate](docs/guide.md#retention-at-a-high-rate).

```csharp
// Default: no call needed. Run cleanup in at least one host, or published rows are never deleted.
builder.Services.AddOutboxCleanupService();
builder.Services.Configure<OutboxOptions>(o => o.ProcessedRetentionDuration = TimeSpan.FromDays(1)); // default 7 days

// Small messages, no history needed:
builder.Services.AddOutboxCompletion(OutboxCompletion.DeleteMessage);
// Mixed sizes: delete small rows, mark large ones (measure first):
builder.Services.AddOutboxCompletion(OutboxCompletion.DeleteInline);
```

`AddOutboxCompletion` can be called before or after the outbox registration, and the first call wins. A store you build yourself takes `new NpgsqlPooledOutboxStore(source) { Completion = OutboxCompletion.DeleteMessage }`.

### Compression

Nothing is compressed in the application by default. PostgreSQL compresses a stored payload with lz4 once the row passes about 2 KB, which nearly halves JSON (1.90x at 16 KB, E14). Databases from 0.1.x that are not upgraded, and servers without lz4, use pglz (2.06x). Two opt-in layers compress before the insert, so they shrink the row, the WAL and the bytes sent to the broker.

| Payload | MessagePack LZ4, repetitive text | MessagePack LZ4, random data | Zstd with a trained dictionary (stored size) |
|---|---|---|---|
| 512 B | 580 → 87 B; encode 3.3 µs against 1.0 µs | 580 → 596 B (larger); encode 7.0 µs against 0.7 µs | 69-75 B against 94-134 B plain, 26-28% of the JSON |
| 1-4 KB | not measured | not measured | 350-377 B against 1,216 B plain, 17-18% of the JSON |
| 8 KB | 8,260 → 125 B; **1.33x** end to end (5,309 against 4,003 msg/s) | **0.76x** (2,438 against 3,207 msg/s); a second run overlapped | 953-1,051 B against 3,576 B plain, 17-19% of the JSON |
| 128 KB | encode 146-160 µs, no allocation | no gain | not measured |

LZ4 pays off only for compressible bodies: on random or already compressed data it costs CPU and makes the message slightly larger. A JSON event sits between the two columns, and that middle is not measured. LZ4 is applied from `lz4MinBytes` (1,024 by default; the threshold was never swept). Zstd's gains come from the dictionary: without one it does not shrink small messages, and every producer, dispatcher and consumer must have each dictionary that rows were written with (an unknown dictionary id throws). Its CPU cost is not measured. Rows keep their own `content_encoding`, so switching either on or off later leaves old rows readable.

A direct RabbitMQ consumer must understand the `x-msgpack-lz4blockarray` or `x-zstd-dictionary` content encoding. Through `MassTransitOutboxPublisher` the dispatcher decodes the row and the bus sends its usual envelope, so consumers need nothing. A wire format (`.MassTransit<T>()`) needs JSON rows, so it cannot use either.

On the PostgreSQL side, the payload column uses `lz4` in databases created or upgraded with the current migrations or scripts (on a server without lz4 it keeps the default, pglz). Against pglz, lz4 stores structured JSON between 16% smaller and 3% larger, and long prose or series of numbers up to about 23% larger, but compresses it much faster: for 8 KB JSON one insert statement took 32.0 instead of 84.6 µs per row. Only rows written afterwards change, and rows below about 2 KB are not compressed at all. See [payload column compression](docs/performance/options.md#payload-column-compression). `SET STORAGE EXTERNAL` (no server compression) cut the dispatch WAL of 3 KB JSON under `MarkProcessed` from 3,555 to 418 B per message, but doubled the table and the insert WAL. It helps only rows whose compressed size is 2-4 KB; larger rows are out of line already.

```csharp
// MessagePack with LZ4 for bodies from 1 KB (Princz.Outbox.Serialization.MessagePack)
builder.Services.AddMessagePackOutboxSerializer(useLz4: true, lz4MinBytes: 1024);

// Or, instead of the call above (a second serializer registration throws):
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

A dispatcher in the same process as the producers is signalled at commit. When your code sends the commit of an `NpgsqlOutboxWriter` insert, call `NotifyCommitted()` after it, or the message waits for the poll. A dispatcher in its own process learns of new rows in one of three ways, and the poll always runs as the safety net.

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

The ambiguous outcome window begins when the insert and commit are sent together. In `OneTrip_ConnectionLostDuringBlockedInsert_CallerFailsButTheRowCommits`, the proxy cuts the connection while the insert waits for a table lock. `CommitAsync` throws and the row commits after the lock is released. Retrying the whole operation can duplicate a business write and an event if each attempt uses a new event ID. [Retrying with the Npgsql writer](docs/guide.md#retrying-with-the-npgsql-writer) gives a tested loop: a unique business key inserted with `ON CONFLICT DO NOTHING`, or the transaction status, asked again while it is still in progress. The Copy writer is rejected at start-up, and the EF Core writer ignores the option. With the option, business SQL must run on `INpgsqlOutboxUnitOfWork.Connection` and `.Transaction` before `CommitAsync(ct)`.

It is not the default because it changes what a lost connection means for every caller's retries, and it would make the Copy writer fail at start-up with default options.

```csharp
builder.Services.AddNpgsqlOutboxServices(dataSource, writerMode: OutboxWriterMode.Array); // or Batch, not Copy
builder.Services.Configure<OutboxOptions>(o => o.CommitWithInsert = true);
```

A producer with one business statement can instead pass it to `NpgsqlArrayOutboxUnitOfWork.CommitAsync(command, expectedRows, ct)`, which sends it with the insert, checks its row count and then sends `COMMIT` on its own. Counting the business statement, that is two round trips where the default takes three (`BEGIN` with the statement, the insert, `COMMIT`) and the option takes two, and it does not change what a lost connection means. The median commit was about 0.2 ms faster over loopback and 1.5 ms faster with 1 ms added per round trip, on a shared host ([results](docs/performance/npgsql-business-command-2026-12-25.md)). See [One business statement: send it with the insert](docs/guide.md#one-business-statement-send-it-with-the-insert). On a transaction opened elsewhere, `NpgsqlOutboxWriter.InsertAsync(batch, events, ct)` sends your statements with the insert in the same way, and you check the counts and commit ([Your statements in the insert's round trip](docs/guide.md#your-statements-in-the-inserts-round-trip)).

#### EF Core: UseCommitWithInsert

An EF Core `SaveChanges` without a transaction sends `BEGIN` with its inserts, then `COMMIT`. With `UseCommitWithInsert()`, a save that only inserts (the business rows and the interceptor's event rows) sends its batch alone. PostgreSQL runs a batch with one Sync as one implicit transaction, so the save stays atomic.

```csharp
options.UseNpgsql(dataSource).UseOutbox(serviceProvider).UseCommitWithInsert();
```

| Events per commit, event size | Without | With |
|---|---:|---:|
| 1 to 5, 150 B | 1.41-1.52 ms | **1.15-1.24 ms** |
| 1 to 5, 150 B, 1 ms added per round trip | 3.91-4.01 ms | **2.42-2.50 ms** |
| 1 and 5, 2 KB | 1.53 and 1.69 ms | **1.23 and 1.40 ms** |
| 1 and 5, 8 KB | 1.59 and 1.95 ms | **1.31 and 1.65 ms** |

p50 per commit with one business row, 6 alternating rounds on a shared WSL2 host over loopback (`benchmarks/Experiments/e26-ef-unit`). The option was faster in 6 of 6 rounds in every row and allocated about 1 KB less per commit. The times come from a shared host, so read them as leads.

Limits (behaviour pinned by `EFCoreCommitWithInsertTests`, except the last):

- Inserts only. A batch with an update or a delete keeps EF's transaction, because EF checks their row counts after the batch.
- No gain inside an explicit transaction (so none in the EF unit of work), a `TransactionScope`, `AutoTransactionBehavior.Always`, a save split into several batches, or under a retrying execution strategy such as `EnableRetryOnFailure()`: all of them keep the transaction.
- PostgreSQL has committed before EF reads the results, so any error raised after that fails the save with its rows stored: a row a `BEFORE INSERT` trigger dropped (`DbUpdateConcurrencyException`), a generated value EF cannot read, a command interceptor that throws. A connection lost after the batch was sent leaves the outcome unknown. The interceptor still keeps the events, so do not save again on the same context after such an error: that save fails with a unique violation, or writes the business rows and events twice once the event rows were deleted after publishing. Check what was stored first, and retry only where retries are idempotent.
- It replaces a provider-internal type of `Npgsql.EntityFrameworkCore.PostgreSQL`, so an update of that package can break it.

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

`PublishParallelism` (default 16) is how many messages of one batch wait for a broker confirm at once. `ConcurrentBatches` (default 1, at most 16) is how many batches run at once, each with its own transaction and connection. Up to `(ConcurrentBatches + 1) × min(BatchSize, PublishParallelism)` publishes are in flight per dispatcher, because the retry lane runs one batch of its own: 32 at the defaults.

| RabbitMQ, end to end | 512 B | 8 KB |
|---|---|---|
| `PublishParallelism` 4 / 16 / 32 / 64 (E3, Windows) | 5,436 / 10,897 / 13,324 / 15,369 msg/s | not measured |
| Confirm p99.9 at 4 / 16 / 32 / 64 (E3) | 1.1-1.3 / 1.6-7.3 / 6.4-15.8 / 8.9-16.9 ms | not measured |
| 16 against 64 (quiet Linux KVM) | 7,808 against 11,529 msg/s | 6,080 against 7,501 msg/s, ranges overlap |
| `ConcurrentBatches` 1 against 4 (E10, Windows, localhost) | 12,103 against 40,196 msg/s | not measured |

The risk grows with both. **Duplicates after a broker stall grow with `PublishParallelism`**: every message in flight when a stall ends the batch is published again, up to p messages, or 2p when the batch had already confirmed one and retries are charged. E3 measured 8 at p4, 16 at p16, 32 at p32 and 64 at p64. Consumers must deduplicate, for example with the [inbox](#consuming-with-the-inbox). The confirm tail grows too, as the table shows. Messages of a batch are published concurrently, so there is no per-key order (put a version in the event). Each concurrent batch holds a transaction, its row locks and a connection until its publishes end, which during a stall lasts up to `PublishBatchTimeout` plus 30 s and holds back vacuum in the whole database. Nothing caps the total across instances: `instances × (ConcurrentBatches + 1) × PublishParallelism`.

16 is the default because it doubles 4 with a small tail, while 32 and 64 add 1.2x and 1.4x for a ten times longer p99.9 and twice and four times the duplicates. `ConcurrentBatches` stays at 1 because each step multiplies open transactions and connections, and its gain is not confirmed on a disk-backed Linux database: the table's `ConcurrentBatches` figures come from Windows against a local database, and the comparison below ran in memory.

A WSL 2 comparison with PostgreSQL and RabbitMQ on tmpfs used 8 KiB messages and inbox groups of up to four. One, two and four dispatcher batches all measured about 4.6 ms median commit-to-handler p99 at 1,500 offered events/s. At 6,000 offered events/s, one batch delivered about 4,960 handler entries/s with a growing backlog. Two and four batches held the rate. Two batches passed the latency screen in 5 of 5 runs of the Dispatch phase and 0 of 12 in the later Topology phase; four batches passed 5 of 5 and 11 of 12. Both phases interleaved the settings, so why the gap appeared only later is open. These in-memory rates compare settings; they are not production rates, and they say nothing about 3,000 events/s on disk. [WSL results and dispatch chart](docs/performance/wsl-inmemory-results-2026-12-15.md#rabbitmq-dispatch-and-topology).

```csharp
builder.Services.Configure<OutboxOptions>(o =>
{
    o.PublishParallelism = 32; // default 16: more throughput, more duplicates after a stall, a longer confirm tail
    o.ConcurrentBatches = 2;   // default 1: size the dispatch pool for ConcurrentBatches + 1
});
```

Keep `idle_in_transaction_session_timeout` above `PublishBatchTimeout` plus 30 s, and pass the same `concurrentBatches` to `UseOutboxDispatchSettings`.

## Payload formats

Each row stores its own format, so you can switch codecs without migrating old rows. Stored size as a share of System.Text.Json, mean of 2,000 messages (lower is smaller):

| Format | Small events | Mix (60% small, 30% medium, 10% large) |
|---|---:|---:|
| MemoryPack | 46% | 72% |
| MessagePack | 50% | 60% |
| MemoryPack + Zstd | 26% | 20% |
| MessagePack native + Zstd | 26% | 18% |
| MessagePack standard + Zstd | 28% | 20% |

Zstd uses level 3 with a trained dictionary; without the dictionary it does not shrink small messages. Encode and decode times are not measured. See [Payload formats](docs/guide.md#payload-formats).

## Build and test

```bash
dotnet build Princz.Outbox.sln -c Release
dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release   # needs Docker
```

The tests start PostgreSQL, RabbitMQ, Kafka and NATS with Testcontainers. Set `OUTBOX_TEST_LAYOUT=Split` to run them on
the second table layout, and `OUTBOX_TEST_SCHEMA=orders` to run them with the tables in another schema.

| Project | What |
|---|---|
| `Princz.Outbox.Test` | Integration tests |
| `Princz.Outbox.Benchmark` | BenchmarkDotNet benchmarks |
| `benchmarks/` | Comparison and experiment harnesses |
| `samples/` | Orders API, dispatcher worker, billing service, shipping consumer |
