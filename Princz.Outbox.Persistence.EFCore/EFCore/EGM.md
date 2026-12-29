# EF Core Outbox Writer

## Overview
This directory lets an application write outbox messages with its ordinary `SaveChanges` call. The application buffers
events with `OutboxSaveChangesInterceptor.AddPendingMessage`. When an outbox-enabled context saves, the interceptor
serializes the buffered events and adds them as outbox rows to that save, so the rows and the business changes are
written together.

A newer call stages an event as a tracked row at once: `outbox.For(db).Stage(message)`. The save stores the row like any
other entity; the interceptor only wakes the dispatcher once it is committed. See
[Staged rows and their signal](#staged-rows-and-their-signal).

There are two ways to buffer. A context-bound message belongs to one `DbContext`. An ambient message belongs to the
current async flow and is taken by the next outbox-enabled context saved in that flow. A save attempt tracks which
messages the context claimed and which rows it added. Nested saves can replace an attempt before EF writes its rows.

## Interface
- `AddOutboxWriter(services, configure)` is a public extension that registers the singleton interceptor, and `IOutbox`
  with `TryAdd`. [OutboxWriterServiceCollectionExtensions.cs:AddOutboxWriter]
- `For(outbox, db)` is a public extension of `IOutbox`. It returns a `DbContextOutbox` for a context with `IOutboxDbContext`
  and an outbox interceptor, and throws otherwise. [DbContextOutbox.cs:For]
- `DbContextOutbox` is a public readonly struct. `Stage<T>(message)`, `Stage<T>(message, eventId)` and
  `Stage<T>(message, options)` add the message as a
  tracked `OutboxMessageEntity` and return its event id. An empty handle refuses every call, and so does a handle whose
  pooled context went back. [DbContextOutbox.cs:Stage]
- `UseOutbox(builder, serviceProvider)` is a public extension that attaches the registered interceptor to the options
  of one context. [OutboxWriterServiceCollectionExtensions.cs:UseOutbox]
- `UseCommitWithInsert(builder)` is a public extension, off unless called and independent of `UseOutbox`. It replaces
  EF's `IModificationCommandBatchFactory` with `CommitWithInsertBatchFactory`, which derives from Npgsql's
  provider-internal factory and batch. [OutboxWriterServiceCollectionExtensions.cs:UseCommitWithInsert]
- `OutboxWriterOptions` is public and sealed. `Serializer` sets an explicit serializer, where null uses the one from
  DI. `AddType<T>(id)` registers a message type id for any type; `AddPendingMessage` still takes only `IOutboxEvent`.
  [OutboxWriterServiceCollectionExtensions.cs:OutboxWriterOptions]
- `OutboxSaveChangesInterceptor` is public and sealed. It derives from `SaveChangesInterceptor` and implements
  `IDbTransactionInterceptor`. It can also be constructed directly and passed to `AddInterceptors`.
  [OutboxSaveChangesInterceptor.cs:OutboxSaveChangesInterceptor]
- The interceptor's constructor takes the serializer, a `TimeProvider`, and the optional `maxIdClockSkew` (null means 1
  minute), `maxIdAge` (null means only the fixed limit of 2020-01-01) and `notifier` (null means no signal). It does not
  read `OutboxOptions`. [OutboxSaveChangesInterceptor.cs:maxIdClockSkew]
- `AddPendingMessage(dbContext, message)` is public and static and buffers an event for one context. Prefer it: it
  throws on a context without the interceptor, and it cannot reach another context of the flow.
  [OutboxSaveChangesInterceptor.cs:AddPendingMessage]
- `AddPendingMessage(message)` is public and static and buffers an ambient event. It is obsolete (`OUTBOX001`), because an event
  is lost without an error when no context of the flow has the interceptor. Both forms also have an overload
  that takes the message type as a `Type`. [OutboxSaveChangesInterceptor.cs:AddPendingMessage]
- `EFCoreCheckedSave.SaveAndCommitAsync(context, transaction, ct)` is internal. The inbox session and the unit of work commit with
  it. It saves, throws when rows or events are left unsaved, sets a savepoint that an aborted transaction refuses, and lets EF
  commit. Nothing rolls back to that savepoint; Npgsql sends it together with the `COMMIT`. [EFCoreCheckedSave.cs:SaveAndCommitAsync]
- The public callback methods for saving, saved, canceled and committed events are called by EF Core, not by
  applications.
  [OutboxSaveChangesInterceptor.cs:TransactionCommittedAsync]

- `DropPendingMessages(dbContext)` is internal and static. The inbox session calls it when it ends without a commit: it drops
  the context's messages, removes the open attempt's event handlers and releases the ambient messages that attempt claimed.
  It does not use `FinishSave`, which keeps the messages for a retry. [OutboxSaveChangesInterceptor.cs:DropPendingMessages]
  [Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:DroppedAttempt_LeavesNoFailureHandlerOnTheContext]
- `AddStandaloneOutbox<TContext>()` registers `IStandaloneOutbox` on the database of a context. Each call takes `TContext` from
  a new scope, or from `IDbContextFactory<TContext>` when the scope has none, opens its connection through
  `IRelationalConnection`, so that no execution strategy wraps the error, and gives everything back. It refuses a context
  with an open connection. [OutboxWriterServiceCollectionExtensions.cs:AddStandaloneOutbox]
  [EFCoreStandaloneOutbox.cs:OpenAsync]
  [Princz.Outbox.Test/TestCases/StandaloneOutboxTests.cs:AContextThatOnlyAHandWrittenFactoryGives_Works_AndIsDisposed]

## Invariants

### Supported usage
These are caller obligations, not runtime checks. The interceptor takes the pending events when it runs, and again
after each round of building rows, so an event enqueued while the rows are built is written by the same save. An
ambient event enqueued then is moved to the context's own list, also when its round fails, so a retry on the same
context writes it. Only ambient events added after the newest one the save saw at its start are moved; an older one,
which another context's save may have released meanwhile, stays in the flow for that context. An event
enqueued after that, for example by a later interceptor, waits for the next save, while EF can write its business
changes now. [OutboxSaveChangesInterceptor.cs:AddPendingMessages] [OutboxSaveChangesInterceptor.cs:TakeAddedMessages]

1. Enqueue all events for a save before `OutboxSaveChangesInterceptor.SavingChanges` or `SavingChangesAsync` runs.
   [OutboxSaveChangesInterceptor.cs:SavingChangesAsync]
2. Register domain-event interceptors before the outbox interceptor. `UseOutbox` adds the latter at the point of
   the call. [OutboxWriterServiceCollectionExtensions.cs:AddInterceptors]
3. Keep serializers and event property getters side-effect-free, including `OutboxMessageId` and `CorrelationId`.
   [OutboxSaveChangesInterceptor.cs:ValidateMessage] [OutboxSaveChangesInterceptor.cs:CreateRow]
4. Never start a nested `SaveChanges` or `SaveChangesAsync` from outbox serialization or change-tracking callbacks.
   [OutboxSaveChangesInterceptor.cs:ChangeTracker]
5. Do not swallow a nested save failure. When one is swallowed and an event of the context is left without a row, the
   save around it fails instead of committing the business changes without the event. [OutboxSaveChangesInterceptor.cs:Block]

### Buffering and save lifecycle
- Each writing context needs `UseOutbox` or `AddInterceptors`. The first context-bound add on a context instance looks
  for an `OutboxSaveChangesInterceptor` in the context's options, then in EF's internal service provider, and throws
  `InvalidOperationException` without buffering the event when neither has one; the next add checks again. Once found,
  the context, also a pooled instance on later leases, is not checked again. An ambient add cannot check: a flow whose
  saves all run on contexts without the interceptor loses its ambient messages and reports no error. The check uses the
  context: the first bound add runs `OnConfiguring` and fixes the options, so the tenant or connection must be set before
  it, and it must not run at the same time as another first use of the context. Only an `OutboxSaveChangesInterceptor`
  attached to the context counts, not one that another interceptor calls.
  [OutboxSaveChangesInterceptor.cs:EnsureIntercepted] [OutboxWriterServiceCollectionExtensions.cs:UseOutbox]
  [Princz.Outbox.Test/TestCases/OutboxInterceptorPresenceTests.cs:ContextWithoutTheInterceptor_TheAddThrows_TheSaveStoresTheBusinessRowOnly_TheNextAddThrowsAgain]
  [Princz.Outbox.Test/TestCases/OutboxInterceptorPresenceTests.cs:ContextWithTheInterceptor_StoresTheEventWithTheBusinessRow]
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
- When an unwritten attempt ends in failure or cancellation and no save around it can still write it, the attempt is
  blocked. Its bound messages stay with the context and its ambient claims are released at once. One of its rows stays
  tracked as `Added` without content, or a row without content is added when none is tracked; the others are detached.
  [OutboxSaveChangesInterceptor.cs:Block]
- A save on a blocked context that would write other changes is refused by PostgreSQL (SQLSTATE 23502 on the
  `content` column) and rolled back. The interceptor then throws `InvalidOperationException`, whose inner exception is
  the cause of the block, or EF's exception when the block has none, such as a cancellation by EF. Any other database
  error keeps EF's exception. [OutboxSaveChangesInterceptor.cs:IsBlockingRowRefused]
  [Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:NestedSaveFailsAndIsSwallowed_TheOuterSaveWithoutAnEventFails_ThenARetryStoresOnce]
  [Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:UnrelatedDatabaseErrorOnABlockedContext_KeepsEFsException]
- The next save on the same context that reaches the interceptor ends the blocked attempt, detaches its row and builds
  a new attempt from the context-bound messages and the ambient messages visible in its own flow. An ambient message
  added and released in an async method that has returned is not visible to its caller's save. A new lease of a pooled
  context ends the block too.
  [OutboxSaveChangesInterceptor.cs:FinishSave]
  [Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:BlockedContext_OnPooledContext_NextLeaseIsClean]
- Building the rows runs application code, which may enqueue more events. They are built in further rounds, at most
  64. A save whose every round enqueues another event fails with `InvalidOperationException` and is blocked.
  [OutboxSaveChangesInterceptor.cs:MaxBuildRounds]
  [Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:EventEnqueuedEachTimeARowIsBuilt_FailsTheSaveAtTheRoundLimit]
- A `SaveChangesAsync` whose token is already canceled and that brings no event an open attempt does not cover throws
  before it ends or builds an attempt, so a nested one leaves the open attempt to the save around it. A save with such
  events checks the token before each round, and a cancellation there blocks the attempt. After the last round it
  leaves the token to EF, whose cancellation callback blocks the attempt. EF does not check the token of a save that an
  interceptor answered: that save returns, and its callback blocks the attempt.
  [Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:SaveCanceledBetweenRounds_ThenRetry_WritesEachEventOnce]
  [Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:NestedSaveWithACanceledToken_IsSwallowed_TheOuterSaveFailsOnlyForAnEventWithoutARow]
  [Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:SaveCanceledWhileItsLastRoundIsBuilt_IsBlocked_AnotherContextWritesTheAmbientEvent]
- A bad id timestamp, unregistered type or serialization error leaves the offending message pending. Until the cause
  is fixed it can fail every save on that context, or every outbox-enabled save in the flow for an ambient message.
  Applications have no remove operation. If the error is permanent, discard the context or end the affected flow. Only an EF
  Core inbox session that ends without a commit drops the messages of its context.
  [OutboxSaveChangesInterceptor.cs:Block] [OutboxSaveChangesInterceptor.cs:DropPendingMessages]
- Failure handling uses the context's `SaveChangesFailed` event, not the interceptor override. The override misses
  concurrency exceptions. Handling both can count one failure twice and detach rows an enclosing save still needs.
  [OutboxSaveChangesInterceptor.cs:OnSaveChangesFailed] [OutboxSaveChangesInterceptor.cs:EnclosingSaves]
- A throw before EF's error handling starts (for example in a later interceptor's `SavingChanges` or in `DetectChanges`)
  leaves the attempt open. Register the outbox interceptor after interceptors that can throw in `SavingChanges`.
  Retry an open attempt on the same context; discarding it can leave ambient messages claimed and unavailable to
  other contexts. A failure inside the interceptor itself (a row that cannot be built, a cancellation, a throwing
  `ChangeTracker` handler) blocks the attempt instead. [OutboxSaveChangesInterceptor.cs:AddPendingMessages]
- A successful save consumes the buffered messages before an enclosing transaction commits. After a rollback, rebuild
  the unit of work and enqueue the messages again on a fresh context. [OutboxSaveChangesInterceptor.cs:FinishSave]
- On the same context, rollback does not reset EF's tracker. Normally the rows stay `Unchanged` and are not inserted
  again. With `acceptAllChangesOnSuccess: false` they stay `Added` until accepted, so saving again inserts them
  without another enqueue. Re-adding a tracked id conflicts in either mode; a new id can duplicate an `Added` row.
  [OutboxSaveChangesInterceptor.cs:EndSave]
- Under a retrying execution strategy, `ExecuteInTransactionAsync` with `SaveChangesAsync(acceptAllChangesOnSuccess:
  false)` on one context and `AcceptAllChanges()` after success writes each row once, also after a failed first attempt,
  provided `verifySucceeded` reports a lost answer to `COMMIT` as committed. A later save of that context writes nothing.
  [Princz.Outbox.Test/TestCases/EFCoreRetryTests.cs:Interceptor_WithTheEventRowCheck_SavesOnce]
- An ambient message is claimed by at most one save at a time and is consumed once.
  [OutboxSaveChangesInterceptor.cs:TryClaim]
- Ambient messages flow from a parent to its child flows, but a message added in a child flow is not visible to the
  parent. The links of the chain must stay immutable for this to hold. [OutboxSaveChangesInterceptor.cs:Previous]
- Keep `AttemptEntry` on the per-context state. A `SaveAttempt` must not hold the `DbContext` or an entry that
  reaches it: a claimed ambient message can keep the attempt alive after disposal, retaining the entire tracked
  graph. The collection test runs only in Release. [OutboxSaveChangesInterceptor.cs:AttemptEntry]
  [Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:StuckAttempt_OnADiscardedContext_DoesNotKeepTheContextAlive]
- A save counts as written only on evidence: the first outbox row is `Unchanged`, or `acceptAllChangesOnSuccess` was
  false and EF reports at least as many saved entities as the attempt added. The callback that reports the count an
  earlier interceptor answered the attempt's save with is no evidence. [OutboxSaveChangesInterceptor.cs:EndSave]
  [Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:SaveAnsweredByAnEarlierInterceptorWithACountWithoutAcceptingChanges_KeepsTheEvent]
- A save that an earlier interceptor answered writes no messages. When every event of the context is covered by the
  open attempt, or there is none, the save is counted, and its one callback ends an open attempt only when EF has
  already written the rows of that attempt. When the context has events no open attempt covers (a nested save that
  brought its own, or a top-level save with events), the save builds an attempt like any other: it serializes those
  events and fails on one that cannot be built. Nothing writes its rows, so unless a save around it can, the attempt is
  blocked and its row stays tracked: `ChangeTracker.HasChanges()` is true after the save returns.
  [OutboxSaveChangesInterceptor.cs:CountSuppressedSave]
  [Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:NestedSaveAnsweredByAnEarlierInterceptor_TheOuterSaveFails_ThenARetryStoresOnce]
- A save with an attempt that an interceptor answered writes nothing, and its attempt is blocked like a failed one.
  [Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:SaveAnsweredByLaterInterceptor_KeepsAmbientAndBoundMessages]
- A blocked attempt never counts as written, even when the application accepts its rows.
  [OutboxSaveChangesInterceptor.cs:IsWritten]

### Replacing an open attempt
- A new save on the same context finishes an open attempt as saved if EF already accepted its rows. Otherwise it
  ends it as not written: it detaches its rows and releases its ambient claims, then builds one attempt from all
  pending messages, the ended attempt's included. A `StateChanged` handler that throws while the rows are detached
  blocks the open attempt. [OutboxSaveChangesInterceptor.cs:FinishSave] [OutboxSaveChangesInterceptor.cs:AddPendingMessages]
- Every save builds its rows in the same loop. It checks id times, serializes the payloads, resolves type ids and
  reads `CorrelationId`, then takes the messages enqueued meanwhile. Ambient messages another save has claimed are
  skipped. A duplicate id fails when EF tracks the row. [OutboxSaveChangesInterceptor.cs:CreateRow]
  [OutboxSaveChangesInterceptor.cs:TakeAddedMessages]
  [Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:MessagesClaimedOrAddedWhileTheNestedSaveBuildsItsRows_AreWrittenOnce]
- A nested save whose rows cannot be built (an unregistered type, a throwing getter, a serialization error, a
  duplicate id) fails and blocks its attempt. If the caller swallows the error, the save around it fails.
  [OutboxSaveChangesInterceptor.cs:Block]
  [Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:NestedSaveWhoseRowCannotBeBuilt_IsSwallowed_TheOuterSaveFails]
- If EF reports a nested failure after the replacement, while it replaced an open attempt that was not blocked or
  written, the rows stay tracked and the messages stay claimed: the save around it may still write them. Each such
  failure uses up one enclosing save, and the last one blocks the attempt. An attempt that replaced a blocked one, or
  none, has no enclosing save. Saves that an earlier interceptor answered while the replaced attempt was open still owe
  their callbacks, so each counts as an enclosing save too. A missing callback can delay the end until another save on
  the same context. [OutboxSaveChangesInterceptor.cs:EnclosingSaves]
  [Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:NestedFailureInsideAnAnsweredNestedSave_IsSwallowed_TheOuterSaveWritesEachEvent]
  [Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:NestedSavesFailAtEveryLevelAndAreSwallowed_TheOuterSaveStillWritesEachMessageOnce]
- Each save that may still write the rows keeps its own transaction and commit-time start. The replacement keeps those of
  the save it interrupted (`EnclosingSave`, one object per nested replacement, on the per-context state), and a nested
  failure that uses up an enclosing save puts them back, at any depth. So the save around a nested save that failed, was
  answered or was canceled signals and records for its own transaction: at once when it has none, at the end of its scope
  when it has one, and not after a rollback. A nested save that throws before EF's try reaches no callback and puts
  nothing back, so the callback of the save that wrote the rows reads the current transaction again and, when it differs
  from the recorded one, takes the start of the innermost enclosing save with that transaction. When no transaction is
  current, a recorded one that is still active stays: a blocking save in a scope without async flow ended on another
  thread. Limits: when the recorded one has ended and every enclosing save has one, it stays and the signal comes at once,
  inside the scope, and a save outside any transaction around a nested save in `Suppress` or a completed scope keeps the nested start. [OutboxSaveChangesInterceptor.cs:EnclosingSave]
  [OutboxSaveChangesInterceptor.cs:ReadOuterOfTheWritingSave]
  [Princz.Outbox.Test/TestCases/EFCoreRetryTests.cs:Interceptor_NestedSaveThatEndsWithoutWriting_TheSaveAroundItSignalsForItsOwnTransaction]
  [Princz.Outbox.Test/TestCases/EFCoreRetryTests.cs:Interceptor_BlockingSaveInAScopeWithoutAsyncFlow_BesideASaveWithoutTransaction_SignalsAfterTheCommitOnly]
  [Princz.Outbox.Test/TestCases/OutboxWriterPerformanceContractTests.cs:CommitDuration_AfterANestedSaveThatEndsWithoutWriting_IsTheOuterSaves]
- Pooled context cleanup is lazy. The first bound add or intercepted save with a new `ContextId` discards old bound
  messages and releases outstanding ambient claims. Until then, even on a read-only lease, those claims remain held.
  A new entry point must call `ResetForLease` before using state from a possibly different lease. `DropPendingMessages` does
  not need it, because it abandons the state of any lease.
  [OutboxSaveChangesInterceptor.cs:ResetForLease]

### Save-time callbacks and nested save limits
- A swallowed nested failure that leaves an event without a row fails the save around it, whether or not that save
  has events of its own, and inside a transaction that the application commits nothing is stored. With Npgsql 11 a
  completed `TransactionScope` then throws `TransactionAbortedException` when it ends; with Npgsql 10 it ends silently.
  [Princz.Outbox.Test/TestCases/OutboxInterceptorLifecycleTests.cs:NestedSaveFailsAndIsSwallowed_InATransactionThatIsCommitted_NothingIsStored]
- A nested save that fails before it reaches the outbox interceptor (in an earlier interceptor's `SavingChanges`) is
  not seen. Its events wait for the next save, and the save around it can write the nested code's business changes
  without them. [OutboxSaveChangesInterceptor.cs:AddPendingMessages]
- A `Tracking` handler that throws while the block adds its row leaves the attempt blocked without a refused row. A
  save around it can then write the context's other changes without these events.
  [OutboxSaveChangesInterceptor.cs:Block]
- A bound event added after its save took the events can be lost on disposal. An ambient addition inside an async callback
  can disappear when the caller's async flow is restored, and so can one in an async method whose save fails and whose
  caller saves again. [OutboxSaveChangesInterceptor.cs:SaveAttempt]
- With `acceptAllChangesOnSuccess: false`, saving again from `SavedChanges` can reinsert the rows EF left `Added`
  and fail with SQLSTATE 23505. A suppressor registered after the outbox interceptor that answers a save with an
  attempt and reports enough saved entities can also look like a real write.
  [OutboxSaveChangesInterceptor.cs:EndSave]
- In that same mode, if an interceptor throws from `SavedChanges` after the write, the failure callback has no
  saved count and the rows still look `Added`. The interceptor can release messages whose rows were written.
  Once the write commits, inserting the same ids again fails with SQLSTATE 23505.
  [OutboxSaveChangesInterceptor.cs:OnSaveChangesFailed] [OutboxSaveChangesInterceptor.cs:EndSave]

### Notification and registration
- The notifier is signalled right after a save when EF sees no transaction and the connection joined no
  System.Transactions transaction. Inside a transaction that EF sees, it is signalled only when the context that saved
  commits that transaction through EF. [OutboxSaveChangesInterceptor.cs:SignalOrDefer]
  [OutboxSaveChangesInterceptor.cs:SignalIfSavedIn]
- In a `TransactionScope`, or a System.Transactions transaction the context was enlisted in, the signal comes through the
  transaction's `TransactionCompleted` event, once for the transaction, for any number of saves, contexts and interceptors
  of one notifier. It comes for every end but `Aborted`, so also when the answer of the commit was lost (`InDoubt`), and
  never before the commit. The handler belongs to the notifier, one for each notifier in a process-wide
  `ConditionalWeakTable`, and is removed and added again under a lock on that handler, so two interceptors of one notifier,
  and two contexts that save at the same moment, add it once, and another notifier gets its own signal. It holds no context. The notifier is called inside a `Suppress` scope, because after an
  inner `RequiresNew` scope the outer one is current in the handler and a connection opened there would join it. The
  transaction is read from EF (`EnlistedTransaction`, else `CurrentAmbientTransaction`), not from `Transaction.Current`: a
  connection with `Enlist=false` stores its rows at the save, so it signals at the save. It is read when a save begins that
  can store an event or repeats a saved row, on the caller's thread, and kept on the context's state (`Outer`) until the
  save ends (a nested save that ends without writing puts back the one of the save around it, see above): a blocking wait on `SaveChangesAsync` in a `TransactionScope` without async flow ends the save on another
  thread, where no transaction is current. A new save reads it again, and a new lease clears it. Any other save does not
  read it. After `scope.Complete()`, while the scope is still open, `Transaction.Current` throws; the read catches only
  that exception and finds no transaction, so an empty save there returns 0. A save with an event there throws
  `InvalidOperationException` from EF's own connection when it enlists, inside EF's save, so EF's failure path ends the
  attempt as for any failure: the events stay pending for the context's next save, and a nested save there whose error is
  swallowed leaves the rows of the save around it, which stores its row and its event. A connection with `Enlist=false`
  joins no scope, so a save there stores its rows and signals at once. A transaction that is disposed before the save ends
  cannot take the handler (`ObjectDisposedException`); the save still succeeds and signals at once, because its rows may
  be committed and a needless wake costs one empty poll.
  [Princz.Outbox.Test/TestCases/EFCoreRetryTests.cs:Interceptor_EnlistedTransactionDisposedBeforeTheSaveEnds_SignalsAndTheSaveSucceeds]
  [Princz.Outbox.Test/TestCases/EFCoreRetryTests.cs:Interceptor_SaveAfterTheScopeIsComplete_ThrowsOnlyWithAnEnlistedEvent]
  [Princz.Outbox.Test/TestCases/EFCoreRetryTests.cs:Interceptor_NestedSaveInACompletedScope_LeavesTheOuterSaveWhole]
  [OutboxSaveChangesInterceptor.cs:CompletedSignal] [OutboxSaveChangesInterceptor.cs:AmbientOrEnlisted]
  [OutboxSaveChangesInterceptor.cs:Outer]
  [Princz.Outbox.Test/TestCases/EFCoreRetryTests.cs:Interceptor_InASystemTransaction_SignalsOnceAfterItsCommit]
  [Princz.Outbox.Test/TestCases/EFCoreRetryTests.cs:Interceptor_TwoInterceptorsInATransactionScope_SignalEachNotifierOnce]
  [Princz.Outbox.Test/TestCases/EFCoreRetryTests.cs:Interceptor_InAnInnerRequiresNewScope_SignalsOutsideTheOuterOne]
  [Princz.Outbox.Test/TestCases/EFCoreInDoubtSignalTests.cs:Interceptor_InATransactionThatEndsInDoubt_Signals]
  [Princz.Outbox.Test/TestCases/EFCoreRetryTests.cs:Interceptor_BlockingAsyncSaveInADefaultScope_SignalsOnlyAfterItsEnd]
- Known limit of a `TransactionScope` without async flow: an interceptor registered after the outbox interceptor that
  waits asynchronously in `SavingChangesAsync` makes EF open the connection on another thread, where no transaction is
  current, so the rows do not join the scope and are stored at the save. The signal still waits for the scope: it comes
  late after a commit and not at all after a rollback, and the poll finds the rows. Use
  `TransactionScopeAsyncFlowOption.Enabled`. [OutboxSaveChangesInterceptor.cs:Outer]
- A save that repeats a rolled-back one without a new message has no attempt. It is recognised when a save
  begins outside the transaction that holds the saved messages, that transaction ended without a commit that EF saw, and the
  context tracks an outbox row that is `Added`. The save then signals like a first save. Only such a save walks the tracked
  entities. Signalling at any next commit of the context instead is not enough: another commit between the
  rollback and the repeat would use the signal up. [OutboxSaveChangesInterceptor.cs:RepeatsSavedRow]
  [Princz.Outbox.Test/TestCases/EFCoreRetryTests.cs:Interceptor_SaveRepeatedAfterARollback_WakesOnceWhenTheEventIsStored]
- A save that counted as done but left its rows `Added` signals, and the next save still looks for the rows. EF's callbacks do
  not tell a save that keeps the rows on purpose (`acceptAllChangesOnSuccess: false`) from one that an interceptor registered
  later answered with a number above 0. So a wake may be needless there, but none is missed.
  [OutboxSaveChangesInterceptor.cs:RowsStillAdded]
  [Princz.Outbox.Test/TestCases/EFCoreRetryTests.cs:Interceptor_RepeatThatAnotherInterceptorAnswered_TheSaveThatWritesTheEventWakes]
- The interceptor must not keep a saved row or its entry, because that would keep the payload alive for as long as the context
  lives. [Princz.Outbox.Test/TestCases/EFCoreRetryTests.cs:Interceptor_SavedRowThatIsNoLongerTracked_IsNotKeptByTheNextSave]
- Two cases have no timely signal, and their messages wait for the worker's poll. A shared `DbTransaction` that is
  committed outside EF or through another context sends none, and neither does an EF commit whose answer was lost.
  [OutboxSaveChangesInterceptor.cs:SignalIfSavedIn]
- An explicit `Serializer` must be the only non-keyed `IOutboxSerializer`. A different one makes `AddOutboxWriter`, or
  the later resolve of the interceptor, throw `InvalidOperationException`.
  [OutboxWriterServiceCollectionExtensions.cs:configuredSerializer]
- With `AddOutboxWriter`, when `OutboxOptions` is registered, the interceptor takes its id limits from it. Invalid
  limits throw `OptionsValidationException` when the interceptor is resolved.
  [OutboxWriterServiceCollectionExtensions.cs:ValidateWriterIdOptions]
- One id belongs to one type. Repeating the same pair in `AddType` is allowed, and a different pairing throws
  `InvalidOperationException`. [OutboxWriterServiceCollectionExtensions.cs:AddType]

### Staged rows and their signal
The rule is Q5 of `docs/design/2026-12-26-adoption-questions-q5-q30.md`. [OutboxSaveChangesInterceptor.Stage.cs]
- `Stage` reads the content, the trace and the correlation id at the call. The runtime type of the message decides the type id
  and the serializer, and must be registered; `Serialize<T>` is used only when `T` is that type. It refuses an event id that
  the context already holds, as a tracked row or as an unsaved `AddPendingMessage` entry, before it adds the row, so the
  context stays usable. [OutboxSaveChangesInterceptor.Stage.cs:Stage]
- `FindInterceptor` allocates nothing: it runs at the first add or stage on each context, so once a message with a new
  context per request. [OutboxSaveChangesInterceptor.cs:FindInterceptor]
- `For(db)` and `Stage` take the context's `StagedRows` lock; the first look for the interceptor is made under it, because EF
  sets up a new context without a lock. Parallel `Stage` calls on one context are safe with each other, not beside other
  work on the context. [OutboxSaveChangesInterceptor.Stage.cs:StagedRowsOf]
- The list beside the context decides only about the signal and `outbox.messages_enqueued`, never about what is stored. Each
  listed row has one flag, "signal open", which `Stage` opens. The rows are looked at at the start of a save, after it, and
  when it fails or is canceled, by id with `Local.FindEntry` and change detection off; only the same row object counts. Not
  found: forgotten. `Added` at a start: opened. `Unchanged` and open: closed, and a signal is due. Rows still `Added` after a
  save count only when no earlier interceptor answered it and it returned at least their number.
  [OutboxSaveChangesInterceptor.Stage.cs:LookAtStaged]
- A due signal is given at once without a transaction. In a `DbTransaction` it is kept for that object in a process-wide
  table, for every context and interceptor, given at its commit and dropped at a rollback or a new start of the same object.
  In a System.Transactions transaction it uses the `TransactionCompleted` handler of the notifier described below. The
  transaction is read when the save begins, or at its end when its first row was staged after that. A nested save that ends
  gives the save around it its own transaction back. One that throws before EF's own work gets no callback, so the save
  around it can then signal by the nested save's transaction: too early, or not until the next poll.
  [OutboxSaveChangesInterceptor.Stage.cs:GiveStagedSignal]
- A save that holds staged rows is refused when `AutoTransactionBehavior` is `Never` and there is no explicit, enlisted or
  ambient transaction, before EF writes anything. Such a save without staged rows is marked, on every context with the
  interceptor, and `Stage` throws while it runs: a later interceptor cannot add an event that would commit apart. After a
  save that threw before EF's own work the mark can stay; `Stage` then works again inside a transaction or after the context
  is replaced. [OutboxSaveChangesInterceptor.Stage.cs:StartStagedSave] [OutboxSaveChangesInterceptor.Stage.cs:Stage]
- `outbox.commit_duration` gets one value for a save that EF committed itself and that stored a staged row, from the start of
  the save. A save that also writes `AddPendingMessage` events records only theirs. No value when the context staged its
  first row while the save ran. [OutboxSaveChangesInterceptor.Stage.cs:LookAtStaged]
- `outbox.messages_enqueued` counts a staged row when its signal becomes due, so a needless signal counts it too.
  [OutboxSaveChangesInterceptor.Stage.cs:GiveStagedSignal]
- What the rule does not see is listed in Q5: a needless wake in eight cases, a late signal in three, and none when the
  transaction belongs to a context without the outbox interceptor. `StageWakeRuleTests` pins all twelve.

### One round trip for insert-only saves
- With `UseCommitWithInsert`, a batch whose every command inserts reports that it needs no transaction, so EF sends it
  without `BEGIN` and `COMMIT`. PostgreSQL runs a batch with one Sync as one implicit transaction: a refused row leaves
  nothing of the save stored, and the interceptor keeps its events for the next save.
  [OutboxWriterServiceCollectionExtensions.cs:RequiresTransaction]
  [Princz.Outbox.Test/TestCases/EFCoreCommitWithInsertTests.cs:InsertOnlySave_StartsATransactionOnlyWithoutTheOption]
  [Princz.Outbox.Test/TestCases/EFCoreCommitWithInsertTests.cs:RefusedRow_StoresNothing_ThenACorrectedSaveOnTheSameContextStoresTheEventsOnce]
- A batch with an update or a delete keeps EF's transaction, because EF checks their row counts after the batch.
  [OutboxWriterServiceCollectionExtensions.cs:RequiresTransaction]
  [Princz.Outbox.Test/TestCases/EFCoreCommitWithInsertTests.cs:UpdateOrDeleteBesideInserts_UsesATransaction_AndAConflictStoresNothing]
- EF itself keeps its transaction for several batches, an explicit or ambient transaction and
  `AutoTransactionBehavior.Always`. Under a retrying strategy, the save's own or a caller's `ExecutionStrategy.Current`,
  the factory builds Npgsql's own batch. [OutboxWriterServiceCollectionExtensions.cs:Create]
  [Princz.Outbox.Test/TestCases/EFCoreCommitWithInsertTests.cs:MoreCommandsThanOneBatch_ALaterBatchFails_StoresNothing]
  [Princz.Outbox.Test/TestCases/EFCoreCommitWithInsertTests.cs:EnclosingTransaction_BehavesAsWithoutTheOption]
  [Princz.Outbox.Test/TestCases/EFCoreCommitWithInsertTests.cs:RetryingStrategy_KeepsEFsTransaction]
- The notifier is signalled once, after the rows are visible to other connections, and a blocked context still stores
  nothing.
  [Princz.Outbox.Test/TestCases/EFCoreCommitWithInsertTests.cs:Notifier_IsSignalledOnce_AfterTheRowsAreVisibleToAnotherConnection]
  [Princz.Outbox.Test/TestCases/EFCoreCommitWithInsertTests.cs:BlockedContext_OuterInsertOnlySave_StoresNothing]
- A lone update or delete keeps Npgsql's own decision, which starts no transaction.
  [OutboxWriterServiceCollectionExtensions.cs:RequiresTransaction]
  [Princz.Outbox.Test/TestCases/EFCoreCommitWithInsertTests.cs:LoneUpdateOrDelete_StartsNoTransaction]
- A retrying strategy that does not derive from `ExecutionStrategy` sets no `ExecutionStrategy.Current`; the context's
  own strategy still keeps EF's transaction. [OutboxWriterServiceCollectionExtensions.cs:Create]
  [Princz.Outbox.Test/TestCases/EFCoreCommitWithInsertTests.cs:RetryingStrategyOfItsOwnType_KeepsEFsTransaction]
- Known limits: PostgreSQL has committed before EF reads the results, so any error raised after that (an insert that a
  `BEFORE INSERT` trigger drops, reported as `DbUpdateConcurrencyException`, a generated value EF cannot read, a command
  interceptor that throws) fails the save with its rows stored, and a connection lost after the batch was sent leaves
  the outcome unknown. The interceptor keeps the events, so the next save on the same context fails with a unique
  violation instead of writing them once. A provider update can break the derived internal types.
  [Princz.Outbox.Test/TestCases/EFCoreCommitWithInsertTests.cs:ConnectionLostWhileTheBatchWaitsForALock_CallerFails_TheRowsCommitOnlyWithTheOption]
  [Princz.Outbox.Test/TestCases/EFCoreCommitWithInsertTests.cs:TriggerThatDropsARow_RollsBackOnlyWithoutTheOption]
  [Princz.Outbox.Test/TestCases/EFCoreCommitWithInsertTests.cs:CommandInterceptorThrowsAfterTheBatch_TheRowsCommitOnlyWithTheOption]

## Side Effects
- A save adds `OutboxMessageEntity` rows to the context, and EF inserts them into the tables of the context's layout.
  See [Database](../Outbox/Database/EGM.md). This directory issues no SQL itself.
  [OutboxSaveChangesInterceptor.cs:OutboxMessageEntity]
- Ending an unwritten attempt detaches its added outbox rows, not application entities. A blocked attempt keeps one row
  tracked as `Added` without content, or adds one, until the context's next save or lease.
  [OutboxSaveChangesInterceptor.cs:Detached] [OutboxSaveChangesInterceptor.cs:Block]
- The counter `outbox.messages_enqueued` grows by the number of messages when a save succeeds, which can be before the
  enclosing transaction commits or rolls back. [OutboxSaveChangesInterceptor.cs:MessagesEnqueued]
- `outbox.commit_duration` records, for a save with messages that EF committed itself (no current transaction, no
  `TransactionScope` or enlisted transaction that its connection joined when the save began), the time from the start of the interceptor's SavingChanges work to the
  end of the save, which includes the wait for a pooled connection when EF opens the connection for the save. A save
  inside a transaction of the application records nothing, and so does a failed, canceled or blocked save. The start is
  kept on the per-context state (`SaveStarted`), not on `SaveAttempt`, so the attempt keeps its size; it is set when an
  attempt opens, so a nested save that writes the rows reports from its own start, and a new lease clears it. When a
  nested save ends without writing and the save around it writes the rows, that save's own start and transaction are back,
  so the value covers that save, and nothing is recorded when it runs inside a transaction.
  [OutboxSaveChangesInterceptor.cs:SaveStarted] [OutboxSaveChangesInterceptor.cs:FinishSave]
- `IOutboxNotifier.SignalNewMessages` is called as described above, if a notifier was given or, with `AddOutboxWriter`,
  is registered in DI. Its exceptions are swallowed and not logged.
  [OutboxSaveChangesInterceptor.cs:SignalNewMessages]
- The ambient messages live in a process-wide `AsyncLocal`, and the state of each context in a process-wide
  `ConditionalWeakTable`, and so does the handler of each notifier. All interceptor instances share them.
  [OutboxSaveChangesInterceptor.cs:ConditionalWeakTable]
- The state of a context is locked while messages are added, attempts start or end, and commits are reported.
  [OutboxSaveChangesInterceptor.cs:ContextPendingMessages]
- Each attempt subscribes to the context's `SavedChanges` and `SaveChangesFailed` events and unsubscribes when it
  ends. [OutboxSaveChangesInterceptor.cs:OnSaveChangesFailed]
- `AddOutboxWriter` registers the interceptor, `TimeProvider.System` and an explicit serializer as singletons, each
  only if it is not registered yet. [OutboxWriterServiceCollectionExtensions.cs:TryAddSingleton]
- Staged rows add one `StagedRows` object to a process-wide `ConditionalWeakTable` per context, and one `StagedRow` per
  event. A context that never staged pays one table lookup per save and per commit. Saved rows stay tracked, as with
  `AddPendingMessage`. [OutboxSaveChangesInterceptor.Stage.cs:Staged]
- `AddType` writes to the process-wide `MessageTypeHelper` registry at once, independent of the service collection.
  [OutboxWriterServiceCollectionExtensions.cs:MessageTypeHelper]

## Verification
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxInterceptorLifecycleTests|FullyQualifiedName~OutboxInterceptorPresenceTests|FullyQualifiedName~OutboxWriterRegistrationTests|FullyQualifiedName~OutboxWriterOptionsTests|FullyQualifiedName~OutboxWriterPerformanceContractTests|FullyQualifiedName~MessageIdentityTests|FullyQualifiedName~OutboxMessageIdTimeTests|FullyQualifiedName~EFCoreCommitWithInsertTests|FullyQualifiedName~StageWakeRuleTests|FullyQualifiedName~DbContextOutboxTests"`
- Full suite: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Run both from the repository root. They need Docker (Testcontainers).
