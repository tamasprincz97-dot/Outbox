# Princz.Outbox Blueprint

## System Overview
Princz.Outbox is a transactional outbox and inbox for .NET 10 on PostgreSQL. A producer writes messages in the same
database transaction as its business data. A dispatcher claims the stored rows with row locks, publishes them to a broker
and saves the outcomes in the transaction that claimed them. The inbox suppresses repeat deliveries while the
consumer's marker is retained.

This file maps the sixteen library projects for people who change the code. Each linked `EGM.md` states the interface,
the invariants and the side effects of one directory. Each source citation gives a file and a literal to search for,
separated by a colon. Look beside the contract for a bare file name, or start at the repository root for a project path.

The contracts do not cover `benchmarks/`, `samples/`, `ci/`, `scripts/`, `mutation/`, `docs/`, `Princz.Outbox.Benchmark/` or
`Princz.Outbox.Test/`. Users of the packages should start with the [README](./README.md) and the
[documentation index](./docs/README.md).

```mermaid
flowchart TB
    subgraph P["Producer process"]
        W["Unit of work<br/>Persistence.EFCore or Persistence.Npgsql"]
    end
    DB[("PostgreSQL<br/>schema outbox")]
    subgraph H["Dispatching process"]
        D["OutboxDispatcher and workers<br/>Princz.Outbox"]
        T["IOutboxPublisher<br/>one Transport project"]
    end
    B{{"RabbitMQ, Kafka or NATS JetStream"}}
    subgraph C["Consumer process"]
        I["Inbox<br/>Princz.Outbox and Persistence"]
    end
    CDB[("Consumer's PostgreSQL")]
    W -->|"message and business rows, one transaction"| DB
    W -.->|"optional wake signal"| D
    DB -->|"claim a batch, transaction stays open"| D
    D -->|"save outcomes, then commit"| DB
    D --> T
    T -->|"publish, one outcome per message"| B
    B -->|"at least once"| I
    I -->|"inbox marker and handler writes, one transaction"| CDB
```

Project references point in one direction:
- `Princz.Outbox.Abstractions` references no other project.
- `Princz.Outbox`, `Compression.Zstd` and `Serialization.MemoryPack` reference `Abstractions`.
- `Persistence.Npgsql`, every `Transport` project, `Serialization.MessagePack` and `Diagnostics.HealthChecks` reference
  `Princz.Outbox`.
- `Persistence.EFCore` references `Persistence.Npgsql`.

## Subdirectories & System Boundaries

Core:
- Princz.Outbox.Abstractions: [contract](./Princz.Outbox.Abstractions/EGM.md) - Event contracts and ids, and the
  interfaces that a storage, publisher, serializer, notifier or inbox repository implements.
- Princz.Outbox: [contract](./Princz.Outbox/EGM.md) - The dispatcher and its hosted workers, cleanup, options, the inbox
  processor, the JSON serializer, the MassTransit and Wolverine wire formats, and telemetry. It has no SQL and no broker
  client.

Storage:
- Princz.Outbox.Persistence.Npgsql: [contract](./Princz.Outbox.Persistence.Npgsql/EGM.md) - Writers, dispatch stores,
  retention, partitioning, cross-process notifiers, the inbox and the install scripts, directly on Npgsql.
- Princz.Outbox.Persistence.EFCore: [contract](./Princz.Outbox.Persistence.EFCore/EGM.md) - The entity model, the
  `SaveChanges` interceptor, the unit of work, the inbox and the migrations for EF Core. Dispatch runs on the Npgsql store.

Transports:
- Princz.Outbox.Transport.RabbitMq: [contract](./Princz.Outbox.Transport.RabbitMq/EGM.md) - RabbitMQ over AMQP 0.9.1 with
  a tracked broker confirm for each message.
- Princz.Outbox.Transport.RabbitMqAmqp10: [contract](./Princz.Outbox.Transport.RabbitMqAmqp10/EGM.md) - RabbitMQ over
  AMQP 1.0, on a connection that the publisher owns.
- Princz.Outbox.Transport.Kafka: [contract](./Princz.Outbox.Transport.Kafka/EGM.md) - Kafka through Confluent.Kafka.
- Princz.Outbox.Transport.KafkaDekaf: [contract](./Princz.Outbox.Transport.KafkaDekaf/EGM.md) - Kafka through Dekaf, a
  client without a native library, with the same headers as the Confluent publisher.
- Princz.Outbox.Transport.Nats: [contract](./Princz.Outbox.Transport.Nats/EGM.md) - NATS JetStream, with one outcome per
  PubAck.
- Princz.Outbox.Transport.MassTransit: [contract](./Princz.Outbox.Transport.MassTransit/EGM.md) - A publisher over the
  host's MassTransit bus, and the inbox for MassTransit consumers.
- Princz.Outbox.Transport.Wolverine: [contract](./Princz.Outbox.Transport.Wolverine/EGM.md) - A publisher over RabbitMQ
  endpoints that the host configured in Wolverine. It does not cover consuming.
- Princz.Outbox.Inbox.Wolverine: [contract](./Princz.Outbox.Inbox.Wolverine/EGM.md) - The inbox around Wolverine message
  handlers over EF Core, without a fixed transport.

Payloads and diagnostics:
- Princz.Outbox.Serialization.MemoryPack: [contract](./Princz.Outbox.Serialization.MemoryPack/EGM.md) - The MemoryPack
  format, without compression.
- Princz.Outbox.Serialization.MessagePack: [contract](./Princz.Outbox.Serialization.MessagePack/EGM.md) - The MessagePack
  format, with optional LZ4 compression.
- Princz.Outbox.Compression.Zstd: [contract](./Princz.Outbox.Compression.Zstd/EGM.md) - Zstandard compression with a
  trained dictionary around another serializer.
- Princz.Outbox.Diagnostics.HealthChecks: [contract](./Princz.Outbox.Diagnostics.HealthChecks/EGM.md) - Health checks for
  the backlog, a broker outage and a stalled worker, read from in-process state.

## Global Invariants
- Delivery is at least once. A batch publishes while its transaction is open, and a failed save rolls it back, so its
  messages are sent again. Consumers need the inbox or their own idempotency.
  [Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:DispatchAsync]
- Message ids must be new and time-ordered (a ULID or a UUIDv7). Writers reject an empty id and an id whose time is
  outside the accepted range. They do not check that the id is new or which kind it is.
  [Princz.Outbox.Abstractions/Utils/OutboxMessageIds.cs:EnsureTimeOrdered]
- Publish order is not guaranteed, not even per entity. The messages of a batch are published concurrently, fresh
  batches can overlap, and retries run in a separate lane. Consumers must tolerate reordering.
  [Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:PublishInWindowAsync]
- The outbox row id identifies the message on the broker, and consumers deduplicate on it. For MassTransit it is the
  message id. [Princz.Outbox.Transport.MassTransit/Outbox/BackgroundService/MassTransitOutboxPublisher.cs:MessageIdPipe]
- A batch is saved once, on the connection and transaction that read it.
  [Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxReadBatch.cs:BeginSave]
- Message content is valid only until its batch is disposed, unless the publisher took a hold before its publish call
  returned. [Princz.Outbox.Abstractions/Outbox/Storage/IOutboxContentLease.cs:Retain]
- Every process registers each message type with the same id, at startup.
  [Princz.Outbox/Utils/MessageTypeHelper.cs:Add]
- The numbers of the stored formats and encodings are data in rows and must never change.
  [Princz.Outbox.Abstractions/Serialization/OutboxContentFormat.cs:OutboxContentFormat]
- The configured storage layout must match the database schema.
  [Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxStore.cs:CheckSchemaAsync]
- A consumer acknowledges a delivery only after the inbox transaction has committed. A retry can run the handler
  again. Only writes that share the marker's transaction commit atomically with it.
  [Princz.Outbox/Inbox/InboxProcessor.cs:ProcessAsync]
  [Princz.Outbox.Abstractions/Inbox/Repository/IInboxRepository.cs:ExecuteProcessingAsync]
- A message that names a queue goes nowhere else: a dispatcher leaves the row waiting unless its publisher declares
  `SendsToQueues` and `OutboxQueues.Add` gave this process the name. Deploy dispatchers before writers.
  [Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:CanSend] [Princz.Outbox/Utils/OutboxQueues.cs:Add]
- All packages have the same version, because they use each other's internal members. A project reference is packed as an
  exact version. The project versions listed in these contracts are build defaults, not the latest release. Release
  packaging supplies one version for all projects. [Princz.Outbox/Global.cs:InternalsVisibleTo]
  [Directory.Build.targets:PinSiblingPackageVersions] [ci/pack-release.sh:-p:Version]
- A project's own `README.md` is packed into its NuGet package in place of this repository's README. Keep contracts for
  developers in `EGM.md`. [Directory.Build.targets:PackageReadmeFile]

## Global Side Effects
- PostgreSQL, schema `outbox` or the one of `AddOutboxSchema`: writers, the dispatcher, cleanup and the inbox change
  `outbox_messages` (or
  `outbox_message_records` and `outbox_message_state` under the split layout) and `inbox_messages`.
  [Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxStorageLayout.cs:OutboxStorageLayout]
- With `AddOutboxScheduleService`, due rows of `scheduled_messages` move into the outbox tables; `ScheduleAsync` and
  `CancelScheduledAsync` insert and delete them there.
  [Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxScheduleSql.cs:Move]
- With partitioned tables, cleanup also creates, detaches and drops partitions.
  [Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxPartitioning.cs:MaintainAsync]
- The opt-in notifiers hold a `LISTEN` connection or a logical replication connection. The `LISTEN` notifier sends
  `pg_notify` on another connection. The write-ahead log watcher uses a temporary slot, creates its publication when it
  is missing, and never drops it.
  [Princz.Outbox.Persistence.Npgsql/Outbox/BackgroundService/NpgsqlOutboxNotifier.cs:pg_notify]
  [Princz.Outbox.Persistence.Npgsql/Outbox/BackgroundService/NpgsqlWalOutboxNotifier.cs:EnsurePublicationAsync]
- Each running batch holds one connection, one transaction and its row locks while it publishes.
  [Princz.Outbox.Persistence.Npgsql/Outbox/Storage/NpgsqlOutboxStore.cs:ReadBatchAsync]
- Brokers: each publisher sends to RabbitMQ, Kafka or NATS. See the transport contracts for the connections that each one
  opens and owns. [Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs:StartPublish]
- Metrics and spans are published under the name `Princz.Outbox`.
  [Princz.Outbox/Telemetry/OutboxInstrumentation.cs:MeterName]
- The message type registry is static and shared by every outbox in the process.
  [Princz.Outbox/Utils/MessageTypeHelper.cs:_typeToIdCache]

## System Verification
The library has one test project, and it needs Docker (Testcontainers). Run from the repository root:
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Repeat with `OUTBOX_TEST_LAYOUT=Split` to run the layout-dependent tests against the split tables.
- `OUTBOX_TEST_POSTGRES_IMAGE` chooses the PostgreSQL image (default `postgres:17.11-alpine`). CI also runs the partition
  and schema tests on `postgres:18-alpine`. [.github/workflows/tests.yml:postgres-18]
- `OUTBOX_TEST_RABBITMQ_IMAGE` chooses the RabbitMQ image of the tests on `RabbitMqPublisherFixture` (default `rabbitmq:4.4-alpine`). `Princz.Messaging` accepts 4.3 and later;
  CI does not run 4.3. [Princz.Outbox.Test/TestUtils/RabbitMqPublisherFixture.cs]
