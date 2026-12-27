# EF Core Outbox Unit of Work

## Overview
This directory holds the EF Core implementation of `IOutboxUnitOfWork` and its provider. A unit of work pairs a
`DbContext` with an open transaction. Messages added to it become tracked `OutboxMessageEntity` rows, and
`CommitAsync` saves them together with the other changes in the context and then commits the transaction.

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
  existing context and an already begun transaction. [EFCoreOutboxUnitOfWork.cs:EFCoreOutboxUnitOfWork]
- `AddOutboxMessage<TK>(message)` validates and serializes the event and tracks the row. It makes no database call.
  [EFCoreOutboxUnitOfWork.cs:AddOutboxMessage]
- `CreateOutboxMessageObject<TK>(message)` builds the same entity without tracking it. It is not part of
  `IOutboxUnitOfWork`. [EFCoreOutboxUnitOfWork.cs:CreateOutboxMessageObject]
- `CommitAsync(ct)` saves and commits once. `DisposeAsync()` releases the transaction and then the context.
  [EFCoreOutboxUnitOfWork.cs:CommitAsync]

## Invariants
- A unit commits at most once. A second commit, concurrent or later, throws `InvalidOperationException`, also after a
  failed commit. After disposal it throws `ObjectDisposedException`. [EFCoreOutboxUnitOfWork.cs:BeginCommit]
- A commit that fails for any reason, cancellation included, marks the unit failed and rethrows. The unit cannot be
  retried, so create a new one. [EFCoreOutboxUnitOfWork.cs:CommitFailed]
- If the database commit itself fails, for example by a cancellation or a lost connection, the rows may be committed.
  Check the database, or make the repeated work idempotent, before you run it again in a new unit. If `SaveChangesAsync`
  failed, nothing was committed. [EFCoreOutboxUnitOfWork.cs:CommitAsync]
- A token that is already canceled when `CommitAsync` is called throws before the commit is claimed, so the unit stays
  open. [EFCoreOutboxUnitOfWork.cs:ThrowIfCancellationRequested]
- `AddOutboxMessage` is allowed only while the unit is active. Once a commit has started it throws
  `InvalidOperationException`, and after disposal `ObjectDisposedException`. [EFCoreOutboxUnitOfWork.cs:EnsureActive]
- Under a retrying execution strategy such as `EnableRetryOnFailure`, the context, its transaction and the unit must be
  created inside the strategy's `ExecuteAsync`, new in each attempt; the provider's `CreateUnitOfWorkAsync` too. A unit
  whose transaction began outside the strategy fails `CommitAsync` with `InvalidOperationException` and saves nothing.
  [Princz.Outbox.Test/TestCases/OutboxWriterPerformanceContractTests.cs:EFProvider_RetryingStrategy_RejectsTheCommitAndSavesNothing]
  [Princz.Outbox.Test/TestCases/EFCoreRetryTests.cs:UnitOfWorkProvider_CreatedInsideTheStrategy_Commits]
- After a lost answer to `COMMIT` the strategy retries as if the transaction had rolled back, so a retry without
  `verifySucceeded` can write the business rows and the event twice, or fail with 23505 although everything was saved.
  The check is the caller's: docs/guide.md, "Retrying with EF Core".
  [Princz.Outbox.Test/TestCases/EFCoreRetryTests.cs:UnitOfWork_WithTheTransactionStatusCheck_SavesOnce]
- `CommitAsync` turns off the context's automatic savepoints for its own save and then restores the setting. A failed
  save ends the unit, so a savepoint would only add two round trips. Saves that the caller makes keep the context's
  setting. A save that an interceptor starts inside the unit's save has no savepoint, so its database error fails the
  unit even when it is swallowed. [Princz.Outbox.Persistence.EFCore/EFCore/EFCoreCheckedSave.cs:AutoSavepointsEnabled]
- `CommitAsync` throws `InvalidOperationException` when PostgreSQL has aborted the transaction, also without a message, and when
  its save leaves rows or messages unsaved. The check for an aborted transaction is a savepoint that travels with the `COMMIT`.
  [Princz.Outbox.Persistence.EFCore/EFCore/EFCoreCheckedSave.cs:SaveAndCommitAsync]
- The unit's messages are tracked rows. A `SaveChanges` that the caller makes during the unit writes them, and a rollback to
  a savepoint set before that save undoes them with the business rows, so add the message again after such a rollback.
  [Princz.Outbox.Test/TestCases/OutboxWriterPerformanceContractTests.cs:EFUnitOfWork_RollbackToSavepoint_AlsoUndoesTheMessageSavedAfterIt]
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
- An entity from `CreateOutboxMessageObject` that the caller adds to the context itself is saved, but it is missing
  from the metric count and does not trigger the notifier. [EFCoreOutboxUnitOfWork.cs:_messages]
- Adds are not synchronized. Do not call `AddOutboxMessage` from several threads at once.
  [EFCoreOutboxUnitOfWork.cs:AddOutboxMessage]
- `CommitAsync`, `DisposeAsync` and `CreateUnitOfWorkAsync` use pooled `ValueTask` builders, so await each returned
  `ValueTask` only once. [EFCoreOutboxUnitOfWork.cs:PoolingAsyncValueTaskMethodBuilder]

## Side Effects
- `CreateUnitOfWorkAsync` begins a transaction, which holds a database connection until the unit commits or is
  disposed.
  [EFCoreOutboxUnitOfWorkProvider.cs:BeginTransactionAsync]
- `CommitAsync` inserts the message rows into the tables that the context's model maps (see
  [Database](../../Database/EGM.md)) and also writes every other pending change in the context.
  [EFCoreOutboxUnitOfWork.cs:SaveChangesAsync]
- A successful commit with at least one added message increases the counter `outbox.messages_enqueued` by the message
  count and calls `IOutboxNotifier.SignalNewMessages` once, if a notifier was given. Notifier exceptions are
  swallowed, because the rows are already committed and polling still finds them. It also records
  `outbox.commit_duration`, from the start of `CommitAsync` to the end of COMMIT, which includes the save of the
  context's other changes. Only the unit's own messages count: a commit whose messages all came from the interceptor
  on the same context records no value. [EFCoreOutboxUnitOfWork.cs:Committed]
- A commit without added messages still saves and commits the context's other changes, but records no metric and sends
  no signal. [EFCoreOutboxUnitOfWork.cs:_messages]
- Creating a row reads the process-wide type registry in `MessageTypeHelper` and the current `Activity`, whose W3C
  trace parent is stored when the activity is recorded. [EFCoreOutboxUnitOfWork.cs:CurrentTraceParent]

## Verification
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~EFCoreOutboxUnitOfWorkLifetimeTests|FullyQualifiedName~OutboxWriterPerformanceContractTests"`
- Full suite: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Run both from the repository root. The suite needs Docker (Testcontainers).
