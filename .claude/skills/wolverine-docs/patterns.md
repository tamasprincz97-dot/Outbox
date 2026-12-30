# Wolverine Patterns

## Pure-function handler + cascade
**When to use**: domain decisions you want unit-testable without mocks.
**How**: return messages, tuples or `OutgoingMessages` instead of injecting `IMessageBus`; split I/O into `LoadAsync`/`Validate` (compound handler).
**Trade-offs**: publish deferred until success; `Before`/`Validate` apply to every message on the class. (ch02, ch03)

## Durable-by-policy
**When to use**: payment flows where no message may be lost.
**How**: PostgreSQL message storage + `UseDurableInboxOnAllListeners()` + `UseDurableOutboxOnAllSendingEndpoints()` (+ `UseDurableLocalQueues()`), `AutoApplyTransactions()`.
**Trade-offs**: a DB write per message; leave ephemeral endpoints buffered. (ch10, ch11)

## Loss-proof publish
**When to use**: outbound payment events.
**How**: outbox + RabbitMQ `PublisherConfirmationsEnabled` + `PublisherConfirmationTrackingEnabled`.
**Trade-offs**: a broker round trip per publish. (ch08)

## Layered idempotency
**When to use**: at-least-once brokers, client retries.
**How**: inbox envelope id + `IdempotencyStyle.Eager` + `DeduplicationId` (`CompareByHash`); HTTP `[Deduplicated]`.
**Trade-offs**: extra tables, window sizing. (ch10, ch15)

## Classified error policy (transient failure ladder)
**When to use**: any production handler.
**How**: `OnException<Transient>().RetryWithCooldown(..).WithFullJitter().Then.ScheduleRetry(..).Then.MoveToErrorQueue()`; outage → `Requeue().AndPauseProcessing(..)` + `CircuitBreaker()`; invalid → `Discard()`. Most specific rules first.
**Trade-offs**: rules fall through in order; `ScheduleRetry` needs a durable endpoint. (ch03, ch07)

## DLQ + notify (replaces fault consumers)
**When to use**: MassTransit `IConsumer<Fault<T>>` that log/alert.
**How**: `.RetryWithCooldown(..).Then.MoveToErrorQueue()` plus a notify action (verify `.And(...)` after `MoveToErrorQueue`), or `OnException` method returning `OutgoingMessages`, or `PublishFaultEvents()`.
**Trade-offs**: no cross-service `Fault<T>` unless enabled; `OnException` method swallows the exception before retries. (ch17, ch19)

## Batching with safety
**When to use**: many small audit-style messages.
**How**: `BatchMessagesOf<T>(b => b.ProbeIndividuallyAfter(3))` behind a durable listener; only `Handle(T[])`, never also `Handle(T)` (`AssertNoBatchHandlerConflicts()`).
**Trade-offs**: latency up to `TriggerTime`; Inline/Buffered lose the batch on crash. (ch07, ch19)

## Per-key ordering with parallelism
**When to use**: per-payment / per-account sequencing.
**How**: `MessagePartitioning.ByMessage<T>(x => x.Id)` + listener `PartitionProcessingByGroupId(PartitionSlots.Seven)`; cluster-wide: `GlobalPartitioned(...)`.
**Trade-offs**: a hot key serializes its lane; global forces durable endpoints. (ch07)

## Saga with timeout
**When to use**: multi-step payment lifecycle.
**How**: `Saga` subclass; static `Start` returns `(saga, TimeoutMessage)`; `NotFound` for late messages; `IRevisioned` + retry on concurrency.
**Trade-offs**: no state-machine DSL; you code status guards. (ch12)

## Interop-first consumer migration
**When to use**: MassTransit producers/peers remain during rollout.
**How**: Wolverine listens on the existing queue with `DefaultIncomingMessage<T>().UseMassTransitInterop()` + `InteropFriendly` DLQ; publish to MT via `ToRabbitExchange("Ns:Type").UseMassTransitInterop()`. Consumers first, producers last.
**Trade-offs**: two retry/DLQ semantics during the window; MT requesters get no fault reply (timeout only). (ch18, ch19)

## Mediator from Minimal API
**When to use**: keep existing endpoints (Asp.Versioning, mTLS) and adopt Wolverine underneath.
**How**: `bus.InvokeAsync` inside the endpoint, or `MapPostToWolverine`; Wolverine.HTTP optional.
**Trade-offs**: you own outbox enrollment outside handlers (`IDbContextOutbox<T>`). (ch14, ch11)

## Hermetic test host
**When to use**: CI integration tests.
**How**: `DisableAllExternalWolverineTransports()` + `RunWolverineInSoloMode()` + `ClearAllWolverineStorageAsync()`; assert with `host.TrackActivity().Timeout(..).InvokeMessageAndWaitAsync(msg)`.
**Trade-offs**: real broker not exercised; 5 s default timeout includes first-use codegen. (ch05)

## Pre-generated code
**When to use**: production / Docker / AOT.
**How**: `dotnet run -- codegen write` in CI, `TypeLoadMode.Static`.
**Trade-offs**: regenerate whenever signatures or middleware change. (ch04)
