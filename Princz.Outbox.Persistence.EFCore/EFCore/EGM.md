# EF Core Outbox Writer

## Overview
This directory lets an application write outbox messages with its ordinary `SaveChanges` call. The application buffers
events with `OutboxSaveChangesInterceptor.AddPendingMessage`. When an outbox-enabled context saves, the interceptor
serializes the buffered events and adds them as outbox rows to that save, so the rows and the business changes are
written together.

There are two ways to buffer. A context-bound message belongs to one `DbContext`. An ambient message belongs to the
current async flow and is taken by the next outbox-enabled context saved in that flow. A save attempt tracks which
messages the context claimed and which rows it added. Nested saves can replace an attempt before EF writes its rows.

## Interface
- `AddOutboxWriter(services, configure)` is a public extension that registers the singleton interceptor.
  [OutboxWriterServiceCollectionExtensions.cs:AddOutboxWriter]
- `UseOutbox(builder, serviceProvider)` is a public extension that attaches the registered interceptor to the options
  of one context. [OutboxWriterServiceCollectionExtensions.cs:UseOutbox]
- `OutboxWriterOptions` is public and sealed. `Serializer` sets an explicit serializer, where null uses the one from
  DI. `AddType<T>(id)` registers a message type id. [OutboxWriterServiceCollectionExtensions.cs:OutboxWriterOptions]
- `OutboxSaveChangesInterceptor` is public and sealed. It derives from `SaveChangesInterceptor` and implements
  `IDbTransactionInterceptor`. It can also be constructed directly and passed to `AddInterceptors`.
  [OutboxSaveChangesInterceptor.cs:OutboxSaveChangesInterceptor]
- The interceptor's constructor takes the serializer, a `TimeProvider`, and the optional `maxIdClockSkew` (null means 1
  minute), `maxIdAge` (null means only the fixed limit of 2020-01-01) and `notifier` (null means no signal). It does not
  read `OutboxOptions`. [OutboxSaveChangesInterceptor.cs:maxIdClockSkew]
- `AddPendingMessage(dbContext, message)` is public and static and buffers an event for one context. Prefer it when an
  async flow uses more than one context. [OutboxSaveChangesInterceptor.cs:AddPendingMessage]
- `AddPendingMessage(message)` is public and static and buffers an ambient event. Both forms also have an overload
  that takes the message type as a `Type`. [OutboxSaveChangesInterceptor.cs:AddPendingMessage]
- The public callback methods for saving, saved, canceled and committed events are called by EF Core, not by
  applications.
  [OutboxSaveChangesInterceptor.cs:TransactionCommittedAsync]

## Invariants

### Supported usage
These are caller obligations, not runtime checks. The interceptor takes a snapshot of pending events before building
outbox rows. EF can still write business changes made later without their events.
[OutboxSaveChangesInterceptor.cs:AddPendingMessages]

1. Enqueue all events for a save before `OutboxSaveChangesInterceptor.SavingChanges` or `SavingChangesAsync` runs.
   [OutboxSaveChangesInterceptor.cs:SavingChangesAsync]
2. Register domain-event interceptors before the outbox interceptor. `UseOutbox` adds the latter at the point of
   the call. [OutboxWriterServiceCollectionExtensions.cs:AddInterceptors]
3. Keep serializers and event property getters side-effect-free, including `OutboxMessageId` and `CorrelationId`.
   [OutboxSaveChangesInterceptor.cs:ValidateMessage] [OutboxSaveChangesInterceptor.cs:CreateRow]
4. Never start a nested `SaveChanges` or `SaveChangesAsync` from outbox serialization or change-tracking callbacks.
   [OutboxSaveChangesInterceptor.cs:ChangeTracker]
5. Never swallow a nested save failure. Propagate it so the enclosing operation cannot commit incomplete work.
   [OutboxSaveChangesInterceptor.cs:EnclosingSaves]

### Buffering and save lifecycle
- Each writing context needs `UseOutbox` or `AddInterceptors`. A context without the interceptor does not write its
  pending messages and reports no error. [OutboxWriterServiceCollectionExtensions.cs:UseOutbox]
- The context must implement `IOutboxDbContext`. A context-bound add throws `ArgumentException` otherwise, and the
  interceptor ignores a save on any other context. [OutboxSaveChangesInterceptor.cs:IOutboxDbContext]
- Every add requires an event that implements `IOutboxEvent`, has a non-empty `OutboxMessageId` and has exactly the
  declared type. Violations throw at the add. [OutboxSaveChangesInterceptor.cs:ValidateMessage]
- The id and the W3C trace parent of the current recorded `Activity` are read once, at the add, so a retried save
  writes the same values.
  [OutboxSaveChangesInterceptor.cs:ValidateMessage]
- The time in the id is checked at the save. It must lie between the later of 2020-01-01 UTC and now minus `maxIdAge`,
  and now plus `maxIdClockSkew` (1 minute by default). Otherwise the save throws `ArgumentException`.
  [OutboxSaveChangesInterceptor.cs:EnsureTimeOrdered]
- The message type must be registered in `MessageTypeHelper`, otherwise the save throws `InvalidOperationException`.
  [OutboxSaveChangesInterceptor.cs:GetIdFromType]
- When an unwritten attempt ends in failure or cancellation, its bound messages stay with the context, its ambient
  claims are released and its added rows are detached. [OutboxSaveChangesInterceptor.cs:FinishSave]
- A bad id timestamp, unregistered type or serialization error leaves the offending message pending. Until the cause
  is fixed it can fail every save on that context, or every outbox-enabled save in the flow for an ambient message.
  There is no remove operation. If the error is permanent, discard the context or end the affected flow.
  [OutboxSaveChangesInterceptor.cs:FinishSave]
- Failure handling uses the context's `SaveChangesFailed` event, not the interceptor override. The override misses
  concurrency exceptions. Handling both can count one failure twice and detach rows an enclosing save still needs.
  [OutboxSaveChangesInterceptor.cs:OnSaveChangesFailed] [OutboxSaveChangesInterceptor.cs:EnclosingSaves]
- A throw before EF's error handling starts (for example in a later interceptor's `SavingChanges` or in `DetectChanges`)
  leaves the attempt open. Register the outbox interceptor after interceptors that can throw in `SavingChanges`.
  Retry an open attempt on the same context; discarding it can leave ambient messages claimed and unavailable to
  other contexts. [OutboxSaveChangesInterceptor.cs:AddPendingMessages]
- A successful save consumes the buffered messages before an enclosing transaction commits. After a rollback, rebuild
  the unit of work and enqueue the messages again on a fresh context. [OutboxSaveChangesInterceptor.cs:FinishSave]
- On the same context, rollback does not reset EF's tracker. Normally the rows stay `Unchanged` and are not inserted
  again. With `acceptAllChangesOnSuccess: false` they stay `Added` until accepted, so saving again inserts them
  without another enqueue. Re-adding a tracked id conflicts in either mode; a new id can duplicate an `Added` row.
  [OutboxSaveChangesInterceptor.cs:EndSave]
- An ambient message is claimed by at most one save at a time and is consumed once.
  [OutboxSaveChangesInterceptor.cs:TryClaim]
- Ambient messages flow from a parent to its child flows, but a message added in a child flow is not visible to the
  parent. The links of the chain must stay immutable for this to hold. [OutboxSaveChangesInterceptor.cs:Previous]
- Keep `AttemptEntry` on the per-context state. A `SaveAttempt` must not hold the `DbContext` or an entry that
  reaches it: a claimed ambient message can keep the attempt alive after disposal, retaining the entire tracked
  graph. The collection test runs only in Release. [OutboxSaveChangesInterceptor.cs:AttemptEntry]
  [Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:StuckAttempt_OnADiscardedContext_DoesNotKeepTheContextAlive]
- A save counts as written only on evidence: the first outbox row is `Unchanged`, or `acceptAllChangesOnSuccess` was
  false and EF reports at least as many saved entities as the attempt added. [OutboxSaveChangesInterceptor.cs:EndSave]
- A save that an earlier interceptor answered writes no messages. Its one callback ends an open attempt only when EF
  has already written the rows of that attempt. [OutboxSaveChangesInterceptor.cs:NoteSuppressedSave]

### Replacing an open attempt
- A new save on the same context finishes an open attempt as saved if EF already accepted its rows. Otherwise it
  prepares replacement rows before it detaches any outer row or releases any claim. Preparation covers the bound
  messages and the ambient messages that are free or claimed by the outer attempt. [OutboxSaveChangesInterceptor.cs:PrepareRows]
- Preparation checks id times, serializes the payloads, resolves type ids and reads `CorrelationId`. An unregistered
  type, a throwing getter or a serialization error fails the nested save without undoing the outer attempt. If the
  caller catches the error, the outer save can still write its original rows. [OutboxSaveChangesInterceptor.cs:CreateRow]
  [Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:NestedSaveWhoseRowCannotBeBuilt_IsSwallowed_TheOuterSaveStillWritesItsOutboxRows]
- Duplicate ids fail preparation with `InvalidOperationException`. The check covers the candidate rows and tracked
  outbox entities, except for rows being replaced or deleted. [OutboxSaveChangesInterceptor.cs:ThrowDuplicateId]
- The replacement uses the prepared rows without a second serialization. It skips ambient messages another save has
  since claimed. A context-bound message added during preparation waits for the next save on that context.
  [OutboxSaveChangesInterceptor.cs:PreparedRow] [OutboxSaveChangesInterceptor.cs:AddPendingMessages]
  [Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:MessagesTakenOrAddedWhileTheNestedSavePreparesItsRows_AreWrittenOnce]
- If EF reports a nested failure after replacement, the rows stay tracked and the messages stay claimed while an
  enclosing save may still write them. Each such failure uses up one enclosing save. A missing callback can delay
  release until another save on the same context. [OutboxSaveChangesInterceptor.cs:EnclosingSaves]
- Pooled context cleanup is lazy. The first bound add or intercepted save with a new `ContextId` discards old bound
  messages and releases outstanding ambient claims. Until then, even on a read-only lease, those claims remain held.
  A new entry point must call `ResetForLease` before using state from a possibly different lease.
  [OutboxSaveChangesInterceptor.cs:ResetForLease]

### Save-time callbacks and nested save limits
- If a nested failure is swallowed, the outer save can write business entities added by the nested code without
  their events, particularly when there was no outer outbox attempt to replace.
  [OutboxSaveChangesInterceptor.cs:AddPendingMessages]
- A `ChangeTracker` handler can still throw during detachment (`StateChanged`) or tracking (`Tracking`, `Tracked`),
  after the outer attempt has ended. Swallowing that exception can lose the outer rows.
  [OutboxSaveChangesInterceptor.cs:ChangeTracker]
- A bound event added after the snapshot can be lost on disposal. An ambient addition inside an async callback
  can disappear when the caller's async flow is restored. [OutboxSaveChangesInterceptor.cs:SaveAttempt]
- With `acceptAllChangesOnSuccess: false`, saving again from `SavedChanges` can reinsert the rows EF left `Added`
  and fail with SQLSTATE 23505. A later suppressor that reports enough saved entities can also look like a real write.
  [OutboxSaveChangesInterceptor.cs:EndSave]
- In that same mode, if an interceptor throws from `SavedChanges` after the write, the failure callback has no
  saved count and the rows still look `Added`. The interceptor can release messages whose rows were written.
  Once the write commits, inserting the same ids again fails with SQLSTATE 23505.
  [OutboxSaveChangesInterceptor.cs:OnSaveChangesFailed] [OutboxSaveChangesInterceptor.cs:EndSave]

### Notification and registration
- The notifier is signalled right after a save when EF sees no transaction. Inside a transaction that EF sees, it is
  signalled only when the context that saved commits that transaction through EF.
  [OutboxSaveChangesInterceptor.cs:SignalOrDefer]
- Two cases have no timely signal, and their messages wait for the worker's poll. A shared `DbTransaction` that is
  committed outside EF or through another context sends none. A `TransactionScope` sends it at the save, before the
  scope commits. [OutboxSaveChangesInterceptor.cs:TransactionScope]
- An explicit `Serializer` must be the only non-keyed `IOutboxSerializer`. A different one makes `AddOutboxWriter`, or
  the later resolve of the interceptor, throw `InvalidOperationException`.
  [OutboxWriterServiceCollectionExtensions.cs:configuredSerializer]
- With `AddOutboxWriter`, when `OutboxOptions` is registered, the interceptor takes its id limits from it. Invalid
  limits throw `OptionsValidationException` when the interceptor is resolved.
  [OutboxWriterServiceCollectionExtensions.cs:ValidateWriterIdOptions]
- One id belongs to one type. Repeating the same pair in `AddType` is allowed, and a different pairing throws
  `InvalidOperationException`. [OutboxWriterServiceCollectionExtensions.cs:AddType]

## Side Effects
- A save adds `OutboxMessageEntity` rows to the context, and EF inserts them into the tables of the context's layout.
  See [Database](../Outbox/Database/EGM.md). This directory issues no SQL itself.
  [OutboxSaveChangesInterceptor.cs:OutboxMessageEntity]
- Ending an unwritten attempt detaches its added outbox rows, not application entities. [OutboxSaveChangesInterceptor.cs:Detached]
- The counter `outbox.messages_enqueued` grows by the number of messages when a save succeeds, which can be before the
  enclosing transaction commits or rolls back. [OutboxSaveChangesInterceptor.cs:MessagesEnqueued]
- `IOutboxNotifier.SignalNewMessages` is called as described above, if a notifier was given or, with `AddOutboxWriter`,
  is registered in DI. Its exceptions are swallowed and not logged.
  [OutboxSaveChangesInterceptor.cs:SignalNewMessages]
- The ambient messages live in a process-wide `AsyncLocal`, and the state of each context in a process-wide
  `ConditionalWeakTable`. All interceptor instances share both. [OutboxSaveChangesInterceptor.cs:ConditionalWeakTable]
- The state of a context is locked while messages are added, attempts start or end, and commits are reported.
  [OutboxSaveChangesInterceptor.cs:ContextPendingMessages]
- Each attempt subscribes to the context's `SavedChanges` and `SaveChangesFailed` events and unsubscribes when it
  ends. [OutboxSaveChangesInterceptor.cs:OnSaveChangesFailed]
- `AddOutboxWriter` registers the interceptor, `TimeProvider.System` and an explicit serializer as singletons, each
  only if it is not registered yet. [OutboxWriterServiceCollectionExtensions.cs:TryAddSingleton]
- `AddType` writes to the process-wide `MessageTypeHelper` registry at once, independent of the service collection.
  [OutboxWriterServiceCollectionExtensions.cs:MessageTypeHelper]

## Verification
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxInterceptorLifecycleTests|FullyQualifiedName~OutboxWriterRegistrationTests|FullyQualifiedName~OutboxWriterOptionsTests|FullyQualifiedName~OutboxWriterPerformanceContractTests|FullyQualifiedName~MessageIdentityTests|FullyQualifiedName~OutboxMessageIdTimeTests"`
- Full suite: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Run both from the repository root. They need Docker (Testcontainers).
