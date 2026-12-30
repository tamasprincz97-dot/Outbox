# Chapter 7: Error Handling, Batching, Ordering and Listener Modes

## Core Idea
Failures are handled by declarative rules (exception match + action chain), plus a per-endpoint circuit breaker. Throughput and ordering are governed by the listener's mode (Inline, NativeAck, BufferedInMemory, Durable), parallelism, and partitioning by group id. Replaces MassTransit `UseMessageRetry`/`UseCircuitBreaker`/`_error` queues/`PartitionKey` and `UseConcurrencyLimit`.

## Error Rules
A rule = scope (message type or global) + exception filter + action(s). Rules are evaluated in order (fall-through).

| Action | Fluent | Meaning |
|---|---|---|
| Retry | `RetryTimes(n)` | immediate inline retry |
| Retry w/ cooldown | `RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds())` | inline retries with waits |
| Requeue | `Requeue()` / `Requeue(2)` | back of the endpoint's line |
| Schedule retry | `ScheduleRetry(5.Seconds())`, `ScheduleRetryIndefinitely` | redelivery later (durable-safe) |
| Discard | `Discard()` | log and drop |
| Dead letter | `MoveToErrorQueue()` | default when retries exhaust |
| Pause listener | `Requeue().AndPauseProcessing(10.Minutes())`, `PauseThenRequeue(5.Seconds())` | stop the endpoint |
| Custom | `.And(async (_, ctx, _) => ...)`, `UserDefinedContinuation`, `CompensatingAction<T>`, `CustomActionIndefinitely` | arbitrary logic |

Chain with `.Then`: `OnException<SqlException>().RetryTimes(3).Then.ScheduleRetry(1.Minutes()).Then.MoveToErrorQueue()`.
Jitter (additive, never shortens): `.WithFullJitter()` [d,2d], `.WithBoundedJitter(0.25)`, `.WithExponentialJitter()`; one strategy per rule.

Scopes (in precedence): attributes on handler/message (`[RetryNow(typeof(SqlException),50,100,250)]`, `[ScheduleRetry]`, `[RequeueOn]`, `[MoveToErrorQueueOn]`, `[MaximumAttempts(2)]`), `public static void Configure(HandlerChain chain)` on the handler class, global `opts.Policies.OnException<T>()`, or an `IHandlerPolicy` over chains. Pick one style per codebase.
Filtering: `OnException<SocketException>(ex => ...)`, `.Or<T>()`, `.OrInner<T>()`.

```csharp
opts.Policies.OnException<TimeoutException>().ScheduleRetry(5.Seconds());
opts.Policies.OnException<ValidationException>().Discard();
opts.Policies.OnException<NpgsqlException>(e => e.IsTransient)
    .RetryWithCooldown(50.Milliseconds(), 250.Milliseconds(), 1.Seconds()).WithFullJitter()
    .Then.MoveToErrorQueue();
```
`OnException` convention method on a handler can return messages (`OutgoingMessages`) to publish a failure event and swallow the exception.
Under `InvokeAsync`, only Retry/RetryWithCooldown run automatically; custom actions opt in with `InvokeResult.Stop/TryAgain`.

## Sending Failures (outbound)
`opts.SendingFailure.OnException<T>()...` (global) or `.ConfigureSending(s => s.OnException<Exception>().Discard())` per subscriber; per-endpoint wins. Extra action `PauseSending(30.Seconds())`; `MessageTooLargeException` (Azure Service Bus). Unmatched failures fall back to retry + sender circuit breaker.

## Circuit Breaker (per listening endpoint)
```csharp
opts.ListenToRabbitQueue("incoming").CircuitBreaker(cb => {
    cb.MinimumThreshold = 10; cb.TrackingPeriod = 5.Minutes();
    cb.FailurePercentageThreshold = 10; cb.PauseTime = 1.Minutes();
    cb.Include<NpgsqlException>(); cb.Exclude<InvalidOperationException>(); });
```
No `Include` = every exception counts. Buffered (non-durable) local queues throw at startup if given a breaker (6.36); use `UseDurableInbox()`.

## Listener Modes
| Mode | Broker ack | Loss on crash | Parallelism | Partitioning |
|---|---|---|---|---|
| `ProcessInline()` | after handler success | none | `ListenerCount(n)` only | throws at startup |
| `ProcessInParallelWithNativeAcks()` (6.30) | after handler success | none (unacked redelivered) | `MaximumParallelMessages` | yes |
| `BufferedInMemory(new BufferingLimits(1000,500))` | at receipt | buffered msgs lost | `MaximumParallelMessages` | yes |
| `UseDurableInbox(...)` | after inbox insert | none | `MaximumParallelMessages` | yes |
- Default parallelism = max(ProcessorCount, 5). `Sequential()` = 1. `MaximumParallelMessages` is ignored (warns) on Inline.
- NativeAck: at-least-once; guarantee is no concurrent execution within a group, not strict order under failure. Rolling deploy measured 0 duplicates; hard kill ~ one duplicate per busy lane. Optional `WithInMemoryIdempotency(window, maxTracked)` (best-effort, not across restarts).
- Durable inbox keeps handled ids ~5 min for built-in dedup on message id.
- Back pressure: BufferingLimits stops/restarts the listener; NativeAck/Inline rely on broker prefetch.
- `ProcessInlineWhileDraining()` finishes already-received messages on graceful shutdown.

## Batching
```csharp
public static void Handle(Item[] items) { }     // only T[] supported
opts.BatchMessagesOf<Item>(b => { b.BatchSize = 500; b.TriggerTime = 1.Seconds();
                                  b.LocalExecutionQueueName = "items"; }).Sequential();
```
Do not also write `Handle(Item)` (it shadows the batch; startup warning; `opts.AssertNoBatchHandlerConflicts()` makes it an error) unless `MultipleHandlerBehavior.Separated` (batch goes to a `-batch` queue; several batch handlers allowed). Batches group by tenant. Only a durable listener is loss-proof: members stay `InBatch` until the batch succeeds; Inline/Buffered settle each message on absorption, so a crash loses the accumulating batch. Works with partitioning (6.25).

## Ordering and Partitioning
- **Partitioned sequential messaging**: messages with the same `GroupId` run sequentially, different groups in parallel.
  - Group id rules (fall-through, one global list; first match wins): `opts.MessagePartitioning.ByMessage<IOrderCommand>(x => x.OrderId)`, `UseInferredMessageGrouping()` (saga id, Marten stream id, `SequencedMessage.Order`), `ByTenantId()`, `ByPropertyNamed("StreamId","Id")`, `ByRule(IGroupingRule)`. Explicit `new DeliveryOptions{ GroupId = ".." }` or `.WithGroupId(..)` wins.
  - Local: `.PublishToPartitionedLocalMessaging("orders", 4, t => { t.MessagesImplementing<IOrderCommand>(); t.MaxDegreeOfParallelism = PartitionSlots.Five; })` (queues orders1..4). Use odd `PartitionSlots` for even spread.
  - Any listener: `.PartitionProcessingByGroupId(PartitionSlots.Seven)`; `ExemptFromPartitionedProcessing<T>()` frees high-volume unordered types.
  - Cluster-wide: `opts.MessagePartitioning.PublishToShardedRabbitQueues("letters", 4, t => ...)` or `GlobalPartitioned(t => t.UseShardedRabbitQueues("sequenced", 5))`; each shard queue has one exclusive listener node plus a companion local queue (`global-sequenced1`). Global partitioning forces durable endpoints.
  - `GroupId` maps to Azure Service Bus session id, SQS FIFO group id; propagate to Kafka key with `PartitionKey`.
- `ListenWithStrictOrdering()` = one node, one message at a time. `ExclusiveNodeWithParallelism(5)` = one node owns the queue, N in parallel (failover to another node). `ListenOnlyAtLeader()`.
- Monitoring a partitioned listener: compare `BusiestLaneCount` to `QueueCount / LaneCount`; a hot group id needs a better key, not more slots.

## Worked Example (payment listener)
```csharp
opts.MessagePartitioning.ByMessage<IAccountCommand>(x => x.AccountId);
opts.Policies.OnException<NpgsqlException>().RetryWithCooldown(100.Milliseconds(), 500.Milliseconds()).WithFullJitter()
    .Then.ScheduleRetry(30.Seconds());
opts.Policies.OnException<InvalidPaymentException>().MoveToErrorQueue();
opts.ListenToRabbitQueue("payments")
    .ProcessInParallelWithNativeAcks().PartitionProcessingByGroupId(PartitionSlots.Seven)
    .CircuitBreaker(cb => { cb.FailurePercentageThreshold = 20; cb.PauseTime = 1.Minutes(); });
```
Per-account ordering, no DB cost, no loss on crash, and dedup must still be handled in the handler.

## Anti-patterns
- Retrying forever on non-transient exceptions instead of `Discard`/`MoveToErrorQueue`.
- `ProcessInline()` plus `MaximumParallelMessages` for speed (ignored); use `ListenerCount`.
- Blocking locks in handlers instead of partitioning by group id.
- Batching behind a non-durable listener when messages are money.
- Mixing attribute and fluent rule styles everywhere.

## Key Takeaways
- Transient: cooldown/jitter then schedule; poison: discard or dead letter; dependency down: pause + circuit breaker.
- Mode choice is the durability/throughput decision; Inline is safest, Durable adds inbox cost, NativeAck is the no-DB middle.
- Ordering by key = group id + partition slots; strict global order = one exclusive listener.
- At-least-once everywhere except via durable inbox dedup; make handlers idempotent.

## Connects To
ch06 (InvokeAsync rules), ch08 (RabbitMQ prefetch, DLQ, quorum), ch09 (durable local queues, other transports).

## Source pages
- docs/guide/handlers/error-handling.md, handlers/batching.md
- docs/guide/messaging/sending-error-handling.md, listeners.md, partitioning.md, exclusive-node-processing.md
