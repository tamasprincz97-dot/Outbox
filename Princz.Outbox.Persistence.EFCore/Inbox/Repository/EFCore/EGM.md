# EF Core Inbox Repository

## Overview
This directory holds the EF Core implementation of `IInboxRepository`. The inbox gives each consumer exactly one
marker row per message, in `outbox.inbox_messages`. The repository opens a transaction on a `DbContext`, inserts the
marker, and returns a session when the message is new or null when it is a completed duplicate.

The caller then makes its business changes through the same context and calls `CommitAsync` on the session, so the
changes and the marker commit together. If the caller disposes the session without a commit, the transaction rolls
back and the message can be claimed again on redelivery.

## Interface
- `EFCoreInboxRepository<T>` is internal. It implements `IInboxRepository`, `IDisposable` and `IAsyncDisposable`, and
  requires `T : DbContext, IOutboxDbContext`. Applications get it through the registrations in [Inbox](../../EGM.md),
  not by constructing it. [EFCoreInboxRepository.cs:EFCoreInboxRepository]
- Constructor parameters: the context, `ownsContext` (default true) and `lockWaitMilliseconds` (default null, which
  sets no limit). [EFCoreInboxRepository.cs:lockWaitMilliseconds]
- `BeginProcessingAsync(messageId, consumerId, ct)` claims one message and returns an `IInboxProcessingSession`, or
  null for a completed duplicate. [EFCoreInboxRepository.cs:BeginProcessingAsync]
- `BeginBatchProcessingAsync(messageIds, consumerId, ct)` claims a group in one transaction and returns an
  `IInboxBatchProcessingSession`, or null when no id is new. `NewMessageIds` on that session holds the ids that were
  claimed. Process only those. [EFCoreInboxRepository.cs:BeginBatchProcessingAsync]
- `ExecuteProcessingAsync(attempt, state, ct)` runs one whole attempt, through the EF execution strategy when that
  strategy retries. [EFCoreInboxRepository.cs:ExecuteProcessingAsync]
- `ProcessingSession` is a private nested class. Callers reach it only through the interfaces
  `IEFCoreInboxProcessingSession` (public, see [Repository](../EGM.md)) and `IInboxBatchProcessingSession`. It exposes
  the `DbContext`, the underlying `DbTransaction` and `CommitAsync`. [EFCoreInboxRepository.cs:ProcessingSession]

## Invariants
- The repository must open its own transaction. All three entry methods throw `InvalidOperationException` when the
  context already has a current transaction. Use `ProcessInboxInTransactionAsync` for that case.
  [EFCoreInboxRepository.cs:EnsureOwnTransaction]
- `CommitAsync` saves the tracked changes first and commits second, in the transaction that holds the marker.
  [EFCoreInboxRepository.cs:CommitAsync]
- `CommitAsync` must not report success for a transaction that PostgreSQL has aborted, because PostgreSQL answers its
  `COMMIT` with a rollback and no error. It sets a savepoint before every commit, which an aborted transaction refuses, and throws
  `InvalidOperationException`. EF still sends the commit: its interceptors wake the dispatcher. Not seen: an SQL error that a
  transaction interceptor ignores while EF is already committing.
  [Princz.Outbox.Persistence.EFCore/EFCore/EFCoreCheckedSave.cs:SaveAndCommitAsync]
  [Princz.Outbox.Test/TestCases/InboxFailedAttemptTests.cs:ATransactionInterceptorIgnoresAnSqlErrorDuringTheCommit_IsNotDetected]
  [Princz.Outbox.Test/TestCases/InboxFailedAttemptTests.cs:EfHandlerSavesAndThenSwallowsAnSqlError_TheDeliveryFails]
- `CommitAsync` throws `InvalidOperationException` when its save leaves rows or events unsaved, for example because an
  interceptor answered the save. An interceptor that also clears the tracker is not seen.
  [Princz.Outbox.Persistence.EFCore/EFCore/EFCoreCheckedSave.cs:HasChanges]
- Null means a duplicate and nothing else. Any exception during the claim, cancellation included, disposes the
  transaction and is rethrown. [EFCoreInboxRepository.cs:BeginProcessingAsync]
- `CommitAsync` succeeds at most once per session. A second call after a successful commit throws
  `InvalidOperationException`, and a call after disposal throws `ObjectDisposedException`.
  [EFCoreInboxRepository.cs:_committed]
- Disposing an uncommitted session disposes the transaction to roll it back. The `finally` block clears the context's
  entire change tracker, even on a disposal error. This discards tracked business changes, including unrelated changes
  on a shared context. [EFCoreInboxRepository.cs:ChangeTracker]
- The same `finally` block first drops the events added with `AddPendingMessage(context, ...)`, also those added before the
  session, because clearing the tracker does **not** remove them. A replay on the same context then adds its own events and
  stores only those. A handler that clears the tracker itself and returns keeps its events: the session commits them.
  See the [interceptor contract](../../../EFCore/EGM.md). [EFCoreInboxRepository.cs:DropPendingMessages]
  [Princz.Outbox.Test/TestCases/InboxFailedAttemptEventTests.cs:RetryingStrategy_StoresOnlyTheEventOfTheAttemptThatCommitted]
  [Princz.Outbox.Test/TestCases/InboxFailedAttemptEventTests.cs:HandlerSwallowsAFailedSaveAndClearsTheTracker_TheEventIsStillStored]
- When the context uses a retrying execution strategy, begin, handler and commit must all run inside
  `ExecuteProcessingAsync`, because such a strategy rejects a save inside a transaction that was opened outside it.
  The begin methods do not check this. [EFCoreInboxRepository.cs:ExecuteProcessingAsync]
- The attempt delegate can run more than once when the strategy has `RetriesOnFailure`. Otherwise it runs once. If
  a commit succeeded but its acknowledgement was lost, the retried insert finds the marker and reports a duplicate.
  [EFCoreInboxRepository.cs:RetriesOnFailure]
- Automatic savepoints are switched off only for the save inside `CommitAsync` and are then restored. Saves that the
  handler makes keep the context's own policy.
  [Princz.Outbox.Persistence.EFCore/EFCore/EFCoreCheckedSave.cs:AutoSavepointsEnabled]
- The repository disposes the context only when `ownsContext` is true. A session never disposes it.
  [EFCoreInboxRepository.cs:ownsContext]
- The context must use Npgsql. The connection and transaction are cast directly, so another provider fails with
  `InvalidCastException`. [EFCoreInboxRepository.cs:NpgsqlConnection]
- The begin methods do not check for an empty message id. `InboxProcessor` in the Princz.Outbox project rejects it with
  `ArgumentException`. For a direct caller, the check constraint of the table makes the insert fail.
  [Princz.Outbox/Inbox/InboxProcessor.cs:ProcessAsync]
- `lockWaitMilliseconds` is not validated here. The registrations validate it with `ValidateLockWaitTimeout` before
  they pass it on. [EFCoreInboxRepository.cs:lockWaitMilliseconds]
- The begin methods, `CommitAsync` and the session's `DisposeAsync` use pooled `ValueTask` builders, so await each
  returned `ValueTask` only once. [EFCoreInboxRepository.cs:PoolingAsyncValueTaskMethodBuilder]

## Side Effects
- Each claim opens a database transaction, with no explicit isolation level. It stays open until the session commits
  or is disposed. [EFCoreInboxRepository.cs:BeginTransactionAsync]
- A single claim inserts one row into `outbox.inbox_messages` with `ON CONFLICT DO NOTHING`. The SQL is in the Npgsql
  project. [Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxInsert.cs:TryInsertAsync]
- A batch claim inserts all markers in one statement, in id order, so that overlapping groups wait for each other
  instead of deadlocking.
  [Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxInsert.cs:NpgsqlInboxInsertMany]
- An uncommitted marker makes a concurrent claim of the same key wait until this transaction ends. A rollback lets the
  waiting insert succeed, and a commit makes it a duplicate. [EFCoreInboxRepository.cs:BeginProcessingAsync]
- With a lock-wait limit, the claim can lower the transaction's `lock_timeout`, and restores it when the insert
  statement completes, for a duplicate as well. Expiry surfaces as `InboxClaimTimeoutException`.
  [Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlLockLimitedInsert.cs:RestoreSql]
- `CommitAsync` writes every change tracked by the context, not only those of the handler.
  [EFCoreInboxRepository.cs:SaveChangesAsync]
- The insert helpers take prepared commands from process-wide pools in the Npgsql project. This directory declares no
  static state. [Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxInsert.cs:ObjectPool]

## Verification
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~InboxProcessingTests|FullyQualifiedName~InboxFailedAttempt"`
- Full suite: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Run both from the repository root. They need Docker (Testcontainers).
