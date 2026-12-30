# Wolverine Cheatsheet (decide fast)

## MassTransit → Wolverine
| MassTransit | Wolverine | Ch |
|---|---|---|
| `IConsumer<T>.Consume(ConsumeContext<T>)` | `Handle(T msg, ...)` convention method, method injection | 02, 17 |
| `ConsumeContext.Publish/Send` | return value (cascade) or `IMessageBus`/`IMessageContext` | 02, 06 |
| `IRequestClient<T>` | `bus.InvokeAsync<TResponse>(msg)` (default timeout 5 s) | 06, 17 |
| `UseMessageRetry(Interval/Incremental)` | `OnException<T>().RetryWithCooldown(...)`; Incremental(n,i,s) → `i, i+s, …, i+(n-1)s` | 07, 17 |
| `UseDelayedRedelivery` | `.ScheduleRetry(...)` (durable endpoint) | 07 |
| `IConsumer<Fault<T>>` | DLQ + notify action / `PublishFaultEvents()` | 17, 19 |
| `IConsumer<Batch<T>>` | `BatchMessagesOf<T>` + `Handle(T[])` | 07, 17 |
| `UseInMemoryOutbox` / EF outbox | cascading messages / durable PG outbox | 10, 11 |
| `PrefetchCount`, `ConcurrentMessageLimit` | listener prefetch, `MaximumParallelMessages`, `ListenerCount` | 08 |
| `MassTransitStateMachine` | `Saga` class + `TimeoutMessage` | 12 |
| `ITestHarness` | tracked sessions | 05 |
| `MessageData<T>` | claim check `[Blob]` / `ReadMessageDataFrom` | 13, 18 |

## Decision rules
- **Publishing from a handler** → return the message, don't inject the bus; sent only after success.
- **Guaranteed delivery** → Durable endpoints + PG storage; Buffered loses in-flight on crash; Inline bottlenecks.
- **No loss on publish** → publisher confirms AND confirmation tracking (both off by default).
- **Slow Rabbit listener** → default Inline = one at a time; raise `ListenerCount`/`ConsumerDispatchConcurrency` (`MaximumParallelMessages` ignored on Inline).
- **Local handler exists** → local routing wins, message never hits the broker; use `ConventionalLocalRoutingIsAdditive()` or explicit routing.
- **Poison message** → `Discard()` or `MoveToErrorQueue()`; never retry forever.
- **Ordering + parallelism** → partition by GroupId, never locks in handlers.
- **Batching** → only `Handle(T[])`; durable listener for no-loss.
- **Two DbContexts in one handler** → `[Transactional(typeof(Db))]`.
- **EF `EnableRetryOnFailure()`** → Lightweight transaction mode (Eager fails at startup).
- **Side effect after a durable write** → `AfterCommit`, not `After`.
- **Saga may receive late messages** → add `NotFound`; never `InvokeAsync` into the same saga from inside it.
- **MassTransit-fed queue** → `DefaultIncomingMessage<T>()` + `UseMassTransitInterop()` + `InteropFriendly` DLQ; no `AutoProvision` in prod (PRECONDITION_FAILED).
- **MT requester → Wolverine responder** → no fault reply; requester only times out.
- **Contract change** → optional members only, never `required` (STJ; rolling deploys drop messages).
- **Migration order** → consumers first, producers last; drop interop when no MT peer remains.
- **`InvalidServiceLocationException` (6.0)** → `AddScoped<I,T>()` or `AlwaysUseServiceLocationFor<T>()`; `RestoreV5Defaults()` only as a stopgap.
- **Handlers in another assembly** → `Discovery.IncludeAssembly` / `[assembly: WolverineModule]`.
- **Existing Minimal API + Asp.Versioning** → keep it, call `IMessageBus`; if adopting Wolverine.HTTP use the `AspVersioning` bridge, never with native `UseApiVersioning`.

## Thresholds & defaults
| Setting | Default / rule |
|---|---|
| Max parallel messages | max(ProcessorCount, 5) |
| Inline Rabbit prefetch | 100; Buffered/Durable: 2 × max parallel |
| `InvokeAsync` timeout | 5 s |
| `KeepAfterMessageHandling` (dup window) | 5 min |
| `DeduplicationWindow` | 24 h |
| DLQ expiration | 10 days (opt-in) |
| `InboxStaleTime` | > slowest handler + retries |
| RabbitMQ 4 quorum delivery limit | 20 → `DeliveryLimitForDurableQuorumQueues(-1)` |
| Envelope ids on K8s | `EnvelopeIdGeneration.GuidV7` |
| Npgsql for leader election | `Keepalive=30`, no transaction-pooling PgBouncer |
| Tracked session timeout | 5 s (includes first-use codegen) |
| Production codegen | `codegen write` + `TypeLoadMode.Static` |

## Smells
- `IMessageBus` injected everywhere → you're writing MassTransit in Wolverine; cascade instead.
- Retry rule order generic-first → specific rules never fire.
- Batch handler plus single handler for same type → single silently wins (`AssertNoBatchHandlerConflicts()`).
- `OnException` method on handler + retry policy → retries never run (method swallows).
