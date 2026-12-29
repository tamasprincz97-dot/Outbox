# Integration recipes

Choose a producer, a publisher and a consumer transaction. The [package table](../README.md#packages) shows which package covers each role.

## Write with EF Core

Use the [quick-start registration](../README.md#quick-start): `AddOutboxWriter` registers the serializer and the interceptor, and `UseOutbox(sp)` attaches the interceptor to the context. Map and migrate the outbox schema before writing. Stage an event on the same context that tracks the business change.

```csharp
db.Orders.Add(order);
OutboxSaveChangesInterceptor.AddPendingMessage(db, order.Placed());
await db.SaveChangesAsync(ct);
```

The [orders API](../samples/Orders.Api/Program.cs) shows a context-bound save, a bulk save and explicit transaction ownership. With a retrying EF execution strategy, run the whole transaction inside the strategy and check the commit's outcome after a lost answer; see [Retrying with EF Core](guide.md#retrying-with-ef-core).

## Write with plain Npgsql

Start with the [Npgsql schema](../Princz.Outbox.Persistence.Npgsql/outbox.sql) and `AddNpgsqlOutboxServices(dataSource)`. Resolve `IOutboxUnitOfWorkProvider` in the writing host. Run the business statement on the unit of work's connection and transaction.
A single statement whose result you do not read can also go with the insert, which saves a round trip: see [One business statement: send it with the insert](guide.md#one-business-statement-send-it-with-the-insert).

The [billing sample](../samples/Billing.Service/Program.cs) uses this write path. Here `orderId` is the route value, `outbox` the injected provider and `ct` the request's cancellation token.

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

Disposing the unit of work without a commit rolls back the transaction. Register the event's type ID in every producer and dispatcher. For the Split layout, install [its schema](../Princz.Outbox.Persistence.Npgsql/outbox-split.sql) and call `AddOutboxStorageLayout(OutboxStorageLayout.Split)`. See [Storage layouts](storage-layouts.md).

## Run a standalone dispatcher

Point the worker at the same database and layout as the producers. Register the same type IDs with `MessageTypeHelper.Add`. Call `AddOutboxProcessorBackgroundService()` only in the host that dispatches.

```csharp
// connection is the worker's open RabbitMQ.Client IConnection. listenDataSource is a direct connection, not PgBouncer
// in transaction mode.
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
builder.Services.AddOutboxListenNotify(listenDataSource); // here and in every producer process
```

Call `AddOutboxListenNotify` in every producer process as well, because the producers send the NOTIFY. Without it the dispatcher finds new messages only by its poll, every 5 s by default: p50 2,545 ms end to end against 4.5 ms with it (E7, Windows, small messages; [waking the dispatcher](../README.md#waking-the-dispatcher)).

There is no default publisher. Without one the host fails at startup only when its service provider is validated on build (the default in Development); otherwise it starts, dispatches nothing, and its workers log the error and try again. Register one `IOutboxSerializer`. A second registration through `AddSystemTextJsonSerializer` or `AddOutboxSerializers` throws; use `AddOutboxSerializers` to give a type its own serializer. The publisher's `Serializer` maps custom stored formats to a content type.

Create and bind the receiving queues before dispatch starts: an event published before its queue is bound never reaches it. Size the dispatch connection pool for `ConcurrentBatches` plus one connection for the retry lane. The [orders worker](../samples/Orders.Worker/Program.cs) shows an EF-backed worker, routing per type, disposal and LISTEN/NOTIFY.

| Publisher | When to use it |
| --- | --- |
| [RabbitMQ AMQP 0.9.1](guide.md#direct-rabbitmq-publishing) | Exchange and routing-key publishing with confirms. |
| [RabbitMQ AMQP 1.0](guide.md#publishing-over-amqp-10) | AMQP 1.0 publishing on RabbitMQ 4.0 or later. Per-type delay needs RabbitMQ 4.4 and quorum queues. |
| [Kafka with Confluent or Dekaf](guide.md#direct-kafka-and-nats-jetstream-publishing) | Topic publishing with the chosen Kafka client. |
| [NATS JetStream](guide.md#direct-kafka-and-nats-jetstream-publishing) | Subject publishing with JetStream acknowledgements. |
| [MassTransit or Wolverine](#masstransit-and-wolverine) | Publishing through a configured framework bus. |

## MassTransit and Wolverine

Choose a publishing path for each event.

- **Direct publisher with a wire format.** Configure `OutboxWireFormats` for the receiving framework and point it at its queue, topic or subject. The payload must be stored as JSON with no encoding.
- **Framework bus adapter.** Register `AddMassTransitOutboxPublisher()` or `AddWolverineOutboxPublisher(options => ...)` alongside the corresponding bus. The framework handles routing and serialization. Princz.Outbox still claims and dispatches its stored rows.

For a RabbitMQ queue that a MassTransit consumer reads, the direct setup uses the same formats instance in DI and in the publisher.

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

For a Wolverine queue, use `.Wolverine<OrderPlaced>(w => w.SendToQueue("order-placed"))` with the matching listener. The RabbitMQ publishers (AMQP 0.9.1 and 1.0) and both Kafka publishers support both families of wire format. The NATS publisher supports the Wolverine formats. See [Wire formats on Kafka and NATS](guide.md#wire-formats-on-kafka-and-nats).

The MassTransit adapter supports MassTransit 8.3.6 up to, not including, 9.0. The Wolverine adapter supports WolverineFx 6.59.1 up to, not including, 7.0, and publishes through Wolverine RabbitMQ endpoints. The direct path needs only the broker client and a receiver configured for the format.

For topology and compatibility rules, see [MassTransit and Wolverine consumers](guide.md#masstransit-and-wolverine-consumers), [Choosing how to publish to MassTransit consumers](guide.md#choosing-how-to-publish-to-masstransit-consumers) and [Publishing through a Wolverine bus](guide.md#publishing-through-a-wolverine-bus).

## Consume in an inbox transaction

- **MassTransit.** Register `AddInboxServices<TContext>()` or `AddNpgsqlInboxServices(dataSource)`, then derive the consumer from `InboxConsumer<T>`. Write business changes through the session's context or transaction. The [shipping sample](../samples/Shipping.Consumer) uses EF. The [billing sample](../samples/Billing.Service) uses Npgsql.
- **MassTransit, keeping `IConsumer<T>`.** Register `AddInboxServicesOnSharedContext<TContext>()` and add `InboxFilter<T>` to the consumer's message pipe with the consumer's ID. The consumer writes through the scoped `TContext`. EF only. See [A MassTransit filter instead of the base class](guide.md#a-masstransit-filter-instead-of-the-base-class).
- **Wolverine.** Call `UseHandlerInbox<TContext>()` from `Princz.Outbox.Inbox.Wolverine` in `UseWolverine`. The handlers stay plain Wolverine handlers and write through their context. EF only. See [Wolverine handlers](guide.md#wolverine-handlers).
- **Another transport.** Call `InboxProcessor.ProcessAsync` with the message ID and a stable consumer ID. Acknowledge the delivery when the processor returns, including when it skipped a duplicate.
- **Several deliveries at once.** Derive from `InboxBatchConsumer<T>` on MassTransit, or call `InboxProcessor.ProcessBatchAsync` elsewhere. One transaction claims every marker and commits them with the handler's writes. On MassTransit set the batch options as well: by default a group that does not fill waits up to 1 s, and one group runs at a time. See [Processing deliveries in groups](guide.md#processing-deliveries-in-groups). For RabbitMQ.Client, [RabbitMQ.Client in groups](guide.md#rabbitmqclient-in-groups) has a tested consumer loop.
- **Concurrency on RabbitMQ.Client.** `ConsumerDispatchConcurrency` defaults to 1, so one delivery runs at a time per channel. See the concurrency point in [Consumers on other transports](guide.md#consumers-on-other-transports).
- **An existing transaction.** Call `TryClaimInboxAsync` on an EF Core context or `NpgsqlInbox.TryClaimAsync` on an Npgsql transaction. Commit the marker with the handler's database writes.

Keep consumer IDs stable across deployments, so existing markers keep protecting the same handler. Keep the consumer's `InboxRetentionDuration` longer than the producer's `FailedRetentionDuration`, by the longest outage, retry and queue time you expect, or a replayed dead letter can be processed twice. See [Inbox transactions](guide.md#inbox-transactions) and [Consuming with the inbox](../README.md#consuming-with-the-inbox).
