# Npgsql Inbox Repository

## Overview

This directory implements `IInboxRepository` directly on Npgsql and holds the SQL that claims an inbox marker. A marker
is a row in `outbox.inbox_messages` that says one consumer has processed one message. It is inserted in the same
transaction as the consumer's business writes, so both commit or neither does.

`NpgsqlInboxRepository` opens the connection and the transaction itself and hands them to the caller as a processing
session. `NpgsqlInboxInsert` (one message) and `NpgsqlInboxInsertMany` (a group) run the inserts on a connection that
somebody else owns. The public `NpgsqlInbox` class in the Inbox directory and the EF Core package use these same two
classes, so a change to the SQL or to the lock-wait handling affects all three entry points.

With a lock-wait limit, both classes run their insert through `NpgsqlLockLimitedInsert<TKey>`, one batch that sets the
limit, inserts and restores the previous setting.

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
- The session type is internal rather than private so that `NpgsqlOutboxWriter` can insert events in it and set
  `Inserted`. [NpgsqlInboxRepository.cs:Inserted]
- `NpgsqlInboxInsert.TryInsertAsync(connection, transaction, messageId, consumerId, [lockWaitMilliseconds], ct)` returns
  true when it inserted the marker and false when the marker already exists. [NpgsqlInboxInsert.cs:TryInsertAsync]
- `NpgsqlInboxInsertMany.InsertAsync(connection, transaction, messageIds, consumerId, [lockWaitMilliseconds], ct)` returns
  the ids whose marker this call inserted. [NpgsqlInboxInsert.cs:InsertAsync]
- `NpgsqlLockLimitedInsert<TKey>.ExecuteAsync(connection, transaction, key, consumerId, lockWaitMilliseconds, ct)` sends the
  batch and returns its reader, which stands on the result of the limit statement. The insert's result comes next. The
  caller reads to the last result, calls `AnswerRead()` so that the pool may keep the batch, and disposes the reader.
  [NpgsqlLockLimitedInsert.cs:ExecuteAsync]
- `NpgsqlCheckedCommit.CommitAsync(transaction, ct, timeout, reportUnknown)` checks and commits in one round trip. The
  inbox sessions pass neither optional argument and keep their errors and the command timeout of the connection. The Npgsql
  units of work and `outbox.CommitAsync` call it through `NpgsqlOutboxCommit`, with a time limit and `reportUnknown`, which
  turns an unknown outcome of the round trip with the `COMMIT` into `OutboxCommitUnknownException` and keeps the token away
  from that round trip; the token and, on a connection without a command timeout, the time limit apply to the preparation
  before it, through a `CancellationTokenSource` that stays with the pooled commit. `Aborted(exception)` makes the error text, which the EF Core session and unit of work
  share. [NpgsqlCheckedCommit.cs:Aborted]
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
- Every commit goes through `NpgsqlCheckedCommit`, which sends a check in front of `COMMIT` in one round trip. PostgreSQL answers
  the `COMMIT` of an aborted transaction with a rollback, which Npgsql reports as success; the check fails there instead, and
  the caller gets `InvalidOperationException` with the `PostgresException` (25P02) inside. Do not replace it with
  `NpgsqlTransaction.CommitAsync`. [NpgsqlCheckedCommit.cs:RunAsync]
  [Princz.Outbox.Test/TestCases/InboxFailedAttemptTests.cs:HandlerSwallowsAnSqlError_TheDeliveryFails_AndTheRedeliveryStoresItsWork]
- `NpgsqlCheckedCommit` sends a batch of two commands, not one text with a semicolon: Npgsql splits a text only while its SQL
  rewriting is on. The batch is pooled and prepared, so its texts are set again on every use; a prepared batch command otherwise
  keeps the statement name of its last connection. [NpgsqlCheckedCommit.cs:RunAsync]
  [Princz.Outbox.Test/TestCases/InboxFailedAttemptTests.cs:DeliveriesOnTwoConnectionsInTurn_AllCommit]
- `NpgsqlCheckedCommit` reads `IsolationLevel` first, which throws when the handler has ended the transaction. Outside a
  transaction both statements would succeed and hide the missing marker. [NpgsqlCheckedCommit.cs:IsolationLevel]
  [Princz.Outbox.Test/TestCases/InboxFailedAttemptTests.cs:HandlerEndsTheTransactionItself_TheDeliveryFails]
- `CommitAsync` is not async: a session without events returns the commit's task. A session in which the writer
  inserted events commits and then calls `NotifyCommitted` of that writer, once; a failed commit throws before it.
  [NpgsqlInboxRepository.cs:CommitAndWakeAsync]
- A duplicate returns null before its rollback has finished, so the connection stays in use for a short time after the
  caller has its answer. [NpgsqlInboxRepository.cs:EndDuplicateAsync]
- `EndDuplicateAsync` must never throw, because nothing awaits it. It swallows every exception without logging.
  [NpgsqlInboxRepository.cs:EndDuplicateAsync]
- A lock-wait timeout must be between 1 ms and 2,147,483,647 ms, otherwise `ArgumentOutOfRangeException` is thrown.
  Fractions round up, and null applies no limit. [NpgsqlInboxInsert.cs:ValidateLockWaitTimeout]
- The claim only tightens `lock_timeout`: it lowers the setting when the current value is 0 (no limit) or above the
  configured limit, and otherwise sets the value it already has. [NpgsqlLockLimitedInsert.cs:LimitSql]
- The limit statement casts the current value to `interval`, because PostgreSQL shows it with a unit (`3s`, `2min`).
  [NpgsqlLockLimitedInsert.cs:LimitSql]
- After a successful claim the previous `lock_timeout` is restored, so the handler's SQL runs with the caller's setting.
  After a failed claim it is not restored; the setting is local to the transaction, which must be rolled back, or rolled
  back to a savepoint from before the claim. [NpgsqlLockLimitedInsert.cs:RestoreSql]
- With a configured limit, a lock-wait failure becomes `InboxClaimTimeoutException`. Without one, the `PostgresException`
  reaches the caller unchanged. [NpgsqlInboxInsert.cs:ClaimTimedOut]
- `NpgsqlLockLimitedInsert<TKey>` must not prepare its batch. Preparing parses the insert, which takes the table's lock, in a
  round trip before the limit is set; on a new connection that wait would have no limit.
  [NpgsqlLockLimitedInsert.cs:ExecuteReaderAsync]
- `NpgsqlLockLimitedInsert<TKey>` goes back to its pool only when the whole answer of its last send was read; each caller
  says so after its last `NextResultAsync`. With automatic preparation on, a send or read that fails part way can leave the
  batch unusable (Npgsql 10.0.3), and the pool serves every data source. A claim that failed or timed out builds a new
  batch next time. [NpgsqlLockLimitedInsert.cs:_answerRead]
- With automatic preparation on, a claim that fails while its statement is planned, for example behind an `ALTER INDEX`, can
  leave that connection with a half-prepared statement (an Npgsql 10.0.3 defect). The next use of the statement then fails once
  and closes the connection. [NpgsqlLockLimitedInsert.cs:ExecuteReaderAsync]
- A pooled command is returned only after its round trip has ended, so that no value is cleared while Npgsql still writes
  it. The group insert also clears its reference to the caller's id array.
  [NpgsqlInboxInsert.cs:Return]
- `RecordsAffected` is read only when the count is complete: after the reader is disposed or, with a lock-wait limit, after
  the last result was read.
  [NpgsqlInboxInsert.cs:RecordsAffected]
- The repository does not check for `Guid.Empty`. The database CHECK `CK_inbox_messages_message_id_not_empty` rejects an
  empty id; `NpgsqlInbox` checks it before any SQL runs. [NpgsqlInboxRepository.cs:messageIds]

## Side Effects

- A claim inserts into `outbox.inbox_messages`. `processed_on_utc` is not written and takes the column default.
  [NpgsqlInboxInsert.cs:inbox_messages]
- A new marker makes concurrent claims of the same key wait until its transaction ends. [NpgsqlInboxInsert.cs:transaction]
- With a configured lock wait, the claim sends three statements in one round trip: set the limit, insert, restore. The
  previous value waits in the transaction-local custom setting `outbox.claim_previous_lock_timeout`. After the transaction
  that name stays defined on the session with an empty value. [NpgsqlLockLimitedInsert.cs:LimitSql]
- Each repository claim opens a connection from the data source and begins a transaction.
  [NpgsqlInboxRepository.cs:OpenConnectionAsync]
- Each duplicate message, and each group without a new id, starts one background rollback that nothing tracks.
  [NpgsqlInboxRepository.cs:EndDuplicateAsync]
- Five process-wide static pools, two per insert class (with and without a limit) and one for the checked commit, serve
  every data source. The commands
  without a limit are prepared on whichever connection they are bound to. [NpgsqlInboxInsert.cs:Pool]

## Verification

Both commands run from the repository root and need Docker (Testcontainers).

- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Narrowed: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~NpgsqlOutboxWriterInboxTests|FullyQualifiedName~InboxProcessingTests|FullyQualifiedName~InboxDuplicateRollbackTests|FullyQualifiedName~InboxCallerTransactionTests|FullyQualifiedName~InboxLockWaitTests|FullyQualifiedName~InboxFailedAttempt"`
