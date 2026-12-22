# Npgsql Inbox Repository

## Overview

This directory implements `IInboxRepository` directly on Npgsql and holds the SQL that claims an inbox marker. A marker
is a row in `outbox.inbox_messages` that says one consumer has processed one message. It is inserted in the same
transaction as the consumer's business writes, so both commit or neither does.

`NpgsqlInboxRepository` opens the connection and the transaction itself and hands them to the caller as a processing
session. `NpgsqlInboxInsert` (one message) and `NpgsqlInboxInsertMany` (a group) run the inserts on a connection that
somebody else owns. The public `NpgsqlInbox` class in the Inbox directory and the EF Core package use these same two
classes, so a change to the SQL or to the lock-wait handling affects all three entry points.

## Interface

All types are internal. Applications reach them through `AddNpgsqlInboxServices` or `NpgsqlInbox` in the Inbox directory.

- `NpgsqlInboxRepository(NpgsqlDataSource dataSource, int? lockWaitMilliseconds)` implements `IInboxRepository` and is
  registered as a singleton. [NpgsqlInboxRepository.cs:NpgsqlInboxRepository]
- `BeginProcessingAsync(messageId, consumerId, ct)` claims one message and returns a session, or null when the message is
  a duplicate. [NpgsqlInboxRepository.cs:BeginProcessingAsync]
- `BeginBatchProcessingAsync(messageIds, consumerId, ct)` claims a group with one statement and returns a session whose
  `NewMessageIds` lists the ids to process, or null when no id is new. [NpgsqlInboxRepository.cs:BeginBatchProcessingAsync]
- `ExecuteProcessingAsync(attempt, state, ct)` runs the attempt once, with no retry.
  [NpgsqlInboxRepository.cs:ExecuteProcessingAsync]
- The returned session exposes `Transaction`, `NewMessageIds`, `CommitAsync` and `DisposeAsync`. `NewMessageIds` is empty
  for a single claim. [NpgsqlInboxRepository.cs:ProcessingSession]
- `NpgsqlInboxInsert.TryInsertAsync(connection, transaction, messageId, consumerId, [lockWaitMilliseconds], ct)` returns
  true when it inserted the marker and false when the marker already exists. [NpgsqlInboxInsert.cs:TryInsertAsync]
- `NpgsqlInboxInsertMany.InsertAsync(connection, transaction, messageIds, consumerId, [lockWaitMilliseconds], ct)` returns
  the ids whose marker this call inserted. [NpgsqlInboxInsert.cs:InsertAsync]
- `NpgsqlInboxInsert.ValidateLockWaitTimeout(timeout)` converts an optional timeout to whole milliseconds. The Npgsql and
  EF Core registrations both use it. [NpgsqlInboxInsert.cs:ValidateLockWaitTimeout]

## Invariants

- The deduplication key is (`message_id`, `consumer_id`). Both inserts use `ON CONFLICT ... DO NOTHING`, so an existing
  marker is never changed and a conflict is not an error. [NpgsqlInboxInsert.cs:CONFLICT]
- The insert classes never open a connection, commit or roll back. [NpgsqlInboxInsert.cs:Bind]
- Group markers are inserted in id order. Transactions that claim overlapping groups then wait for each other instead of
  deadlocking. [NpgsqlInboxInsert.cs:ORDER]
- A marker counts as existing whether it was committed or inserted earlier in this transaction. A group returns each
  newly inserted id once, even when repeated in the input, and omits ids with existing markers.
  [NpgsqlInboxInsert.cs:claimed]
- The repository returns a session only when it inserted at least one marker. [NpgsqlInboxRepository.cs:BeginProcessingAsync]
- A session owns its connection and transaction. `DisposeAsync` disposes the transaction first and the connection in a
  `finally` block, and a second call does nothing. Disposal without a commit rolls back the marker and the business writes.
  [NpgsqlInboxRepository.cs:DisposeAsync]
- `CommitAsync` can be started once. A second call throws `InvalidOperationException`, even when the first commit failed;
  a call after disposal throws `ObjectDisposedException`. [NpgsqlInboxRepository.cs:_committed]
- A duplicate returns null before its rollback has finished, so the connection stays in use for a short time after the
  caller has its answer. [NpgsqlInboxRepository.cs:EndDuplicateAsync]
- `EndDuplicateAsync` must never throw, because nothing awaits it. It swallows every exception without logging.
  [NpgsqlInboxRepository.cs:EndDuplicateAsync]
- A lock-wait timeout must be between 1 ms and 2,147,483,647 ms, otherwise `ArgumentOutOfRangeException` is thrown.
  Fractions round up, and null applies no limit. [NpgsqlInboxInsert.cs:ValidateLockWaitTimeout]
- The claim only tightens `lock_timeout`: it changes the setting when the current value is 0 (no limit) or above the
  configured limit. [NpgsqlInboxInsert.cs:changed]
- After a successful claim the previous `lock_timeout` is restored, so the handler's SQL runs with the caller's setting.
  After a failed claim it is not restored; the setting is local to the transaction, which must be rolled back.
  [NpgsqlInboxInsert.cs:SetLockWaitAsync]
- With a configured limit, a lock-wait failure becomes `InboxClaimTimeoutException`. Without one, the `PostgresException`
  reaches the caller unchanged. [NpgsqlInboxInsert.cs:InboxClaimTimeoutException]
- A pooled command is returned only after its round trip has ended, so that no value is cleared while Npgsql still writes
  it. The group insert also clears its reference to the caller's id array.
  [NpgsqlInboxInsert.cs:Return]
- `RecordsAffected` is read only after the reader is disposed, when the count is complete.
  [NpgsqlInboxInsert.cs:RecordsAffected]
- The repository does not check for `Guid.Empty`. The database CHECK `CK_inbox_messages_message_id_not_empty` rejects an
  empty id; `NpgsqlInbox` checks it before any SQL runs. [NpgsqlInboxRepository.cs:messageIds]

## Side Effects

- A claim inserts into `outbox.inbox_messages`. `processed_on_utc` is not written and takes the column default.
  [NpgsqlInboxInsert.cs:inbox_messages]
- A new marker makes concurrent claims of the same key wait until its transaction ends. [NpgsqlInboxInsert.cs:transaction]
- With a configured lock wait, the claim first reads `lock_timeout` from `pg_settings`. When the value has to change, it
  sends `set_config` before the insert, and again after an insert that did not fail.
  [NpgsqlInboxInsert.cs:WithLockWaitAsync]
- Each repository claim opens a connection from the data source and begins a transaction.
  [NpgsqlInboxRepository.cs:OpenConnectionAsync]
- Each duplicate message, and each group without a new id, starts one background rollback that nothing tracks.
  [NpgsqlInboxRepository.cs:EndDuplicateAsync]
- Two process-wide static command pools, one per insert class, serve every data source. The commands are prepared on
  whichever connection they are bound to. [NpgsqlInboxInsert.cs:Pool]

## Verification

Both commands run from the repository root and need Docker (Testcontainers).

- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Narrowed: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~InboxProcessingTests|FullyQualifiedName~InboxDuplicateRollbackTests|FullyQualifiedName~InboxCallerTransactionTests"`
