# Outbox Pilot — Phase B: Write Path (Canary Slice)

**Date:** 2026-06-13
**Repos:** `Outbox` (library, branch `feature/ef10-bump`), `batchqrservice` (branch `feature/outbox-pilot-phase-a`)
**Status:** Design approved — pending spec review → implementation plan
**Predecessor:** Phase A (additive outbox/inbox schema migration, 13-type registry, idempotent seeder) — done, both branches green, write path untouched.

## Goal

Replace direct message publishing with an **atomic** outbox write for a single canary message type (`NewBatchRequestPackageMessage`), proving the full pattern end-to-end before fanning out to the remaining types. "Atomic" means the outbox row is written inside the **same database transaction** as the business data, eliminating the current dual-write (today batchqr publishes *after* `SaveChanges`, in a separate transaction — a lost-message window).

## Decisions (locked during brainstorm)

1. **Atomicity model:** reorder produce-before-`SaveChanges` (true atomic). Producer buffers; the business `SaveChanges` flushes the outbox row in the same transaction.
2. **Type scope / rollout:** per-type routing + canary. `OutboxBackedMessageProducer` holds an allow-list of outbox-enabled types; listed types → outbox, everything else → direct publish (unchanged). Start with one type, grow the list one slice at a time.
3. **Canary type:** `NewBatchRequestPackageMessage` — single produce site (API `RequestController:132`), consumed inside batchqr's own QueueConsumer (we own both ends), low volume.
4. **Buffer dispatch:** add a small non-generic overload to the library interceptor (v1.1.1) so the producer routes generically off a `HashSet<Type>`, no per-type code.

## How it works (mechanism)

The library `OutboxSaveChangesInterceptor` is a **buffer-and-flush** interceptor:

- `AddPendingMessage(...)` stores the message in an `AsyncLocal` buffer.
- On the next `SavingChanges`/`SavingChangesAsync` of an `IOutboxDbContext` in that async flow, it serializes each buffered message via `IOutboxSerializer`, builds an `OutboxMessageEntity` (Id from `IOutboxMessageIdGenerator`, `TypeId` from `MessageTypeHelper.GetIdFromType`, `Content` = serialized bytes) and `Add`s it to the **same** `SaveChanges` → atomic with business data.
- On `SavedChanges` it clears the buffer; on `SaveChangesFailed` it detaches the added rows.

The existing `OutboxProcessor` (Phase C, not this slice) later republishes a stored row by `MessageTypeHelper.GetTypeFromId(TypeId)` → `IOutboxSerializer.Deserialize(Content, type)` → `IPublishEndpoint.Publish(obj, type)`. The consumer therefore receives the **identical MassTransit wire contract** as a direct publish.

Because the message round-trips through `IOutboxSerializer` for storage, that serializer must handle batchqr's `[MessagePackObject]` types — see Component 1.

## Components

### 1. `MessagePackOutboxSerializer : IOutboxSerializer` (batchqr, new)

The library ships only `MemoryPackOutboxSerializer` and `SystemTextJsonOutboxSerializer`; batchqr's message types are `[MessagePackObject]` with a custom resolver chain (Ulid, native DateTime, etc.). A thin adapter wraps `MessagePackSerializer.Serialize/Deserialize` with batchqr's existing `MessagePackSerializerOptions`. Registered as the `IOutboxSerializer` (overrides the library default). Result: **outbox storage contract == wire contract**, single serialization path.

Interface to implement:
```csharp
byte[] Serialize<T>(T payload);
void   Serialize<T>(T payload, IBufferWriter<byte> writer);
byte[] Serialize(object message, Type type);   // runtime type — used by interceptor
object? Deserialize(ReadOnlySpan<byte> data, Type type);
```

### 2. Library: non-generic `AddPendingMessage` overload (v1.1.1)

Add to `OutboxSaveChangesInterceptor`:
```csharp
public static void AddPendingMessage(Type messageType, object message)
```
Runtime-guards `message is IOutboxEvent` (preserves intent), then appends `OutboxPendingMessage(messageType, message)` to the buffer — same storage the generic overload uses. Bump library `Version` 1.1.0 → 1.1.1, re-pack to the local feed (later shared feed). No behavior change to existing callers.

### 3. `OutboxBackedMessageProducer : IMessageProducer` (batchqr, new)

Decorator over the real `MessageProducer` (which wraps MassTransit `IPublishEndpoint`). Holds `IReadOnlySet<Type> _outboxTypes` (the allow-list, seeded with `{ typeof(NewBatchRequestPackageMessage) }`).

```csharp
public void PublishMessage<T>(T message)
{
    if (message is IOutboxEvent && _outboxTypes.Contains(typeof(T)))
        OutboxSaveChangesInterceptor.AddPendingMessage(typeof(T), message); // buffer → atomic flush
    else
        _inner.PublishMessage(message);                                     // direct publish, unchanged
}
```

Non-listed types (incl. the external `CreateNotificationMessage`, which can't implement `IOutboxEvent`) fall through to direct publish. Rollout = add a `Type` to the set per slice.

### 4. `NewBatchRequestPackageMessage` implements `IOutboxEvent`

Add `Guid OutboxMessageId { get; init; }` with a **fresh, unused** `[Key(n)]` index. The producer fills it with `Guid.CreateVersion7()` if default. Additive MessagePack integer key → existing consumers skip unknown keys by default (**non-breaking**, but see Coordination). The id rides the wire now; it is consumed by the inbox in Phase D. The interceptor generates its own row Id independently — the two are decoupled in this phase.

### 5. Produce-site reorder (the atomic part)

Move the `NewBatchRequestPackageMessage` produce from `RequestController.cs:132` (after `SubmitBatchRequest` returns) **into** `BatchRequestService.SubmitBatchRequest`'s `executionStrategyUnitOfWork.ExecuteAsync(uow => …)` block, before the UoW `SaveChanges` (currently `BQRRequestDbService:204`). `PackageId` is available as `batchQrRequestContext.PackageId` before the write.

**Must be inside the `ExecuteAsync` lambda**: the execution strategy may retry the block on transient failure, and the `AsyncLocal` buffer clears on a successful `SaveChanges` / detaches on failure — buffering inside the retried block keeps produce and flush on the same transaction attempt. Remove the controller-level publish for this type.

Verify the UoW's `SaveChanges` runs on the `BatchQrDbContext` (which implements `IOutboxDbContext` via Phase A's `AddOutboxEntities()`), so the interceptor fires.

### 6. DI registration

In API + QueueConsumer:
- Register `OutboxSaveChangesInterceptor` and its deps: `IOutboxSerializer` (our `MessagePackOutboxSerializer`), `IOutboxMessageIdGenerator`, `TimeProvider`.
- Wire the interceptor into `BatchQrDbContext.DbContextConfiguration` (the `AddDbContextFactories(..., configureOptions: BatchQrDbContext.DbContextConfiguration)` hook) via `optionsBuilder.AddInterceptors(...)`. May require an overload that exposes `IServiceProvider` to resolve the interceptor instance.
- Swap `IMessageProducer` registration (API `Program.cs:247`, QueueConsumer `Program.cs:444`) to `OutboxBackedMessageProducer` wrapping the existing `MessageProducer`.

The `OutboxProcessor` / `OutboxBackgroundService` hosting and cleanup are **Phase C** — not registered here. This slice only writes rows.

## Testing (Testcontainers — PostgreSQL)

- **Atomic write:** submit a batch request → exactly **1** `outbox_messages` row in the same transaction, correct `TypeId`, `Content` deserializes (via `MessagePackOutboxSerializer`) to a `NewBatchRequestPackageMessage` equal to the produced one, `OutboxMessageId` populated.
- **Rollback atomicity:** force the business `SaveChanges` to throw → **0** outbox rows, no publish.
- **Routing:** publish a non-listed type (`CreateNotificationMessage`) → inner producer invoked (direct publish), **0** outbox rows.
- **Serializer parity:** `MessagePackOutboxSerializer` serialize→deserialize == original for the canary type (and a spot-check of types 2–12 to confirm the resolver chain covers them).
- **Library:** unit test the new non-generic `AddPendingMessage(Type, object)` overload (buffers; rejects non-`IOutboxEvent`).

## Out of scope (later phases)

- Phase C: `OutboxBackgroundService` + `OutboxProcessor` + `OutboxCleanupService` hosting, `OutboxOptions`.
- Phase D: inbox conversion (start `NewBatchRequestItemMessage`), consumer-side dedup on `OutboxMessageId`.
- Phase E: chaos/load verification, `AddMeter("Princz.Outbox")`.
- Migrating message types 2–12 (subsequent canary slices — add each `Type` to the allow-list + reorder its produce site).
- Handling the external `CreateNotificationMessage` (stays direct publish; wrapper deferred).

## Open coordination item

Confirm with the `NewBatchRequestPackageMessage` consumer team that adding a new MessagePack `[Key(n)]` is tolerated (additive — default MessagePack skips unknown keys) and **reserve the chosen key index** to avoid a future collision.

## Pre-merge dependencies (carried from Phase A)

- Publish `Princz.Outbox` (now 1.1.1) to the shared GitLab feed; drop the `LocalOutboxFeed` source from batchqr `nuget.config` (chip `task_a18e47e7`).
- Deploy ordering: migrate before QueueConsumer boots, else `OutboxMessageTypeSeeder.StartAsync` crash-loops.
