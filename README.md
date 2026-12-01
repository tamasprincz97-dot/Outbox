# Princz.Outbox

A transactional outbox and inbox for .NET 10 on PostgreSQL. Messages are written in the same transaction as your business data, then published to RabbitMQ, MassTransit, Wolverine, Kafka or NATS JetStream.

- **Delivery:** at least once. A crash between publish and commit sends a message again, so consumers deduplicate with the inbox.
- **Storage:** PostgreSQL 14 or later, through EF Core or plain Npgsql.
- **Dispatch:** row locks (`FOR NO KEY UPDATE SKIP LOCKED`), no leases, any number of workers.

## Requirements and status

| | |
|---|---|
| Status | Preview (`1.2.0-preview`). Reference the projects or [install from your organisation’s feed](#install). |
| Runtime | .NET 10 only (`net10.0`) |
| Database | PostgreSQL 14 or later. The tests run on PostgreSQL 17. |
| RabbitMQ | RabbitMQ.Client 7.3.0-beta.0, a prerelease. The AMQP 1.0 publisher needs RabbitMQ 4.0 or later (4.4 for delayed delivery). |
| MassTransit | 8.3.6 up to, not including, 9.0 |
| Wolverine | WolverineFx 6.59.1 |
| Kafka | Confluent.Kafka 2.16.0, or Dekaf 1.29.0 (tested on Kafka 4.0 to 4.4) |
| NATS | NATS.Client.JetStream 3.3.2 |

### When not to use it

- Your database is not PostgreSQL.
- You need messages for one entity delivered in order. Batches run concurrently and retries take a separate lane.
- You need scheduled delivery. The only delay is per type, on the AMQP 1.0 publisher with quorum queues on RabbitMQ 4.4.
- You need custom message headers. The message id, type, correlation id and `traceparent` are what is sent.
- You need Azure Service Bus, Amazon SQS or another broker not listed above.
- You want a service bus: sagas, handler routing, a dead-letter UI. Dead letters are reached through `IOutboxStore.GetDeadLettersAsync` and `ReplayAsync`. There is no health-check endpoint either.

| Read this | For |
|---|---|
| [User guide](docs/guide.md) | Every option, guarantee and transport limit |
| [Options and measurements](docs/performance/options.md) | Each option and the measurement behind it |
| [Release notes](docs/performance/release-notes.md) | Changes and breaking changes |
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
- [Waking the dispatcher](#waking-the-dispatcher)
- [Production checklist](#production-checklist)
- [Choosing a transport](#choosing-a-transport): [publishers compared](#publishers-compared)
- [Hooking up MassTransit and Wolverine](#hooking-up-masstransit-and-wolverine): [wire formats](#route-1-a-direct-publisher-with-wire-formats), [MassTransit bus](#route-2-publish-through-a-masstransit-bus), [Wolverine bus](#route-3-publish-through-a-wolverine-bus)
- [Consuming with the inbox](#consuming-with-the-inbox)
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
    Pending --> WaitingRetry: Failed, attempts left
    WaitingRetry --> Published: retry confirmed
    WaitingRetry --> DeadLetter: last attempt failed
    Pending --> DeadLetter: Rejected
    DeadLetter --> Pending: ReplayAsync
    Published --> [*]: deleted after retention, or at once with DeleteMessage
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

`RetryIntervals` holds N delays and allows N attempts. The default `[5 s, 30 s, 2 min, 10 min, 30 min]` gives 5 attempts. A broker outage (`Outage`, or a batch where nothing was published) spends no attempt: the rows go back and the dispatcher backs off. Retries run in their own lane, so a retry backlog does not slow fresh messages.

## Packages

Reference only what the host uses. All packages share one version.

```mermaid
%%{init: {"htmlLabels": false, "flowchart": {"htmlLabels": false}}}%%
flowchart LR
    EF[Persistence.EFCore] --> Npg[Persistence.Npgsql] --> Core
    T[Transport.*<br/>RabbitMq, RabbitMqAmqp10,<br/>MassTransit, Wolverine,<br/>Kafka, KafkaDekaf, Nats] --> Core
    MSP[Serialization.MessagePack] --> Core
    Core[Princz.Outbox<br/>dispatcher, options,<br/>inbox processor] --> A[Abstractions<br/>interfaces, ids]
    C[Serialization.MemoryPack<br/>Compression.Zstd] --> A

    classDef core fill:#ede9fe,stroke:#7c3aed,color:#2e1065
    classDef storage fill:#dbeafe,stroke:#2563eb,color:#0b1f44
    classDef transport fill:#fef3c7,stroke:#d97706,color:#451a03
    classDef codec fill:#ccfbf1,stroke:#0d9488,color:#042f2e
    class Core,A core
    class EF,Npg storage
    class T transport
    class MSP,C codec
```

An arrow means "references". Purple is the core, blue storage, amber transports, teal codecs.

| Area | Package | Use it for |
|---|---|---|
| Core | `Princz.Outbox.Abstractions` | Event contracts. An assembly that only declares events needs nothing else. |
| | `Princz.Outbox` | Dispatcher, hosted services, options, telemetry, JSON serializer, `InboxProcessor` |
| Storage | `Princz.Outbox.Persistence.Npgsql` | Npgsql writers and stores, LISTEN/NOTIFY, WAL watcher, SQL scripts |
| | `Princz.Outbox.Persistence.EFCore` | `OutboxDbContext`, migrations, the `SaveChanges` interceptor |
| Transport | `Princz.Outbox.Transport.RabbitMq` | RabbitMQ over AMQP 0.9.1 (start here for RabbitMQ) |
| | `Princz.Outbox.Transport.RabbitMqAmqp10` | RabbitMQ over AMQP 1.0: broker refusal reasons, delayed delivery |
| | `Princz.Outbox.Transport.MassTransit` | Publish through a MassTransit 8 bus; `InboxConsumer<T>` |
| | `Princz.Outbox.Transport.Wolverine` | Publish through Wolverine RabbitMQ endpoints |
| | `Princz.Outbox.Transport.Kafka` | Kafka via Confluent.Kafka (librdkafka) |
| | `Princz.Outbox.Transport.KafkaDekaf` | Kafka via Dekaf, a pure C# client (opt-in) |
| | `Princz.Outbox.Transport.Nats` | NATS JetStream |
| Codec | `Serialization.MemoryPack`, `Serialization.MessagePack`, `Compression.Zstd` | Smaller payloads |

The namespace is the package name, except that `Abstractions` and the core share `Princz.Outbox`.

## Install

The packages are published to a NuGet feed of your organisation, not to nuget.org. Add the feed next to nuget.org in
`nuget.config`. With package source mapping on, map the outbox packages to the feed **and** everything else to nuget.org:

```xml
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="outbox" value="https://YOUR-FEED/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
    <packageSource key="outbox">
      <package pattern="Princz.Outbox" />
      <package pattern="Princz.Outbox.*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
```

The more specific pattern wins, so `Princz.Outbox.*` comes from the feed and every other package from nuget.org. A
mapping that lists only the outbox feed leaves every other package without a source: restore then fails with NU1100 on a
clean CI or Docker build. It can still pass on a developer machine, because NuGet merges the mappings of the user-level
`NuGet.Config` into the repository's. Use `dotnet restore --configfile nuget.config` to check the file alone. Set
`NuGetPackageSourceCredentials_outbox` from CI secrets using NuGet's `Username=...;Password=...` format, or use your
feed's credential provider.

Set `OUTBOX_VERSION` to the exact version published by the package workflow. For a project that defines package
versions in its project file, run:

```bash
dotnet add package Princz.Outbox.Persistence.EFCore --version "$OUTBOX_VERSION"
```

With Central Package Management, use the same exact version on the `PackageVersion` entry in
`Directory.Packages.props` and reference the package without a version in the project file. Floating versions are
disabled by default.

For a quick trial, `dotnet add package Princz.Outbox.Persistence.EFCore --prerelease` resolves the latest preview
from the configured sources. Pin that exact version for repeatable builds.

## Quick start

PostgreSQL with the Npgsql writer and the RabbitMQ publisher.

**1. Create the schema.** Run `Princz.Outbox.Persistence.Npgsql/outbox.sql` (or apply the EF migrations).

**2. Declare an event and register its type id.**

```csharp
public sealed record OrderPlaced(Guid OutboxMessageId, long OrderId) : IOutboxEvent;

MessageTypeHelper.Add(1, typeof(OrderPlaced)); // once at startup, in every producer and dispatcher
```

Give every event a new `OutboxMessageId` (`Guid.CreateVersion7()`). That id is the row key, the broker message id and the inbox key. Never reuse a type id while rows of it exist.

**3. Register the outbox.**

```csharp
await using var dataSource = NpgsqlDataSource.Create(connectionString);
// connection: an open RabbitMQ.Client IConnection
var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new RabbitMqOutboxPublisherOptions
{
    Exchange = "orders",
    RoutingKey = "order.placed",
});

builder.Services.AddSingleton<IOutboxPublisher>(_ => publisher); // no default publisher; a factory lets the container dispose it
builder.Services.AddNpgsqlOutboxServices(dataSource);
builder.Services.AddOutboxProcessorBackgroundService();     // only in the dispatching host
builder.Services.AddOutboxCleanupService();                 // in one host: deletes published rows and expired dead letters
```

Retention is opt-in. Without `AddOutboxCleanupService()` in some host, published rows and dead letters are never deleted and the table grows. `AddOutboxPartitioning` registers it for you.

**4. Write messages with your business data.**

```csharp
// outbox: an injected IOutboxUnitOfWorkProvider
await using var unitOfWork = (INpgsqlOutboxUnitOfWork)await outbox.CreateUnitOfWorkAsync(ct);
await using var insert = new NpgsqlCommand("INSERT INTO orders (id) VALUES ($1)", unitOfWork.Connection, unitOfWork.Transaction)
    { Parameters = { new() { Value = orderId } } };
await insert.ExecuteNonQueryAsync(ct);

unitOfWork.AddOutboxMessage(new OrderPlaced(Guid.CreateVersion7(), orderId));
await unitOfWork.CommitAsync(ct); // both or neither
```

With EF Core, register the writer and attach it to the context, then call `OutboxSaveChangesInterceptor.AddPendingMessage(db, message)` before `SaveChangesAsync`:

```csharp
builder.Services.AddOutboxWriter(o => o.Serializer = new SystemTextJsonOutboxSerializer(new(JsonSerializerDefaults.Web)));
builder.Services.AddDbContextFactory<OrdersDbContext>((sp, options) => options.UseNpgsql(connectionString).UseOutbox(sp));
builder.Services.AddOutboxServices<OrdersDbContext>(); // the store, for the dispatcher and the admin calls
```

The [samples](samples/README.md) show both paths end to end.

## Guarantees at a glance

| Topic | Behaviour | Your part |
|---|---|---|
| Delivery | At least once. A crash between publish and commit republishes. | Deduplicate with the inbox. |
| Ordering | None per entity. Batches run concurrently, retries use a separate lane. | Put a version in the event; drop stale ones. |
| Tracing | The W3C `traceparent` is stored and forwarded. | Listen to the `Princz.Outbox` activity source. |
| Rolling deploys | Old and new versions read each other's rows. | No `required` members; MemoryPack members are append-only. |
| Unknown types | Released without spending a retry. | Alert on `outbox.unknown_type` if it keeps rising. |

Details: [Guarantees, ordering, tracing and correlation](docs/guide.md#guarantees-ordering-tracing-and-correlation) and [Event contracts and rolling deploys](docs/guide.md#event-contracts-and-rolling-deploys).

## Waking the dispatcher

| Option | Producer cost | Wake latency | Needs |
|---|---|---|---|
| Poll (default) | none | up to `PollInterval` (5 s) | nothing |
| `AddOutboxListenNotify` | one NOTIFY per burst, after commit | ~0.7 ms | a held LISTEN connection; no PgBouncer transaction mode |
| `AddOutboxWalWatcher` | none | ~0.1 ms | `wal_level = logical`, a `REPLICATION` role, a direct connection to the primary (no pooler) |

A dispatcher in the same process as the producer is signalled at commit; the table is for a dispatcher in its own host. The poll always runs as the safety net. Measured in experiment E13; see [the guide](docs/guide.md#guarantees-ordering-tracing-and-correlation).

## Production checklist

- **Connections.** Size the dispatch pool for `ConcurrentBatches` + 1 connections (the extra one is the retry lane's), ideally on a separate `dispatchDataSource`.
- **Timeouts.** Keep PostgreSQL's `idle_in_transaction_session_timeout` above `PublishBatchTimeout` (30 s) plus the 30 s save. Otherwise the server ends the batch's transaction and its messages are published again.
- **Vacuum.** A batch keeps its transaction open while it publishes, which holds back vacuum in every table. Alert on the `outbox.transaction_duration` histogram when it nears that limit.
- **Retention.** Register `AddOutboxCleanupService()` in one host (see the quick start).
- **PgBouncer in transaction mode.** LISTEN/NOTIFY does not work through it (the poll still delivers), and the WAL watcher needs a direct connection. Connection-string `Options` such as `synchronous_commit=off` may be dropped: set them with `ALTER ROLE <dispatch role> SET ...` instead.
- **Type ids.** Register every type id in the dispatching host, and alert on `outbox.unknown_type` if it keeps rising.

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
| `RabbitMqAmqp10` | Same as above; a 0.9.1 reader sees the same message | Not measured; about 4 KB per message in one smoke run | You need the broker's refusal reason (full queue), delayed delivery or stream filtering | RabbitMQ 4.0 or later (4.4 for delays). Opens its own connection. No batch path. |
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
| Unroutable message | `Failed`, retried, then dead-lettered | `Published`: a publish with no subscriber succeeds silently | Confirmed unless the endpoint sets `mandatory` |
| One dispatcher, both frameworks | Yes | No | No |

Route 1 is the default. Take route 2 or 3 when the dispatcher already runs that bus and you want its routing.

For every route, keep the consumed types as plain JSON: the outbox's default serializer, no string enum converter. The consumer reads the stored bytes as they are. The examples use these events:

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
builder.Services.AddNpgsqlInboxServices(dataSource);
builder.Services.AddMassTransit(x =>
{
    x.AddConsumer<OrderPlacedConsumer>();
    x.UsingRabbitMq((context, cfg) =>
        cfg.ReceiveEndpoint("order-placed", e => e.ConfigureConsumer<OrderPlacedConsumer>(context)));
});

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

**Wolverine listener** for the `shipments` queue:

```csharp
builder.Host.UseWolverine(opts =>
{
    opts.UseRabbitMq(new Uri(rabbitUri));
    opts.ListenToRabbitQueue("shipments");
});
```

A Wolverine handler deduplicates with `InboxProcessor.ProcessAsync(inbox, message.OutboxMessageId, consumerId, handler, state, logger, ct)`; see [Consumers on other transports](docs/guide.md#consumers-on-other-transports).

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

`Princz.Outbox.Transport.MassTransit` supports MassTransit 8 only, because version 9 needs a paid licence. Route 1 references no MassTransit package, so it also reaches version 9 consumers.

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

With MassTransit, derive from `InboxConsumer<T>`. With any other client, call `InboxProcessor.ProcessAsync`. Keep `InboxRetentionDuration` at least as long as the producer's `FailedRetentionDuration`, or a replayed dead letter is processed twice. Full example: [Consumers on other transports](docs/guide.md#consumers-on-other-transports).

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

The tests start PostgreSQL, RabbitMQ, Kafka and NATS with Testcontainers. Set `OUTBOX_TEST_LAYOUT=Split` to run them on the second table layout.

| Project | What |
|---|---|
| `Princz.Outbox.Test` | Integration tests |
| `Princz.Outbox.Benchmark` | BenchmarkDotNet benchmarks |
| `benchmarks/` | Comparison and experiment harnesses |
| `samples/` | Orders API, dispatcher worker, billing service, shipping consumer |
