# Integration recipes

Choose a producer, a publisher, and a consumer transaction. The [package table](../README.md#packages) links to the NuGet packages for each role.

## Write with EF Core

Use the [quick-start registration](../README.md#quick-start) to attach the interceptor to each outbox context factory. Map and migrate the outbox schema before writing. Stage an event on the same context that tracks the business change.

```csharp
db.Orders.Add(order);
OutboxSaveChangesInterceptor.AddPendingMessage(db, order.Placed());
await db.SaveChangesAsync(ct);
```

The [orders API](../samples/Orders.Api/Program.cs) shows a context-bound save, a bulk save, and explicit transaction ownership. With a retrying EF execution strategy, create a fresh context and restage the event inside each attempt while keeping its ID stable. See [the EF setup and retry example](guide.md#durable-processing).

## Write with plain Npgsql

Start with the [Npgsql schema](../Princz.Outbox.Persistence.Npgsql/outbox.sql) and `AddNpgsqlOutboxServices(dataSource)`. Resolve `IOutboxUnitOfWorkProvider` from the writing host. Use the unit of work's connection and transaction for the business statement.

The [billing sample](../samples/Billing.Service/Program.cs) uses this write path. It assumes the endpoint has an `orderId`, an `outbox` provider, and a cancellation token.

```csharp
await using var unitOfWork =
    (INpgsqlOutboxUnitOfWork)await outbox.CreateUnitOfWorkAsync(ct);

await using var capture = new NpgsqlCommand("""
    UPDATE payments SET status = 'captured', captured_at = now()
    WHERE order_id = $1 AND status = 'pending' RETURNING amount
    """, unitOfWork.Connection, unitOfWork.Transaction)
{
    Parameters = { new() { Value = orderId } }
};

if (await capture.ExecuteScalarAsync(ct) is not decimal amount)
    return Results.NotFound();

unitOfWork.AddOutboxMessage(new PaymentCaptured
{
    OrderId = orderId,
    Amount = amount,
    CapturedAtUtc = DateTime.UtcNow
});
await unitOfWork.CommitAsync(ct);
return Results.Ok(new { orderId, amount });
```

Disposal without a commit rolls back the transaction. Register the event type in every producer and dispatcher. If you choose the split layout, install [its SQL schema](../Princz.Outbox.Persistence.Npgsql/outbox-split.sql) and register the matching layout.

## Run a standalone dispatcher

Point the worker at the same database and layout as the producer. Register the same type IDs and a serializer that can read stored rows. Start the publisher only in the host that dispatches.

```csharp
// connection is the worker's open RabbitMQ.Client IConnection.
var serializer = new SystemTextJsonOutboxSerializer(
    new JsonSerializerOptions(JsonSerializerDefaults.Web));
builder.Services.AddSingleton<IOutboxSerializer>(serializer);

var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new()
{
    Serializer = serializer,
    Exchange = "orders",
    RoutingKey = "order.placed",
});

builder.Services.AddSingleton<IOutboxPublisher>(_ => publisher);
builder.Services.AddNpgsqlOutboxServices(dataSource);
builder.Services.AddOutboxProcessorBackgroundService();
builder.Services.AddOutboxCleanupService();
```

Register a publisher explicitly. Create and bind the receiving queues before dispatch starts. The [orders worker](../samples/Orders.Worker/Program.cs) shows an EF-backed worker, per-type routing, disposal, and LISTEN/NOTIFY.

| Publisher | When to use it |
| --- | --- |
| [RabbitMQ AMQP 0.9.1](guide.md#direct-rabbitmq-publishing) | Exchange and routing-key publishing with confirms. |
| [RabbitMQ AMQP 1.0](guide.md#publishing-over-amqp-10) | AMQP 1.0 publishing through the RabbitMQ client. Check the broker version and queue prerequisites before using per-type delay. |
| [Kafka with Confluent or Dekaf](guide.md#direct-kafka-and-nats-jetstream-publishing) | Topic publishing with the chosen Kafka client. |
| [NATS JetStream](guide.md#direct-kafka-and-nats-jetstream-publishing) | Subject publishing with JetStream acknowledgements. |
| [MassTransit or Wolverine](#masstransit-and-wolverine) | Publishing through an already configured framework bus. |

## MassTransit and Wolverine

Choose a publishing path for each event.

- **Direct publisher with compatible wire format.** Configure `OutboxWireFormats` for the receiving framework and point it at its actual queue, topic, or subject. Keep the payload in JSON and match the consumer's routing and serializer expectations.
- **Framework bus adapter.** Install and register `AddMassTransitOutboxPublisher()` or `AddWolverineOutboxPublisher()` alongside the corresponding bus. The framework handles its own routing and serialization. Princz.Outbox remains responsible for dispatching its stored rows.

For a RabbitMQ queue configured for MassTransit's JSON envelope, the direct setup uses the same formats instance in DI and the publisher.

```csharp
var formats = new OutboxWireFormats()
    .MassTransit<OrderPlaced>(m => m.SendToQueue("order-placed"));

builder.Services.AddOutboxWireFormats(formats);
var publisher = await RabbitMqOutboxPublisher.CreateAsync(connection, new()
{
    WireFormats = formats
});
builder.Services.AddSingleton<IOutboxPublisher>(_ => publisher);
```

For a Wolverine queue using the native format, use `.Wolverine<OrderPlaced>(w => w.SendToQueue("order-placed"))` with the corresponding listener. RabbitMQ and Kafka support both families of wire format. The NATS publisher supports the Wolverine formats.

The MassTransit bus adapter accepts `8.3.6` through the end of the 8.x range. The Wolverine adapter uses WolverineFx 6.59.1. The direct wire-format path uses the broker client and a compatible receiver configuration. See the [dependency declarations](../Directory.Packages.props).

See the [consumer wire-format reference](guide.md#masstransit-and-wolverine-consumers), [MassTransit publishing choices](guide.md#choosing-how-to-publish-to-masstransit-consumers), and [Wolverine bus registration](guide.md#publishing-through-a-wolverine-bus) for topology and compatibility constraints.

## Consume in an inbox transaction

- **MassTransit.** Register `AddInboxServices<TContext>()` or `AddNpgsqlInboxServices(dataSource)`, then derive the consumer from `InboxConsumer<T>`. Use the processing session's context or transaction for business writes. The [shipping sample](../samples/Shipping.Consumer) uses EF. The [billing sample](../samples/Billing.Service) uses Npgsql.
- **Another transport.** Call `InboxProcessor.ProcessAsync` with the stable message ID and consumer ID. Acknowledge the delivery when the processor returns successfully, including when it skips a duplicate.
- **An existing transaction.** Use `TryClaimInboxAsync` on an EF Core context or `NpgsqlInbox.TryClaimAsync` on a Npgsql transaction. Commit the marker alongside the handler's database writes.

Keep consumer IDs stable across deployments when existing markers must keep protecting the same handler. See the [transaction details](guide.md#inbox-transactions) and the [diagram](diagrams.md#inbox-deduplication).
