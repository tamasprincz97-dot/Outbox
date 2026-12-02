# Princz.Outbox

[![NuGet version](https://img.shields.io/nuget/v/Princz.Outbox)](https://www.nuget.org/packages/Princz.Outbox)

A transactional outbox and inbox for .NET 10 and PostgreSQL. Write events in the same transaction as your business data, dispatch them in the background, and deduplicate deliveries in the consumer's database.

Use EF Core or plain Npgsql for persistence. Publish directly to RabbitMQ, Kafka, or NATS JetStream, or use a MassTransit or Wolverine bus adapter.

## Getting started

| Read | Start here if you want to |
| --- | --- |
| [Transactional outbox and inbox](docs/delivery-guarantees.md) | Understand the transaction boundaries and when duplicate delivery occurs. |
| [Quick start](#quick-start) | Add an event to your next EF Core save. |
| [Step by step with the order sample](docs/tutorial.md) | Run the complete flow, then try retry, dead-letter replay, and inbox deduplication. |
| [Documentation](docs/README.md) | Find integration recipes, options, operations, and API details. |

## How it works

```mermaid
flowchart TB
    A["Producer"] -->|"Business change and event in one transaction"| DB[("Business data and outbox")]
    DB -->|"Claim committed rows"| W["Dispatcher"]
    W -->|"Publish with stable message ID"| B["Broker"]
    B --> C["Consumer"]
    C -->|"Inbox marker and handler writes in one transaction"| I[("Consumer database")]
```

- **Reliable publishing.** A dispatcher can publish after the producer exits. A crash after the broker accepts the message can cause redelivery. The inbox skips repeated handler execution while its marker is retained.
- **Parallel dispatch.** Workers claim pending rows with PostgreSQL row locks. Retries have a separate lane. Delivery order can change as retries and batches overlap.
- **Operations.** Configure dead-letter replay, retention, polling or commit notifications, and storage layouts. Follow message IDs, correlation IDs, and traces across the transaction boundaries.

See the [diagram gallery](docs/diagrams.md), [configuration and operations](docs/configuration.md), and [monitoring guide](docs/monitoring.md).

## Packages

Requires .NET 10 and PostgreSQL 14 or later. Pick a persistence package and a publisher for the dispatching host. Keep all Princz.Outbox packages on the same version. The project is in preview. Version 0.1.0 is on NuGet.org. [Source at v0.1.0](https://github.com/tamasprincz97-dot/Outbox/tree/v0.1.0)

| Role | Packages on NuGet.org |
| --- | --- |
| Dispatcher and shared event contracts | [Core](https://www.nuget.org/packages/Princz.Outbox) · [Abstractions](https://www.nuget.org/packages/Princz.Outbox.Abstractions) |
| PostgreSQL persistence | [EF Core](https://www.nuget.org/packages/Princz.Outbox.Persistence.EFCore) · [Npgsql](https://www.nuget.org/packages/Princz.Outbox.Persistence.Npgsql) |
| Direct RabbitMQ | [AMQP 0.9.1](https://www.nuget.org/packages/Princz.Outbox.Transport.RabbitMq) · [AMQP 1.0](https://www.nuget.org/packages/Princz.Outbox.Transport.RabbitMqAmqp10) |
| Other direct publishers | [Kafka](https://www.nuget.org/packages/Princz.Outbox.Transport.Kafka) · [Kafka via Dekaf](https://www.nuget.org/packages/Princz.Outbox.Transport.KafkaDekaf) · [NATS JetStream](https://www.nuget.org/packages/Princz.Outbox.Transport.Nats) |
| Bus adapters | [MassTransit](https://www.nuget.org/packages/Princz.Outbox.Transport.MassTransit) · [Wolverine](https://www.nuget.org/packages/Princz.Outbox.Transport.Wolverine) |
| Optional serialization and compression | [MemoryPack](https://www.nuget.org/packages/Princz.Outbox.Serialization.MemoryPack) · [MessagePack](https://www.nuget.org/packages/Princz.Outbox.Serialization.MessagePack) · [Zstandard](https://www.nuget.org/packages/Princz.Outbox.Compression.Zstd) |

A project that only declares events can reference `Princz.Outbox.Abstractions`. See the [package reference](docs/guide.md#packages) for dependencies and version compatibility.

## Quick start

Add the EF Core package to the project that writes events.

```bash
dotnet add package Princz.Outbox.Persistence.EFCore --version 0.1.0
```

Define the event in your shared contracts. Give its type a stable integer ID and register it during startup in the producer and dispatcher.

```csharp
public sealed record OrderPlaced(Guid OutboxMessageId, Guid OrderId) : IOutboxEvent;
```

In the writing host, attach the outbox interceptor to the context.

```csharp
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Princz.Outbox;
using Princz.Outbox.Persistence.EFCore;

MessageTypeHelper.Add(1, typeof(OrderPlaced));

builder.Services.AddOutboxWriter(options =>
    options.Serializer = new SystemTextJsonOutboxSerializer(
        new JsonSerializerOptions(JsonSerializerDefaults.Web)));
builder.Services.AddDbContext<OrdersDbContext>((services, options) => options
    .UseNpgsql(connectionString)
    .UseOutbox(services));
```

With the outbox mapping and migrations applied, stage the event on the same context as the order. The order and event commit together in `SaveChangesAsync`.

```csharp
db.Orders.Add(order);
var orderPlaced = new OrderPlaced(Guid.CreateVersion7(), order.Id);
OutboxSaveChangesInterceptor.AddPendingMessage(db, orderPlaced);
await db.SaveChangesAsync(cancellationToken);
```

The dispatcher needs its own [publisher and hosted-service registrations](docs/integrations.md#run-a-standalone-dispatcher). See the [Orders API source](samples/Orders.Api/Program.cs) for the event contract and registration in context, or [run the sample](docs/tutorial.md) to watch the event reach the shipping inbox.

## Compare options and performance

- [Feature comparison](docs/comparison.md) covers the PostgreSQL outbox role and when a messaging framework may fit.
- [Benchmark results](docs/benchmarks.md) compare one, three, and five events per transaction, and show first and duplicate inbox delivery across payload sizes.
- [MassTransit and Wolverine integration](docs/integrations.md#masstransit-and-wolverine) explains when to use a direct publisher with a matching wire format or a framework bus adapter.

## Build and test

```bash
dotnet build Princz.Outbox.sln
dotnet test Princz.Outbox.sln
```

Integration tests use Docker. See [release and migration notes](docs/performance/release-notes.md) for breaking changes.
