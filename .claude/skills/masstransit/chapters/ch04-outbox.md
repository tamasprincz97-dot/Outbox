# 4. Transactional and in-memory outbox

## Core idea

Use an outbox when the visibility of outgoing messages depends on business work succeeding. Choose the implementation by the producer boundary and the crash window you need to cover.

| Boundary | Mechanism | Design condition |
| --- | --- | --- |
| Consumer with safely replayable work | In-Memory Outbox | Outbound messages are buffered in the process until successful consumption |
| Consumer with transactional business writes | Transactional Consumer Outbox | Incoming MessageId tracking and outbound storage share the persistence boundary |
| API or service using scoped producers | Transactional Bus Outbox | Outgoing messages are persisted alongside application data and delivered by a hosted service |

## EF Core implementation

1. Register the intended `DbContext` and add `AddInboxStateEntity()`, `AddOutboxMessageEntity()`, and `AddOutboxStateEntity()` in its model configuration. Apply migrations and verify that the selected database lock provider matches the engine.
2. Register the outbox on the bus registration. Choose `UseBusOutbox()` for scoped producers outside consumers.
3. For consumers, attach `UseEntityFrameworkOutbox<TDbContext>(context)` to the intended receive endpoint or consumer/saga definition. Configure retry before the outbox when composing these endpoint filters.
4. Use the same scoped context for the business changes and outbox records. Save the unit of work. Verify separate-context and MultiBus APIs against the installed version.
5. Monitor delivery progress and inbox cleanup. Choose the duplicate detection window according to replay risk and storage cost. Make effects idempotent across that window and external side effects independently safe.

~~~csharp
x.AddEntityFrameworkOutbox<OrdersDbContext>(o =>
{
    o.UsePostgres();
    o.UseBusOutbox();
});
~~~

## Worked example

An API writes an order and publishes through the injected scoped `IPublishEndpoint` before saving the context. A crash after commit leaves the event in durable storage for the Bus Outbox delivery service. Test rollback and broker unavailability separately, then check that delivery resumes after recovery. A consumer using the In-Memory Outbox has a different failure window. It needs to reconstruct messages on replay if its durable business write committed before the process stopped.

## Failure modes

Watch for direct bus publishing that bypasses the scope, missing migrations, duplicate filters, a business write committed in a separate unit of work, and assumptions of global exactly-once side effects. For MongoDB, read the provider configuration and verify its transaction requirements. For Kafka, inspect the rider-specific section before assuming bus outbox behavior.

## Connects to

[Recovery](ch03-resilience.md) · [Saga persistence](ch05-sagas.md) · [Testing](ch09-testing.md)

## Source pages

See [chapter 4 in the source map](sources.md#chapter-4).
