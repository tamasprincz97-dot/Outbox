# Chapter 17: Wolverine for MassTransit Users

## Core Idea
MassTransit is an "IHandler of T" framework: implement `IConsumer<T>`, inject through the constructor, and use `ConsumeContext<T>` for everything. Wolverine works by **convention**. A handler is any public `Handle`/`Consume` method whose first parameter is the message. Dependencies arrive as method parameters, and return values become outgoing ("cascading") messages. Wolverine generates the pipeline code at startup. You don't map a MassTransit concept 1:1 onto a Wolverine API. You map it onto a *policy*, a *return value*, or a *listener setting*.

## Frameworks Introduced
- **Shim interfaces** (`Wolverine.Shims.MassTransit`, in core WolverineFx). These are `IConsumer<T>`, `ConsumeContext<T>`, `IPublishEndpoint` and `ISendEndpointProvider`, and they delegate to `IMessageContext`/`IMessageBus`. `IConsumer<T>` extends `IWolverineHandler`, so the normal assembly scan discovers it. Use them for a mechanical first pass, then move to native handlers. They are **different types** from `MassTransit.ConsumeContext<T>`, so any signature in a shared package that takes MassTransit's type still has to change.
- **Error-handling policies**: `opts.Policies.OnException<T>()` or `opts.Policies.Failures.Handle<T>()`, then `RetryTimes`, `RetryWithCooldown`, `ScheduleRetry`, `Requeue`, `MoveToErrorQueue`, `Discard` and `.And(...)` custom actions. Rules fall through in order. You can scope them per handler (attributes, or `public static void Configure(HandlerChain chain)`), globally, or per chain policy.
- **Batch handlers**: `opts.BatchMessagesOf<T>(b => { b.BatchSize; b.TriggerTime; })` together with `Handle(T[] items)`.
- **Tracked sessions** for tests: `host.TrackActivity()...ExecuteAndWaitAsync(...)`, `InvokeMessageAndWaitAsync`, `SendMessageAndWaitAsync`, `StubAllExternalTransports()`.

## Key Concepts
- **Handler discovery**: no `AddConsumer<T>()` and no endpoint registration. Wolverine routes by message type, and a listener just says "read this queue".
- **Cascading messages**: return `T`, a tuple, or `OutgoingMessages`. Wolverine publishes them only *after* the handler succeeds. This replaces `UseInMemoryOutbox()`.
- **`IMessageBus` / `IMessageContext`**: `SendAsync` replaces `Send`, `PublishAsync` replaces `Publish`, and `InvokeAsync`/`InvokeAsync<T>` covers both in-process mediator calls and `IRequestClient<T>`. `IMessageContext` adds `Envelope`, `CorrelationId`, `RespondToSenderAsync`.
- **Envelope**: Wolverine's metadata wrapper (Id, CorrelationId, ConversationId, Attempts, ReplyUri, Headers, TenantId). It plays the role of MassTransit's `ConsumeContext` headers.
- **Dead letter queue**: the terminal state for a failed message. Wolverine has **no `Fault<T>` event**, so nothing gets published to subscribers when a handler fails.
- **Concrete message types only**: Wolverine does not route on interfaces or abstract types. Interface-published MassTransit contracts need `opts.Policies.RegisterInteropMessageAssembly(assembly)` while you migrate.
- **Service location policy**: Wolverine 6 defaults to `ServiceLocationPolicy.NotAllowed`. Lambda-factory registrations (`AddScoped<I>(sp => new X(...))`) used by a handler throw `InvalidServiceLocationException` at startup. Fix the registration or call `opts.CodeGeneration.AlwaysUseServiceLocationFor<T>()`. `opts.RestoreV5Defaults()` is a temporary escape hatch.
- **Envelope id generation**: the default is MassTransit's `NewId`, which can **duplicate** across Kubernetes pods that share network identity. On .NET 9+ set `opts.EnvelopeIdGeneration = EnvelopeIdGeneration.GuidV7`.

## Reference Tables

**Concept mapping**

| MassTransit | Wolverine | Notes |
|---|---|---|
| `IConsumer<T>.Consume(ConsumeContext<T>)` | `static Handle(T msg, deps...)` | Static, pure-function handlers are the recommended style |
| `x.AddConsumer<C>()` + `ReceiveEndpoint` | `opts.ListenToRabbitQueue("q")` | The handler isn't bound to the queue; routing is by type |
| `context.Publish(e)` | `return e;` or `bus.PublishAsync(e)` | Cascading is preferred because it's testable |
| `ISendEndpointProvider.Send` | `bus.SendAsync(cmd)` | |
| `IRequestClient<T>.GetResponse<R>` | `bus.InvokeAsync<R>(req)` | Remote request/reply works when routed to an endpoint |
| `context.RespondAsync(r)` | handler returns `r` | To a requester, the return value is the reply |
| `UseMessageRetry(Immediate(n))` | `.RetryTimes(n)` | Inline |
| `UseMessageRetry(Interval/Incremental)` | `.RetryWithCooldown(d1, d2, ...)` | Inline, holds the message |
| `UseDelayedRedelivery` | `.ScheduleRetry(d1, d2, ...)` | Message goes back via the scheduler |
| `UseInMemoryOutbox()` | default for cascading | The durable version is `UseDurableOutbox()` plus message storage |
| EF Core transactional outbox | `PersistMessagesWithPostgresql` + `UseEntityFrameworkCoreTransactions()` | Built in |
| `IConsumer<Fault<T>>` | `.MoveToErrorQueue().And(...)`, an `OnException` handler method, or a DLQ listener | See the anti-patterns |
| `IConsumer<Batch<T>>` + `BatchOptions` | `BatchMessagesOf<T>` + `Handle(T[])` | `MessageLimit` maps to `BatchSize`, `TimeLimit` to `TriggerTime` |
| `PrefetchCount` | `.PreFetchCount(n)` | RabbitMQ listener |
| `ConcurrentMessageLimit` / `UseConcurrentMessageLimit` | `.MaximumParallelMessages(n)` / `.Sequential()` | Ignored on `Inline` endpoints, which use `ListenerCount` |
| `SetQuorumQueue(n)` | `.QueueType(QueueType.quorum)` / `UseQuorumQueues()` | |
| `IFilter<T>` / `UseFilter` | `Before`/`After`/`Finally` middleware, `Policies.AddMiddleware<M>(chain => ...)` | Woven in at codegen, filterable per message type |
| `InitiatedBy<T>` / `Orchestrates<T>` / `InitiatedByOrOrchestrates<T>` | `Start(T)` / `Handle(T)` / `StartOrHandle(T)` on a `Saga` | `SetCompletedWhenFinalized()` maps to `MarkCompleted()` |
| `MassTransitStateMachine<T>` | rewrite as a `Saga` class | No automated path |
| `ITestHarness` (`Consumed.Any<T>`) | `TrackActivity()` sessions (`session.Executed/Sent.SingleMessage<T>()`) | |
| `MessageData<T>` | `[Blob]` + `mt.ReadMessageDataFrom(store)` | Read-only interop |

**Retry arithmetic.** MassTransit `Incremental(n, initial, step)` waits `initial + k*step` for k = 0..n-1. So `Incremental(3, 500ms, 500ms)` becomes `RetryWithCooldown(500.Milliseconds(), 1.Seconds(), 1500.Milliseconds())`.

## Mental Models
- Use **`RetryWithCooldown`** when MassTransit used `UseMessageRetry`: both retry in memory while the message stays unacked.
- Use **`ScheduleRetry`** for back-offs of minutes. It frees the listener slot, but it needs durable storage or native scheduling to survive a crash.
- Use **return values** when a handler emits messages. Inject `IMessageBus` only for conditional or looped sends.
- Use an **`OnException` method returning `OutgoingMessages`** when a failure should become a domain message *and the exception should be swallowed*. It runs in the catch block **before** any retry policy, so it switches retry off for that exception.
- Use **`.MoveToErrorQueue().And(async (runtime, ctx, ex) => ...)`** when you want "dead-letter plus notify". This is the closest match to "retry exhausted, then `Fault<T>` consumer". The docs' tip says to keep custom actions to publishing messages.
- Use **`ProbeIndividuallyAfter(n)`** (or `IsolateBatchMembers()`) when a MassTransit batch fault consumer re-processed members one at a time.

## Anti-patterns
- Translating every `IConsumer` into the shim and stopping there. You keep MassTransit-shaped code and miss method injection and cascading.
- Wrapping `IMessageBus` in a home-grown `IMessageProducer` abstraction for good. The Wolverine and MassTransit teams both advise against abstracting the bus.
- Mixing attribute and fluent error rules in one app.
- Declaring both `Handle(T)` and `BatchMessagesOf<T>` handlers. The direct handler silently shadows the batch handler. Wolverine logs a warning at startup, and `opts.AssertNoBatchHandlerConflicts()` turns that into an exception.
- Batching on a non-durable listener when losing messages is unacceptable. **Inline and Buffered endpoints settle members before the batch runs.** Only a durable inbox defers settlement. MassTransit kept the whole batch unacked until it finished.
- Expecting `Fault<T>` from Wolverine. Producers or monitoring that subscribe to faults get nothing.

## Code Examples
```csharp
// MassTransit: consumer + in-memory outbox + 3 incremental retries
// Wolverine: pure function, the cascade is published only on success
public static class UpdatePaymentStateHandler
{
    public static async Task<AuditPaymentTransitionMessage> Handle(
        UpdatePaymentStateMessage msg, IPaymentConsumerService svc, CancellationToken ct)
    {
        var transition = await svc.UpdateAsync(msg, ct);
        return transition; // cascaded after success
    }

    public static void Configure(HandlerChain chain) =>
        chain.OnException<NpgsqlException>()
             .RetryWithCooldown(500.Milliseconds(), 1.Seconds(), 1500.Milliseconds())
             .Then.MoveToErrorQueue();
}
```
```csharp
// Batch: MessageLimit=50, TimeLimit=1m, ConcurrencyLimit=4
opts.BatchMessagesOf<AuditPaymentTransitionMessage>(b =>
{
    b.BatchSize = 50;
    b.TriggerTime = 1.Minutes();
    b.ProbeIndividuallyAfter(attempts: 3); // replaces the per-item Fault<T> fallback
}).MaximumParallelMessages(4);

public static class AuditPaymentTransitionBatchHandler
{
    public static Task Handle(AuditPaymentTransitionMessage[] batch, IPaymentRequestDbService db, CancellationToken ct) => /* ... */;
}
```
```csharp
// Shim pass (step 1 only)
using Wolverine.Shims.MassTransit;
public class OrderConsumer : IConsumer<SubmitOrder>
{
    public async Task Consume(ConsumeContext<SubmitOrder> context)
    {
        await context.Publish(new OrderSubmitted { OrderId = context.Message.OrderId });
        await context.RespondAsync(new SubmitOrderResponse { Success = true });
    }
}
```

## Worked Example
A `UseMessageRetry(r => r.Incremental(5, 1s, 1s))` consumer with an `IConsumer<Fault<ReconciliationEventMessage>>` sibling that emails ops becomes three things:
1. A `ReconciliationEventMessageHandler.Handle(ReconciliationEventMessage, IReconciliationHandler, CancellationToken)`.
2. `chain.OnException<Exception>().RetryWithCooldown(1.Seconds(), 2.Seconds(), 3.Seconds(), 4.Seconds(), 5.Seconds()).Then.MoveToErrorQueue().And(async (_, ctx, ex) => await ctx.PublishAsync(BuildAlert(ctx.Envelope!, ex)))`. (The docs show `.And(...)` after `Discard()`. Check that it compiles after `MoveToErrorQueue()`.)
3. A RabbitMQ DLQ named the way ops already monitors it.

Tests then assert with `await host.InvokeMessageAndWaitAsync(msg)` and `session.Sent.SingleMessage<CreateNotificationMessage>()`.

## Key Takeaways
- No interfaces and no registration: routing is by type, and the listener only names a queue.
- Return values replace `context.Publish`, and they're outboxed by default.
- Retry is a policy, not middleware. Count the cooldowns to match MassTransit's `Incremental` timings.
- `Fault<T>` doesn't exist in Wolverine. Re-create its intent with DLQ plus `.And(...)`, an `OnException` handler method, or a DLQ consumer.
- Batching without a durable inbox is lossy. MassTransit batching wasn't.
- Wolverine 6 rejects opaque lambda DI registrations by default.

## Connects To
ch03/ch07 (error handling, batching), ch05 (tracked sessions), ch08 (RabbitMQ listeners), ch10/ch11 (durable inbox/outbox, EF Core), ch12 (sagas), ch18 (wire interop), ch19 (this codebase's plan).

## Source pages
- guide/migrating-to-wolverine.md
- guide/migration.md (6.0 `ServiceLocationPolicy`, `RestoreV5Defaults`)
- introduction/from-mediatr.md
- introduction/best-practices.md ("Avoid Abstracting Wolverine")
- guide/handlers/error-handling.md
- guide/handlers/batching.md
- guide/messaging/listeners.md
- guide/messages.md (Envelope ID Generation, serialization)
- guide/durability/claim-checks.md (Consuming MassTransit MessageData)
- guide/testing.md
