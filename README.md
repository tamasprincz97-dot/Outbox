# Princz.Outbox

A transactional outbox and inbox for .NET 10 on PostgreSQL. Messages are written in the same transaction as your business data, then published to RabbitMQ, MassTransit, Wolverine, Kafka or NATS JetStream. Consumers deduplicate with the inbox.

- **Delivery:** at least once. Never exactly once, so consumers deduplicate.
- **Storage:** PostgreSQL 14 or later, through EF Core or plain Npgsql.
- **Dispatch:** row locks (`FOR NO KEY UPDATE SKIP LOCKED`), no leases, any number of workers.

| Read this | For |
|---|---|
| [User guide](docs/guide.md) | Every option, guarantee and transport limit |
| [Options and measurements](docs/performance/options.md) | Each option and the measurement behind it |
| [Release notes](docs/performance/release-notes.md) | Changes and breaking changes |
| [Storage layouts](docs/storage-layouts.md) | `SingleTable` vs `Split`, partitioning |
| [Monitoring](docs/monitoring.md) | Metrics, long transactions, bloat |
| [Samples](samples/README.md) | Four runnable apps with a compose file |

## How it works

```mermaid
flowchart TB
    subgraph Producer["Your service"]
        App[Business code] -->|one transaction| DB[(PostgreSQL<br/>business rows + outbox rows)]
    end
    DB -->|claim batch, SKIP LOCKED| D[Outbox dispatcher]
    D -->|save outcomes, commit| DB
    D -->|publish| B{{Broker: RabbitMQ, Kafka or NATS}}
    B --> C[Consumer]
    C -->|inbox marker + handler writes,<br/>one transaction| CDB[(Consumer's PostgreSQL)]
```

1. **Write.** Your code adds messages to a unit of work (or the EF interceptor picks them up). They commit with your business rows, or not at all.
2. **Dispatch.** A background service claims a batch of rows, publishes them while it holds the row locks, then saves every outcome and commits in one round trip. Other workers skip the locked rows.
3. **Consume.** The inbox inserts `(message id, consumer id)` with `ON CONFLICT DO NOTHING` inside the handler's transaction. A duplicate is acknowledged without running the handler.

### One batch, one transaction

```mermaid
sequenceDiagram
    participant W as Dispatcher lane
    participant PG as PostgreSQL
    participant MQ as Broker
    W->>PG: BEGIN, SELECT FOR NO KEY UPDATE SKIP LOCKED
    PG-->>W: up to BatchSize rows (locked)
    par bounded by PublishParallelism
        W->>MQ: publish message
        MQ-->>W: confirm / nack / return
    end
    W->>PG: save successes and failures, COMMIT
    Note over W,PG: A crash before COMMIT rolls back.<br/>The rows are claimed again and republished.
```

The transaction stays open while the batch publishes, so each phase has a timeout (`BatchReadTimeout`, `PublishBatchTimeout`, a 30 s save). See [Durable processing](docs/guide.md#durable-processing).

### Message lifecycle

```mermaid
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
```

`RetryIntervals` holds N delays and allows N attempts. The default `[5 s, 30 s, 2 min, 10 min, 30 min]` gives 5 attempts. A broker outage (`Outage`, or a batch where nothing was published) spends no attempt: the rows go back and the dispatcher backs off. Retries run in their own lane, so a retry backlog does not slow fresh messages.

## Packages

Reference only what the host uses. All packages ship and version together.

```mermaid
flowchart LR
    EF[Persistence.EFCore] --> Npg[Persistence.Npgsql] --> Core
    T[Transport.*<br/>RabbitMq, RabbitMqAmqp10,<br/>MassTransit, Wolverine,<br/>Kafka, KafkaDekaf, Nats] --> Core
    MSP[Serialization.MessagePack] --> Core
    Core[Princz.Outbox<br/>dispatcher, options,<br/>inbox processor] --> A[Abstractions<br/>interfaces, ids]
    C[Serialization.MemoryPack<br/>Compression.Zstd] --> A
```

An arrow means "references".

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

## Quick start

PostgreSQL with the Npgsql writer and the RabbitMQ publisher.

**1. Create the schema.** Run `Princz.Outbox.Persistence.Npgsql/outbox.sql` (or apply the EF migrations).

**2. Declare an event and register its type id.**

```csharp
public sealed record OrderPlaced(Guid OutboxMessageId, long OrderId) : IOutboxEvent;

MessageTypeHelper.Add(1, typeof(OrderPlaced)); // once at startup, in every producer and dispatcher
```

Use a new id per event (`Guid.CreateVersion7()`). That id is the row key, the broker message id and the inbox key. Never reuse a type id while rows of it exist.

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
```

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

With EF Core, register `AddOutboxServices<TContext>()` and call `OutboxSaveChangesInterceptor.AddPendingMessage(db, message)` before `SaveChangesAsync`. The [samples](samples/README.md) show both paths end to end.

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
| `AddOutboxWalWatcher` | none | ~0.1 ms | `wal_level = logical`, a `REPLICATION` role |

A dispatcher in the same process as the producer is signalled at commit; the table is for a dispatcher in its own host. The poll always runs as the safety net. Measured in experiment E13; see [the guide](docs/guide.md#guarantees-ordering-tracing-and-correlation).

## Choosing a transport

```mermaid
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
```

`WireFormats` sends stored JSON in the shape a MassTransit 8 or Wolverine 6 consumer reads, without deserializing it. It works on the RabbitMQ (AMQP 0.9.1 and 1.0) and Kafka publishers; the NATS publisher takes Wolverine formats only. The MassTransit publisher deserializes and reserializes each message: in the publisher comparison it ran 2,811 msg/s against 7,408 msg/s for the direct RabbitMQ publisher (512 B, batch 100).

See [Direct RabbitMQ publishing](docs/guide.md#direct-rabbitmq-publishing), [MassTransit and Wolverine consumers](docs/guide.md#masstransit-and-wolverine-consumers) and [Direct Kafka and NATS JetStream publishing](docs/guide.md#direct-kafka-and-nats-jetstream-publishing).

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
        IP->>H: run handler
        H->>PG: writes on session.Transaction
        IP->>PG: COMMIT marker and writes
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
