# Inbox Repository Contracts

## Overview
This directory holds the storage contract of the inbox. A committed marker suppresses redelivery of the same message
to the same consumer until retention removes the marker. It does not prevent retries of a rolled-back attempt.

A repository claims a delivery by inserting its marker in an open, uncommitted database transaction, and returns a
session that owns that transaction. The consumer's handler writes its business data in the same transaction, and the
session commits the marker and the data together. `InboxProcessor` in Princz.Outbox drives this sequence; application
code normally calls the processor and not these interfaces.

The directory contains only interfaces, all public and all in the namespace `Princz.Outbox`. The implementations are
`NpgsqlInboxRepository` in Princz.Outbox.Persistence.Npgsql and `EFCoreInboxRepository` in
Princz.Outbox.Persistence.EFCore. Unless a rule below says that it is enforced, it is a documented obligation of the
implementation or the caller.

## Interface
- `IInboxRepository` is the entry point: it claims deliveries and runs processing attempts.
  [IInboxRepository.cs:IInboxRepository]
- `BeginProcessingAsync(Guid messageId, int consumerId, CancellationToken ct = default)` claims one delivery and returns
  an `IInboxProcessingSession`, or null for a duplicate. [IInboxRepository.cs:BeginProcessingAsync]
- `BeginBatchProcessingAsync(Guid[] messageIds, int consumerId, CancellationToken ct = default)` claims a group of
  deliveries in one transaction and returns an `IInboxBatchProcessingSession`, or null when no id is new.
  [IInboxRepository.cs:BeginBatchProcessingAsync]
-
  `ExecuteProcessingAsync<TState>(Func<TState, CancellationToken, ValueTask> attempt, TState state, CancellationToken ct = default)`
  runs one whole attempt, which is begin, handler and commit. A repository with a retrying connection can run the
  attempt again. [IInboxRepository.cs:ExecuteProcessingAsync]
- `IInboxProcessingSession` is an `IAsyncDisposable` that owns one uncommitted marker and its transaction.
  [IInboxProcessingSession.cs:IInboxProcessingSession]
- `IInboxProcessingSession.Transaction` is the open `DbTransaction` in which the handler enlists its database commands.
  [IInboxProcessingSession.cs:Transaction]
- `IInboxProcessingSession.CommitAsync` saves the pending business changes that the session tracks, if any, and commits
  the delivery. [IInboxProcessingSession.cs:CommitAsync]
- `IInboxBatchProcessingSession` extends `IInboxProcessingSession` for a group. Its `NewMessageIds` set lists the ids to
  process. [IInboxBatchProcessingSession.cs:NewMessageIds]

## Invariants
- `BeginProcessingAsync` returns null only when a completed delivery is already durable. Null therefore always means a
  duplicate, never a failure. [IInboxRepository.cs:BeginProcessingAsync]
- Concurrent attempts on the same key wait for the transaction that owns the key. Cancellation or a database timeout
  during that wait must fail the delivery. [IInboxRepository.cs:BeginProcessingAsync]
- Commit a session only after the handler has succeeded. Disposing a session without a successful commit rolls back its
  marker and its writes, so a redelivery can process the message. [IInboxProcessingSession.cs:IInboxProcessingSession]
- Writes made through `Transaction`, or through the EF context of an EF session, commit atomically with the marker.
  Writes made on any other connection do not. [IInboxProcessingSession.cs:Transaction]
- The session owns the transaction. A handler must not commit or dispose the transaction or the EF context.
  [IInboxProcessingSession.cs:IInboxProcessingSession]
- The session covers database writes only. External side effects need their own idempotency.
  [IInboxProcessingSession.cs:IInboxProcessingSession]
- Call both begin methods inside `ExecuteProcessingAsync`, and begin a new session in every attempt, because a
  repository with connection retries can run the attempt more than once. [IInboxRepository.cs:ExecuteProcessingAsync]
- `ExecuteProcessingAsync` has no default body, so the compiler makes every implementation supply it. The reason is that
  an implementation of the earlier non-generic overload would otherwise compile and never run.
  [IInboxRepository.cs:ExecuteProcessingAsync]
- The default body of `BeginBatchProcessingAsync` throws `NotSupportedException`. A repository that supports groups must
  override it; both built-in repositories do. [IInboxRepository.cs:NotSupportedException]
- A repository claims the markers of a group in id order and with one statement, so that overlapping groups wait for
  each other instead of deadlocking. [IInboxRepository.cs:BeginBatchProcessingAsync]
- An id of the group that is missing from `NewMessageIds` already has a committed marker and must be skipped. An id
  repeated in the group appears once. [IInboxBatchProcessingSession.cs:NewMessageIds]
- Disposing a batch session without a successful commit rolls back every marker and write of the group.
  [IInboxBatchProcessingSession.cs:IInboxBatchProcessingSession]
- No message id may be `Guid.Empty`. These interfaces do not check it; `InboxProcessor` does.
  [IInboxRepository.cs:Empty]
- A repository must not keep the `messageIds` array after the call. [IInboxRepository.cs:messageIds]
- `consumerId` must stay the same for one consumer: a fixed value, or `InboxConsumerId.Of` of the consumer's type. A
  changed id makes old deliveries look new. [IInboxRepository.cs:consumerId]

## Side Effects
- None

## Verification
- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release` from the repository root. The test project
  needs Docker, because it uses Testcontainers.
- Run:
  `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~InboxProcessingTests|FullyQualifiedName~InboxIdempotencyTests|FullyQualifiedName~InboxCallerTransactionTests"`
  from the repository root, for the tests that cover this directory.
