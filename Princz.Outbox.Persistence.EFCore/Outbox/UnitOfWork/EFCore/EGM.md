# EF Core Outbox Unit of Work

## Overview
This directory holds the EF Core implementation of `IOutboxUnitOfWork` and its provider. A unit of work pairs a
`DbContext` with an open transaction. Messages added to it are serialized into a pooled buffer of the Npgsql Array
writer, not tracked by the context. `CommitAsync` inserts the messages with one array insert on the context's
connection and transaction, saves the context's changes, and then commits the transaction.

Use it when the application wants an explicit unit that owns its context. An application that calls `SaveChanges` on
its own context uses the [SaveChanges interceptor](../../../EFCore/EGM.md) instead. This package has no service
registration for the provider, so the application constructs or registers it itself.

## Interface
- `EFCoreOutboxUnitOfWorkProvider<T>` is public and sealed, implements `IOutboxUnitOfWorkProvider`, and requires
  `T : DbContext, IOutboxDbContext`. It takes an `IDbContextFactory<T>`, an `IOutboxSerializer`, a `TimeProvider`, an
  optional `IOutboxNotifier` and the optional id limits `maxIdClockSkew` and `maxIdAge`.
  [EFCoreOutboxUnitOfWorkProvider.cs:EFCoreOutboxUnitOfWorkProvider]
- `CreateUnitOfWorkAsync(ct)` creates a context, begins a transaction and returns a unit that uses the provider's
  serializer, clock, notifier and id limits. [EFCoreOutboxUnitOfWorkProvider.cs:CreateUnitOfWorkAsync]
- `EFCoreOutboxUnitOfWork<T>` is public and sealed and implements `IOutboxUnitOfWork`. Its public constructor takes an
  existing context and an already begun transaction. A commit with messages needs a transaction that exposes its
  `NpgsqlTransaction` through `GetDbTransaction()`, as EF's own does; a wrapper that only delegates commit and dispose
  fails there with `InvalidOperationException`. [EFCoreOutboxUnitOfWork.cs:EFCoreOutboxUnitOfWork]
- `AddOutboxMessage<TK>(message)` validates and serializes the event into the unit's buffer. It makes no database call
  and adds nothing to the change tracker, so the row is not in `OutboxMessages.Local`, a save that the caller makes
  during the unit does not write it, and a query in the unit's transaction does not see it before the commit.
  [EFCoreOutboxUnitOfWork.cs:AddOutboxMessage]
- `CreateOutboxMessageObject<TK>(message)` builds the row that `AddOutboxMessage` would insert, as an untracked
  entity. It is not part of `IOutboxUnitOfWork`. [EFCoreOutboxUnitOfWork.cs:CreateOutboxMessageObject]
- `CommitAsync(ct)` inserts, saves and commits once. `DisposeAsync()` releases the transaction, then the context, then
  the buffer. [EFCoreOutboxUnitOfWork.cs:CommitAsync]

## Invariants
- A unit commits at most once. A second commit, concurrent or later, throws `InvalidOperationException`, also after a
  failed commit. After disposal it throws `ObjectDisposedException`. [EFCoreOutboxUnitOfWork.cs:BeginCommit]
- A commit that fails for any reason, cancellation included, marks the unit failed and rethrows. The unit cannot be
  retried, so create a new one. [EFCoreOutboxUnitOfWork.cs:CommitFailed]
- If the database commit itself fails, for example by a cancellation or a lost connection, the rows may be committed.
  Check the database, or make the repeated work idempotent, before you run it again in a new unit. If `SaveChangesAsync`
  or the outbox insert failed, nothing was committed. [EFCoreOutboxUnitOfWork.cs:CommitAsync]
- `CommitAsync` always calls `SaveChangesAsync`, also when nothing is tracked, because the context's interceptors add
  rows during the save (`OutboxSaveChangesInterceptor` its pending messages). A save with nothing to write sends nothing.
  [EFCoreOutboxUnitOfWork.cs:SaveChangesAsync]
- The outbox insert runs before the save. A failed or canceled insert never reaches the save, so the pending messages of
  `OutboxSaveChangesInterceptor` stay pending for the next save and are not counted; a failed save rolls back the
  inserted outbox rows. A failed insert throws `DbUpdateException` with the database exception as its inner exception, as a
  failed save of tracked rows did, but its `Entries` are empty. A cancellation throws `OperationCanceledException`
  unwrapped. [EFCoreOutboxUnitOfWork.cs:DbUpdateException]
- Two messages with the same id in one unit are both accepted by `AddOutboxMessage`; the commit then fails with a
  unique violation in a `DbUpdateException` and ends the unit, as the Npgsql writers do. With tracked rows EF threw
  `InvalidOperationException` at the second add and the unit stayed usable. [NpgsqlArrayWriteBuffer.cs:Add]
- A message added to the unit is sent if the unit commits, also when the caller rolled back to a savepoint or cleared
  the change tracker after adding it: neither reaches the unit's buffer. To drop it, dispose the unit without a commit.
  [Princz.Outbox.Test/TestCases/OutboxWriterPerformanceContractTests.cs:EFUnitOfWork_RollbackToSavepoint_StillSendsTheUnitsMessage]
- The outbox insert is an Npgsql command, not an EF command: EF's command interceptors, command logging and diagnostic
  events do not see it. It uses the context's command timeout, or the connection's when the context sets none.
  [EFCoreOutboxUnitOfWork.cs:GetCommandTimeout]
- The insert is prepared explicitly once per physical connection, so the context's data source must not use
  `Multiplexing=true` (Npgsql throws `NotSupportedException`, wrapped in `DbUpdateException`), and a pooler in
  transaction mode needs care with prepared statements. [NpgsqlArrayWriteBuffer.cs:EnsurePreparedAsync]
- The context's model must map `OutboxMessageEntity` to the outbox tables of one layout (see
  [Database](../../Database/EGM.md)). Otherwise the first `AddOutboxMessage` throws `InvalidOperationException`.
  [EFCoreOutboxUnitOfWork.cs:OutboxModelLayout]
- A commit with messages and business changes makes three round trips (insert, save, `COMMIT`), one more than with
  tracked rows; a commit with messages only still makes two, as the save sends nothing. Sending `COMMIT` with the insert would end the transaction behind EF's
  back, so EF's transaction interceptors, and the interceptor's notifier signal with them, would not run.
  [EFCoreOutboxUnitOfWork.cs:end]
- A token that is already canceled when `CommitAsync` is called throws before the commit is claimed, so the unit stays
  open. [EFCoreOutboxUnitOfWork.cs:ThrowIfCancellationRequested]
- `AddOutboxMessage` is allowed only while the unit is active. Once a commit has started it throws
  `InvalidOperationException`, and after disposal `ObjectDisposedException`. [EFCoreOutboxUnitOfWork.cs:EnsureActive]
- Under a retrying execution strategy such as `EnableRetryOnFailure`, the context, its transaction and the unit must be
  created inside the strategy's `ExecuteAsync`, new in each attempt; the provider's `CreateUnitOfWorkAsync` too. A unit
  whose transaction began outside the strategy fails `CommitAsync` with `InvalidOperationException`, also when the save
  has nothing to write. That happens after the outbox insert, and nothing is committed.
  [Princz.Outbox.Test/TestCases/OutboxWriterPerformanceContractTests.cs:EFProvider_RetryingStrategy_RejectsTheCommitAndSavesNothing]
  [Princz.Outbox.Test/TestCases/EFCoreRetryTests.cs:UnitOfWorkProvider_CreatedInsideTheStrategy_Commits]
- After a lost answer to `COMMIT` the strategy retries as if the transaction had rolled back, so a retry without
  `verifySucceeded` can write the business rows and the event twice, or fail with 23505 although everything was saved.
  The check is the caller's: docs/guide.md, "Retrying with EF Core".
  [Princz.Outbox.Test/TestCases/EFCoreRetryTests.cs:UnitOfWork_WithTheTransactionStatusCheck_SavesOnce]
- `CommitAsync` turns off the context's automatic savepoints for its own save and then restores the setting. A failed
  save ends the unit, so a savepoint would only add two round trips. Saves that the caller makes keep the context's
  setting. A save that an interceptor starts inside the unit's save has no savepoint, so its database error fails the
  unit even when it is swallowed. The outbox insert has no savepoint either. [EFCoreOutboxUnitOfWork.cs:AutoSavepointsEnabled]
- The metric and the notifier signal come only after the database commit has returned.
  [EFCoreOutboxUnitOfWork.cs:Committed]
- The unit owns the context and the transaction, even when the caller created them. Disposal waits for a running
  commit, releases them once, and disposes the context even if the transaction's disposal throws.
  [EFCoreOutboxUnitOfWork.cs:BeginDisposeAsync]
- The unit does not check that `dbTransaction` belongs to `dbContext`. The caller must pass a matching pair.
  [EFCoreOutboxUnitOfWork.cs:dbTransaction]
- If beginning the transaction fails, the provider disposes the context that it created and rethrows.
  [EFCoreOutboxUnitOfWorkProvider.cs:DisposeAsync]
- The type argument `TK` must equal the runtime type of the event, otherwise `ArgumentException` is thrown.
  [EFCoreOutboxUnitOfWork.cs:EnsureExactType]
- The event's own `OutboxMessageId` becomes the row id. It must not be empty, and its embedded time must lie between
  the later of 2020-01-01 UTC and now minus `maxIdAge`, and now plus the clock skew. Otherwise `ArgumentException` is
  thrown. [EFCoreOutboxUnitOfWork.cs:ForEnqueue]
- A null `maxIdClockSkew` means `OutboxOptions.DefaultMaxIdClockSkew`, which is 1 minute. A null `maxIdAge` leaves
  only the 2020-01-01 floor. The constructors do not read `OutboxOptions`, so pass configured limits explicitly.
  [EFCoreOutboxUnitOfWork.cs:DefaultMaxIdClockSkew]
- Without `maxIdAge`, the unit reuses the upper time bound of its last clock reading and reads the clock again only
  for an id above that bound. [EFCoreOutboxUnitOfWork.cs:_idUpperMs]
- The event type must be registered in `MessageTypeHelper`, otherwise `InvalidOperationException` is thrown.
  [EFCoreOutboxUnitOfWork.cs:GetIdFromType]
- An entity from `CreateOutboxMessageObject` that the caller adds to the context itself is saved by EF, but it is
  missing from the metric count and does not trigger the notifier. [EFCoreOutboxUnitOfWork.cs:Count]
- A serializer or type lookup that throws in `AddOutboxMessage` adds no row and leaves the unit active.
  [NpgsqlArrayWriteBuffer.cs:Add]
- Adds are not synchronized. Do not call `AddOutboxMessage` from several threads at once.
  [EFCoreOutboxUnitOfWork.cs:AddOutboxMessage]
- `CommitAsync`, `DisposeAsync` and `CreateUnitOfWorkAsync` use pooled `ValueTask` builders, so await each returned
  `ValueTask` only once. [EFCoreOutboxUnitOfWork.cs:PoolingAsyncValueTaskMethodBuilder]

## Side Effects
- `CreateUnitOfWorkAsync` begins a transaction, which holds a database connection until the unit commits or is
  disposed.
  [EFCoreOutboxUnitOfWorkProvider.cs:BeginTransactionAsync]
- `CommitAsync` inserts the message rows into the outbox tables of the model's layout (see
  [Database](../../Database/EGM.md)) with the Array writer's statement, which it prepares once per physical connection,
  and then writes every pending change in the context. [EFCoreOutboxUnitOfWork.cs:InsertAsync]
- The first `AddOutboxMessage` rents a buffer from a static pool, one per layout for each context type, of at most twice
  the processor count. Disposal returns it; a unit that is never disposed leaves it to the garbage collector.
  [EFCoreOutboxUnitOfWork.cs:Buffers]
- A successful commit with at least one added message increases the counter `outbox.messages_enqueued` by the message
  count and calls `IOutboxNotifier.SignalNewMessages` once, if a notifier was given. Notifier exceptions are
  swallowed, because the rows are already committed and polling still finds them.
  [EFCoreOutboxUnitOfWork.cs:Committed]
- A commit without added messages still saves and commits the context's other changes, but records no metric and sends
  no signal. It rents no buffer and sends no insert. [EFCoreOutboxUnitOfWork.cs:Count]
- Creating a row reads the process-wide type registry in `MessageTypeHelper` and the current `Activity`, whose W3C
  trace parent is stored when the activity is recorded. [EFCoreOutboxUnitOfWork.cs:CurrentTraceParent]

## Verification
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~EFCoreOutboxUnitOfWorkLifetimeTests|FullyQualifiedName~OutboxWriterPerformanceContractTests"`
- Full suite: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Run both from the repository root. The suite needs Docker (Testcontainers).
