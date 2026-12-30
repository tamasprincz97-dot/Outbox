---
name: wolverine-docs
description: "Knowledge base built from the full Wolverine (WolverineFx, JasperFx) documentation at wolverinefx.net. Use when learning or writing Wolverine code: handlers, IMessageBus, cascading messages, error policies, RabbitMQ transport, durable inbox/outbox on PostgreSQL + EF Core, sagas, batching, Wolverine.HTTP, testing with tracked sessions, or converting MassTransit consumers, fault consumers, batch consumers and retries to Wolverine."
---

<!-- argument-hint: [topic, API name, chapter number, or a MassTransit type to map] -->

# Wolverine Documentation (WolverineFx 6.x)
**Source**: wolverinefx.net docs, github.com/JasperFx/wolverine `docs/` @ ccdf325 (2026-11-09) | **Pages**: 250 | **Chapters**: 19 | **Generated**: 2026-11-10

## How to Use This Skill

- **Topic** → find it in the Topic Index, read that chapter file before answering.
- **Exact API / option / code sample** → grep the raw pages: `docs/**/*.md` (VitePress source, code snippets inline) or the single-file `llms-full.txt` (each page starts with `url: /path.md`); `llms.txt` is the page index. Chapters are summaries; raw pages are the source of truth.
- Statements marked "verify" in chapters were not confirmed in the docs; check the raw page or the Wolverine source before relying on them.

---

## Core Mental Models

**Handlers are conventions, not interfaces.** Any public `Handle`/`Consume` (`HandleAsync`, `ConsumeAsync`) method on a `*Handler`/`*Consumer` class handles its first parameter's type. Dependencies are method-injected; Wolverine generates the glue code (codegen) at startup or ahead of time. Prefer static/pure handlers.

**Return messages, don't send them.** A handler's return value (single message, tuple, `IEnumerable`, `OutgoingMessages`) is a *cascading message*, published only after the handler (and its transaction) succeeds. This is Wolverine's built-in in-memory outbox and the cleanest replacement for MassTransit `context.Publish` inside consumers. Inject `IMessageBus` only when you must send mid-handler.

**Compound handler (A-Frame).** Split I/O from decisions: `LoadAsync` (fetch), `Validate`/`Before` (return `HandlerContinuation.Stop` or a ProblemDetails to abort), then a pure `Handle` that returns messages or side effects (`ISideEffect`, `Storage.Insert/Update/...`). Unit test `Handle` with no mocks.

**Three ways to send.** `InvokeAsync(msg)` runs inline now (mediator; `InvokeAsync<T>` = request/reply, replaces `IRequestClient<T>`). `SendAsync` requires a subscriber (throws otherwise). `PublishAsync` silently drops when nothing subscribes. `ScheduleAsync`/`DeliveryOptions` for delay, expiry, headers, tenant, GroupId.

**Listener mode decides your guarantees.**
- *Inline* — one at a time, broker ack after handling (RabbitMQ default).
- *Buffered* — in-memory queue, parallel, loses in-flight messages on crash.
- *Durable* — PostgreSQL inbox/outbox; survives crashes; dedup by envelope id for `KeepAfterMessageHandling` (5 min).
- *NativeAck* (`ProcessInParallelWithNativeAcks`) — parallel, ack held until success, no DB, at-least-once.
For payments: durable by policy — `UseDurableInboxOnAllListeners()`, `UseDurableOutboxOnAllSendingEndpoints()`, `AutoApplyTransactions()`.

**EF Core transactional middleware.** `AddDbContextWithWolverineIntegration<T>()` + `PersistMessagesWithPostgresql(...)` + `UseEntityFrameworkCoreTransactions()` + `AutoApplyTransactions()`: handlers that take a DbContext get `SaveChangesAsync` and the outbox flush in one transaction. Eager mode = explicit transaction (rollback, `ExecuteUpdate`); Lightweight = SaveChanges only (required with `EnableRetryOnFailure`). Outside handlers use `IDbContextOutbox<T>`.

**Error handling is policy, not try/catch.** `opts.OnException<T>()` (global, per chain, or `[RetryNow]`-style attributes) builds an action ladder: `RetryWithCooldown(...)` (+ `WithFullJitter()`) → `ScheduleRetry(...)` → `MoveToErrorQueue()`; outages: `Requeue().AndPauseProcessing(...)` + `CircuitBreaker()`; invalid: `Discard()`. Order specific rules before generic ones. `Fault<T>` events exist only with `PublishFaultEvents()`; the idiomatic replacement for fault consumers is DLQ + a notify action. DLQ is triaged via `IDeadLetters` (failure groups, replay).

**Batching and ordering.** `BatchMessagesOf<T>` → `Handle(T[])` (never also `Handle(T)`); `ProbeIndividuallyAfter(n)` isolates poison members; durable listener for no loss. Per-key order with parallelism: `MessagePartitioning.ByMessage<T>(x => x.Key)` + `PartitionProcessingByGroupId(PartitionSlots.Seven)`; cluster-wide `GlobalPartitioned`.

**RabbitMQ specifics.** `UseRabbitMq(...)`; `AutoProvision()` in dev, `ExternallyOwned()` when the identity can't declare; conventional routing (`UseConventionalRouting`) or explicit `PublishMessage<T>().ToRabbitExchange/Queue`, `ListenToRabbitQueue`. Turn on `PublisherConfirmationsEnabled` + `PublisherConfirmationTrackingEnabled` for no-loss publish. Quorum queues on RabbitMQ 4: `DeliveryLimitForDurableQuorumQueues(-1)`.

**Sagas are classes.** Subclass `Saga`; static `Start` creates it, `Handle` methods mutate it, `MarkCompleted()` deletes it, `NotFound` handles late messages, `TimeoutMessage` schedules timeouts, `IRevisioned` for optimistic concurrency. Storage: EF Core (if mapped), PostgreSQL lightweight, or Marten. No state-machine DSL — code the status guards yourself.

**Coexisting with MassTransit.** On a shared RabbitMQ, a Wolverine listener on an MT-fed queue needs `DefaultIncomingMessage<T>()` + `UseMassTransitInterop()` and `DeadLetterQueueMode.InteropFriendly`; publish to MT consumers with `ToRabbitExchange("Namespace:Type").UseMassTransitInterop()`. Migrate consumers first, producers last. MT requesters calling a Wolverine responder get no fault reply — only a timeout. Keep contracts STJ-compatible and never add `required` members.

**Wolverine 6 gotchas.** `ServiceLocationPolicy.NotAllowed` by default — lambda DI factories used by handlers throw at startup (use `AddScoped<I,T>()` / `AlwaysUseServiceLocationFor<T>()`). Set `EnvelopeIdGeneration.GuidV7` on Kubernetes. Production: `codegen write` + `TypeLoadMode.Static`. Handlers outside the entry assembly need `Discovery.IncludeAssembly`.

**Testing.** Unit-test pure handlers directly. Integration: `host.TrackActivity().Timeout(..).InvokeMessageAndWaitAsync(msg)` then assert on `session.Sent/Executed`; hermetic hosts via `DisableAllExternalWolverineTransports()` + `RunWolverineInSoloMode()`. Replaces MassTransit `ITestHarness`.

---

## Chapter Index

| # | Title | Key Frameworks |
|---|---|---|
| [ch01](chapters/ch01-philosophy-getting-started.md) | Philosophy & getting started | UseWolverine, IMessageBus, usage modes, method injection |
| [ch02](chapters/ch02-messages-handlers.md) | Messages & handlers | discovery, signatures, cascading, OutgoingMessages, sticky handlers |
| [ch03](chapters/ch03-middleware-errors.md) | Middleware, policies, side effects, errors | compound handlers, HandlerContinuation, ISideEffect, storage actions, Fault<T> |
| [ch04](chapters/ch04-runtime-codegen-diagnostics.md) | Runtime, codegen, diagnostics | endpoint modes, agents, TypeLoadMode, ServiceLocationPolicy, CLI, OTel, AOT |
| [ch05](chapters/ch05-testing-health.md) | Testing & health checks | tracked sessions, Solo mode, transport stubbing, health checks |
| [ch06](chapters/ch06-messaging-model.md) | Messaging model | Invoke/Send/Publish/Schedule, routing, DeliveryOptions, MessageIdentity, serialization |
| [ch07](chapters/ch07-errors-batching-ordering.md) | Errors, batching, ordering | error rules + jitter, circuit breaker, listener modes, BatchMessagesOf, partitioning |
| [ch08](chapters/ch08-rabbitmq.md) | RabbitMQ in depth | AutoProvision, conventional routing, prefetch, publisher confirms, DLQ, quorum |
| [ch09](chapters/ch09-transports-local-queues.md) | Local queues & transport comparison | local queues, ASB/SQS/Kafka/... table |
| [ch10](chapters/ch10-durable-messaging-model.md) | Durable messaging | inbox/outbox, DurabilityAgent, idempotency, dead letter storage, leader election |
| [ch11](chapters/ch11-postgresql-efcore-integration.md) | PostgreSQL + EF Core | AutoApplyTransactions, Eager/Lightweight, IDbContextOutbox, multi-tenancy |
| [ch12](chapters/ch12-sagas.md) | Sagas | Saga, Start/Handle/NotFound, TimeoutMessage, IRevisioned, MT state-machine mapping |
| [ch13](chapters/ch13-event-sourcing-claim-checks.md) | Event sourcing & claim checks | Marten/Polecat/Fisher, aggregate handler, [Blob] |
| [ch14](chapters/ch14-http-endpoint-model.md) | Wolverine.HTTP endpoints | MapWolverineEndpoints, verb attributes, compound endpoints, Map*ToWolverine |
| [ch15](chapters/ch15-http-cross-cutting.md) | HTTP cross-cutting | middleware, validation, ProblemDetails, [Deduplicated], versioning, auth, OpenAPI |
| [ch16](chapters/ch16-grpc.md) | gRPC | AddWolverineGrpc, code/proto-first, typed clients, error mapping |
| [ch17](chapters/ch17-wolverine-for-masstransit-users.md) | Wolverine for MassTransit users | concept mapping, retry conversion, shims, Fault<T> replacement |
| [ch18](chapters/ch18-masstransit-wire-interop-incremental-migration.md) | MassTransit wire interop & incremental migration | UseMassTransitInterop, DefaultIncomingMessage, InteropFriendly DLQ, phases |

## Topic Index
- **AfterCommit / After** → ch03
- **Aggregate handler workflow / Marten** → ch13
- **AutoApplyTransactions** → ch11
- **AutoProvision / ExternallyOwned** → ch08
- **Cascading messages / return values** → ch02
- **Circuit breaker** → ch03, ch07
- **Claim check / MessageData** → ch13, ch18
- **Codegen / TypeLoadMode** → ch04
- **Compound handlers / endpoints** → ch03, ch14
- **Dead letter queues / IDeadLetters** → ch07, ch08, ch10
- **DeliveryOptions / scheduling / expiration** → ch06
- **Discovery / handler conventions** → ch02
- **Durable inbox/outbox, DurabilityAgent** → ch10
- **EF Core integration, IDbContextOutbox** → ch11
- **EnvelopeIdGeneration.GuidV7** → ch04, ch17
- **Error handling / retries / jitter** → ch03, ch07, ch17
- **gRPC** → ch16
- **Health checks** → ch05
- **Idempotency / deduplication** → ch10, ch15
- **IMessageBus / InvokeAsync / request-reply** → ch01, ch06, ch17
- **Leader election / agents / Solo mode** → ch04, ch10
- **Listener modes (Inline/Buffered/Durable/NativeAck)** → ch04, ch07
- **Local queues** → ch09
- **MassTransit concept mapping** → ch01, ch17
- **MassTransit state machine → Saga** → ch12, ch17
- **Message versioning / MessageIdentity / IForwardsTo** → ch02, ch06
- **Middleware / policies** → ch03, ch15
- **Minimal API coexistence / Asp.Versioning** → ch14, ch15
- **Multi-tenancy** → ch08, ch11, ch15
- **OpenTelemetry / logging** → ch04
- **Partitioning / ordering / GroupId** → ch07
- **Prefetch / parallelism / ConsumerDispatchConcurrency** → ch08, ch17
- **Publisher confirms** → ch08
- **RabbitMQ** → ch08, ch18
- **Sagas / TimeoutMessage / NotFound** → ch12
- **Serialization** → ch02, ch06
- **ServiceLocationPolicy** → ch04, ch17
- **Testing / tracked sessions** → ch05, ch17
- **Transports comparison** → ch09
- **Validation / FluentValidation / ProblemDetails** → ch03, ch15
- **Wolverine.HTTP** → ch14, ch15

## Supporting Files
- [glossary.md](glossary.md) — key terms with definitions
- [patterns.md](patterns.md) — techniques with when/how/trade-offs
- [cheatsheet.md](cheatsheet.md) — MassTransit→Wolverine table, decision rules, defaults
- `docs/` — all 250 raw doc pages (markdown); `llms-full.txt` — the same docs as one file; `llms.txt` — page index

---

## Scope & Limits
