# Npgsql Unit of Work

## Overview

This directory is the producer side of the PostgreSQL outbox. A unit of work owns one connection and one transaction.
The application runs its business commands on that transaction, adds outbox messages, and commits; the messages become
visible to the dispatcher only if the business writes commit too.

`NpgsqlOutboxUnitOfWorkProvider` creates the units. The writer mode selects how rows reach the database: `Array` sends one
`unnest` insert for the whole unit, `Batch` sends one insert per message in one `NpgsqlBatch`, and `Copy` uses binary
`COPY`. `NpgsqlArrayOutboxUnitOfWork` implements the first mode and `NpgsqlOutboxUnitOfWork` the other two. Messages are
serialized when they are added and written when the unit commits. `OutboxWriterLifetime` is the state machine that
coordinates commit and dispose, and the EF Core writer shares it.

`NpgsqlOutboxWriter` serves code whose transaction is opened elsewhere. It owns no connection or transaction: it inserts
events in the caller's transaction with the Array statement and leaves the commit to the caller. It can append the insert
to the caller's `NpgsqlBatch`, and it takes the transaction of a session of the Npgsql inbox repository, which then wakes
the dispatcher after its commit.

## Interface

- `INpgsqlOutboxUnitOfWork` (public) extends `IOutboxUnitOfWork` with `Connection` and `Transaction`, so that business
  commands can join the outbox transaction. [INpgsqlOutboxUnitOfWork.cs:INpgsqlOutboxUnitOfWork]
- `NpgsqlOutboxUnitOfWorkProvider` (public) implements `IOutboxUnitOfWorkProvider`. Its constructor takes the data source,
  serializer, clock, optional notifier, writer mode, `commitWithInsert`, table layout and the two id-time limits.
  [NpgsqlOutboxUnitOfWorkProvider.cs:NpgsqlOutboxUnitOfWorkProvider]
- `CreateUnitOfWorkAsync(ct)` opens the connection, begins the transaction and returns the unit for the selected mode.
  [NpgsqlOutboxUnitOfWorkProvider.cs:CreateUnitOfWorkAsync]
- `OutboxWriterMode` (public enum) has the members `Array` (the default), `Batch` and `Copy`.
  [OutboxWriterMode.cs:OutboxWriterMode]
- `NpgsqlArrayOutboxUnitOfWork` (public, internal constructor) is the Array writer.
  [NpgsqlArrayOutboxUnitOfWork.cs:NpgsqlArrayOutboxUnitOfWork]
- `NpgsqlOutboxUnitOfWork` (public, public constructor) is the Batch and Copy writer. Built by hand it uses Batch mode, the
  SingleTable layout and no buffer pool, because the properties that change this are internal.
  [NpgsqlOutboxUnitOfWork.cs:NpgsqlOutboxUnitOfWork]
- `AddOutboxMessage<T>(message)` serializes the message into the unit's buffer and performs no database call.
  [NpgsqlOutboxUnitOfWork.cs:AddOutboxMessage]
- `CommitAsync(ct)` writes the buffered rows and commits the transaction. `DisposeAsync()` rolls back when the unit was
  not committed. [NpgsqlArrayOutboxUnitOfWork.cs:CommitAsync]
- `CommitAsync(business, expectedRows, ct)`, on `NpgsqlArrayOutboxUnitOfWork` only, sends one `NpgsqlBatchCommand` and the
  insert in one batch, throws `DBConcurrencyException` without committing when the command's row count is not
  `expectedRows`, and otherwise commits: two round trips. It ignores `CommitWithInsert`.
  [NpgsqlArrayOutboxUnitOfWork.cs:DBConcurrencyException]
- `NpgsqlOutboxWriter` (public, public constructor) takes the serializer, clock, optional notifier, table layout and the
  two id-time limits. `AddNpgsqlOutboxServices` registers it as a singleton. [NpgsqlOutboxWriter.cs:NpgsqlOutboxWriter]
- `InsertAsync(connection, transaction, messages, ct)` serializes the messages, of any types, and inserts them in the caller's
  transaction with one Array statement, or a plain insert for one message, whatever `OutboxWriterMode` is registered. An empty collection sends nothing.
  [NpgsqlOutboxWriter.cs:InsertAsync]
- `InsertAsync(batch, messages, ct)` sends the batch's commands with the insert appended last in one round trip, prepared,
  with `ExecuteNonQueryAsync`, in the batch's connection and transaction. It never commits; the caller reads each command's
  `RecordsAffected`. Without events the commands still run; without commands and events nothing is sent.
  [NpgsqlOutboxWriter.cs:BindBatchCommand]
- `InsertAsync(session, messages, ct)` and `InsertAsync(session, batch, messages, ct)` take the connection and the
  transaction of a session of the Npgsql inbox repository; the second sets them on the batch for the call and refuses a
  batch with another connection or transaction, unchanged. Any other session throws `ArgumentException` that says what to
  use instead. [NpgsqlOutboxWriter.cs:NpgsqlSession]
- `NotifyCommitted()` signals the notifier for the caller, after its commit. [NpgsqlOutboxWriter.cs:NotifyCommitted]
- `OutboxContentMetadata` (public struct) describes one buffered row: id, type id, payload position, encoding, format,
  traceparent and correlation id, and internally its metadata text. [OutboxContentMetadata.cs:OutboxContentMetadata]
- `OutboxWriterLifetime` (internal) offers `EnsureActive`, `BeginCommit`, `Committed`, `CommitFailed` and
  `BeginDisposeAsync` to the Npgsql and EF Core writers. Its `Operation` and `BeginDispose` members exist only for
  benchmarks. [OutboxWriterLifetime.cs:OutboxWriterLifetime]
- Subdirectory: [Pooling](./Pooling/EGM.md) holds the pooled write buffers of the Array and Batch modes.
  [NpgsqlOutboxUnitOfWorkProvider.cs:NpgsqlArrayWriteBuffer]

## Invariants

- Callers commit through the unit of work. They must not commit or dispose its `Connection` or `Transaction` themselves.
  This is documented and not enforced. [INpgsqlOutboxUnitOfWork.cs:INpgsqlOutboxUnitOfWork]
- A unit commits at most once. `BeginCommit` moves the state from Active to Committing with a compare-and-swap and the
  state never returns to Active, so a second commit throws and a failed commit cannot be retried on the same unit.
  [OutboxWriterLifetime.cs:BeginCommit]
- `AddOutboxMessage`, `Connection` and `Transaction` require the Active state. They throw `ObjectDisposedException` after
  disposal and `InvalidOperationException` once a commit has started. [OutboxWriterLifetime.cs:EnsureActive]
- A token that is already cancelled throws before the commit is claimed and leaves the unit active. Cancellation after
  that point ends the unit: it cannot be committed again, but the transaction may have committed.
  [NpgsqlOutboxUnitOfWork.cs:ThrowIfCancellationRequested]
- Every commit that a unit sends goes through `NpgsqlOutboxCommit` (decision A6 of the adoption design). Once a round trip
  that carries the `COMMIT` fails, an error of severity `ERROR` from PostgreSQL other than `57014` is thrown as it is: nothing
  is stored, also after `40001` or a deferred `23505` at the `COMMIT`. Any other error is thrown as it is while Npgsql still
  sees the transaction open, because the `COMMIT` has not run. Otherwise the outcome is unknown and the unit throws
  `OutboxCommitUnknownException` with the original error inside: a lost connection, a timeout, a `FATAL` error, or `57014`
  after the transaction has ended. With `commitWithInsert` this window covers the whole insert, so use it only where a retry
  by the caller is idempotent. See [Options](../../../../Princz.Outbox/Outbox/Options/EGM.md). The check is the caller's:
  docs/guide.md, "Retrying with the Npgsql writer". [NpgsqlOutboxCommit.cs:IsUnknown]
  [Princz.Outbox.Test/TestCases/NpgsqlUnitOfWorkCommitOutcomeTests.cs:ConnectionLostDuringTheCommit_IsUnknown_AndTheEventIsStored]
- A separate `COMMIT` (without `commitWithInsert`, or without messages) goes through `NpgsqlCheckedCommit` without the
  caller's token, and with the command timeout of the connection as its time limit, or
  `NpgsqlOutboxCommit.DefaultTimeoutSeconds` (30) when that is 0. The preparation of the check, a round trip of its own on a
  new physical connection, takes the token and the same time limit, and is not classified, because no `COMMIT` was sent
  then: its cancellation is an `OperationCanceledException`, its timeout an `NpgsqlException` with a `TimeoutException`.
  [NpgsqlOutboxCommit.cs:CommitAsync]
  [Princz.Outbox.Test/TestCases/TransactionOutboxTests.cs:CommitAsync_SilentServerBeforeThePreparation_WithoutACommandTimeout_FailsAfterTheOwnTimeLimit]
  [NpgsqlArrayOutboxUnitOfWork.cs:CommitWithInsert] [Princz.Outbox.Test/TestCases/NpgsqlRetryTests.cs:BusinessKey_SavesOnce]
- A dispose that arrives during a commit waits for the commit to end, because the commit still uses the payloads. Only the
  first dispose releases resources. [OutboxWriterLifetime.cs:BeginDisposeAsync]
- Only commit and dispose are coordinated. `AddOutboxMessage` has no lock, so one unit must not be filled from several
  threads at once. [NpgsqlOutboxUnitOfWork.cs:_count]
- The unit owns what it is given. It disposes the transaction, then the connection, then the buffer, in nested `finally`
  blocks; the buffer goes last because the command still refers to its memory. [NpgsqlArrayOutboxUnitOfWork.cs:DisposeAsync]
- `commitWithInsert` sends `COMMIT` in the insert's round trip. Combined with Copy mode it throws
  `InvalidOperationException` when the provider is built, because COPY has no batch to carry the `COMMIT`.
  [NpgsqlOutboxUnitOfWorkProvider.cs:SelectMode]
- With `CommitWithInsert` and at least one message, the insert's batch carries the `COMMIT`. Every other commit goes through
  `NpgsqlCheckedCommit`, in every writer mode and also in `CommitAsync(business, expectedRows, ct)`: it sends a check in front
  of the `COMMIT`, in the same round trip, and throws when PostgreSQL has aborted the transaction.
  [NpgsqlArrayOutboxUnitOfWork.cs:CommitWithInsert]
  [Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlCheckedCommit.cs:CommitAsync]
- `CommitAsync(business, expectedRows, ct)` assigns the business command's `CommandText` to itself before it prepares the
  batch, because a caller may pass the same object to units on other connections, where its old statement name can name
  another statement. [NpgsqlArrayOutboxUnitOfWork.cs:business.CommandText]
  [Princz.Outbox.Test/TestCases/NpgsqlBusinessCommandCommitTests.cs:ReusedCommand_OnAnotherConnection_RunsItsOwnStatement]
- The same method runs its batch with `ExecuteNonQueryAsync`, not by disposing a reader. After a business command that
  returns rows, the dispose would swallow a timeout of the insert, and the commit would report success with nothing stored.
  [NpgsqlArrayOutboxUnitOfWork.cs:batch.ExecuteNonQueryAsync]
  [Princz.Outbox.Test/TestCases/NpgsqlBusinessCommandCommitTests.cs:InsertTimesOutAfterACommandWithRows_ThrowsAndStoresNothing]
- The row id is the event's `OutboxMessageId`. An empty id, or an id whose embedded time is out of range, throws
  `ArgumentException`. Times before 2020-01-01 UTC are always rejected. The clock skew defaults to 1 minute and the
  maximum age to none. [NpgsqlArrayOutboxUnitOfWork.cs:ForEnqueue]
- The declared type `T` must be the message's runtime type, and it must be registered with `MessageTypeHelper`. Otherwise
  `AddOutboxMessage` throws. [NpgsqlOutboxUnitOfWork.cs:EnsureExactType]
- A notifier exception after a successful commit is swallowed. Reporting it would invite the caller to repeat a commit that
  has already succeeded; the dispatcher's polling still finds the messages. [OutboxWriterLifetime.cs:Committed]
- Nothing is added to the producer's transaction for notification. The notifier is signalled only after a commit that
  saved at least one message. [OutboxWriterLifetime.cs:SignalNewMessages]
- `Array` must stay the first enum member, so that `default(OutboxWriterMode)` and a missing configuration key select it.
  [OutboxWriterMode.cs:Array]
- A pool passed to the Array unit must build buffers for the same layout as its `sql` argument, which is ignored when a
  pool is given. [NpgsqlArrayOutboxUnitOfWork.cs:_pool]
- COPY targets run in the order of the layout, and each importer must reach `CompleteAsync`; an importer disposed earlier
  cancels the copy. [NpgsqlOutboxUnitOfWork.cs:CompleteAsync]
- Rented row metadata is cleared before it is returned to the shared pool, because the rows hold traceparent strings.
  [NpgsqlOutboxUnitOfWork.cs:ReturnRows]
- `NpgsqlOutboxWriter.InsertAsync` never commits, rolls back, closes or disposes the caller's objects, and ignores
  `CommitWithInsert`. It checks every argument, every id and type, and serializes every payload before it sends anything,
  so an argument error or a token canceled before the call leaves the transaction usable. An ended transaction throws
  `InvalidOperationException` before anything is serialized. A transaction that is not the active one of the connection
  throws `ArgumentException`: Npgsql hands one transaction object to every `BeginTransaction` on a physical connection,
  so a reference kept after disposal can be another caller's. A failed insert, and a cancellation or timeout while it
  runs, leave the transaction aborted; Npgsql's `CommitAsync` then rolls back without throwing.
  [NpgsqlOutboxWriter.cs:IsolationLevel] [NpgsqlOutboxWriter.cs:ReferenceEquals]
  [Princz.Outbox.Test/TestCases/NpgsqlOutboxWriterTests.cs:DisposedTransactionReusedByAnotherCaller_IsRefused]
  [Princz.Outbox.Test/TestCases/NpgsqlOutboxWriterTests.cs:CanceledWhileTheInsertRuns_AbortsTheTransaction_AndASavepointBeforeItKeepsIt]
  [Princz.Outbox.Test/TestCases/NpgsqlOutboxWriterTests.cs:RefusedOrEmptyCall_SendsNothing_AndTheTransactionStaysUsable]
- `InsertOneAsync` and `InsertManyAsync` (internal) serve `TransactionOutbox`: any registered type, the runtime type for the
  type id and the serializer, `Serialize<T>` only when `T` is the runtime type, so a struct is not boxed. They check and
  serialize synchronously and return the task of the insert only after that. [NpgsqlOutboxWriter.cs:InsertOneAsync]
- `ExecuteAndInsertOneAsync` and `ExecuteAndInsertManyAsync` (internal) serve `BatchOutbox` in the same way: the checks of
  the batch overloads (`EnsureBatch`) and the serialization run before there is a task. They and
  `InsertAsync(batch, ...)` send through one method, `ExecuteBatchAsync`, which appends the insert, sends, and leaves the
  batch with only its own commands, unprepared, and, after a session, without a connection. [NpgsqlOutboxWriter.cs:ExecuteBatchAsync]
- `ScheduleAsync` and `CancelScheduledAsync` (internal) serve `TransactionOutbox` too, with one plain statement on
  `scheduled_messages` each. The metadata gets the message id that goes out, and nothing is counted or signalled before the move.
  The commands stay in the pooled buffer, which drops them after an error.
  [NpgsqlOutboxWriter.Schedule.cs:MetadataOf]
- `StoreStandaloneAsync` (internal) serves `StandaloneOutbox` and the faults of `Princz.Messaging`: one prepared insert with `ON CONFLICT (id) DO NOTHING` outside
  any transaction, which PostgreSQL commits by itself. `Stored` needs a row count above 0 after the whole answer;
  `AlreadyStored` needs a comparison with the stored row, and only `IsStoredAsync` says what is compared: type, format,
  content before compression, and the metadata with the outside message id. When the row is gone by then, the insert runs again, at most `MaxStandaloneInserts` times.
  `40001` is repeated once. The preparation is not classified as unknown, because the insert was not sent; without a command
  timeout on the connection it gets the limit of 30 s itself, and its end is a transient `NpgsqlException`. After that
  `NpgsqlOutboxCommit.IsUnknown` without a transaction decides. [NpgsqlOutboxWriter.Standalone.cs:StoreStandaloneAsync]
  [NpgsqlOutboxWriter.Standalone.cs:IsStoredAsync]
  [Princz.Outbox.Test/TestCases/StandaloneOutboxTests.cs:ARowDeletedBeforeTheComparison_IsStoredAgain]
  [Princz.Outbox.Test/TestCases/StandaloneOutboxTests.cs:ALostAnswer_IsUnknownWithTheId_AndTheRepeatIsAlreadyStored]
- The writer rents a buffer per call and returns it in a `finally` block after the command has finished, so concurrent
  calls never share payloads. The transaction must be on the database the dispatcher reads; this is not checked.
  [NpgsqlOutboxWriter.cs:_buffers]
  [Princz.Outbox.Test/TestCases/NpgsqlOutboxWriterTests.cs:ManyTasksAtOnce_EachInItsOwnTransaction_StoreTheirOwnPayloads]
- `NotifyCommitted` swallows an exception of the notifier, as `Committed` does. [NpgsqlOutboxWriter.cs:NotifyCommitted]
- The batch overloads check every command and the connection's state before they change the batch: a null command throws
  `ArgumentException`, and a connection that is running a command throws `InvalidOperationException`, because Npgsql reads
  a batch's commands while it sends them. They reset each command's text before and after the call, so that a statement
  prepared on another physical connection is dropped and no command leaves prepared, and remove the insert from the batch
  in a `finally` block before the buffer goes back, so the batch holds only its own commands after every outcome and the
  batch or one of its commands can be used again.
  [NpgsqlOutboxWriter.cs:FullState] [NpgsqlOutboxWriter.cs:Unprepare] [NpgsqlOutboxWriter.cs:Remove]
  [Princz.Outbox.Test/TestCases/NpgsqlOutboxWriterBatchTests.cs:EveryOutcome_LeavesTheBatchWithItsOwnCommands_AndTheBatchCanRunAgain]
  [Princz.Outbox.Test/TestCases/NpgsqlOutboxWriterBatchTests.cs:ReusedBatch_OnAnotherConnection_RunsItsOwnStatement]
  [Princz.Outbox.Test/TestCases/NpgsqlOutboxWriterBatchTests.cs:KeptCommand_InTheCallersOwnBatchOnAnotherConnection_RunsItsOwnStatement]
  [Princz.Outbox.Test/TestCases/NpgsqlOutboxWriterBatchTests.cs:BatchThatAnotherCallIsRunning_IsRefused_AndTheFirstCallFinishes]
- With two or more caller commands, each is prepared in a batch of its own before the whole batch: Npgsql registers a
  command's statement before it checks the next command's parameters, and a statement registered but never sent fails
  every later use of its text on that connection with 26000. [NpgsqlOutboxWriter.cs:one]
  [Princz.Outbox.Test/TestCases/NpgsqlOutboxWriterBatchTests.cs:BadParameterInALaterCommand_OnANewConnection_LeavesTheConnectionUsable]
- The batch runs with `ExecuteNonQueryAsync`, which throws the insert's timeout after a command that returns rows;
  disposing a reader would not, and the caller would commit an aborted transaction. [NpgsqlOutboxWriter.cs:ExecuteNonQueryAsync]
  [Princz.Outbox.Test/TestCases/NpgsqlOutboxWriterBatchTests.cs:InsertTimesOutAfterACommandWithRows_ThrowsAndStoresNothing]
- The session overload with a batch sets the session's connection and transaction inside the call and unsets them in the
  same `finally` block, so a refused call leaves the batch alone and a kept batch can be passed in the next delivery.
  [NpgsqlOutboxWriter.cs:Connection]
  [Princz.Outbox.Test/TestCases/NpgsqlOutboxWriterInboxTests.cs:KeptBatch_RunsInEveryDelivery]
- The message count is taken from the buffer after serialization, before anything is sent, so a caller that changes its
  collection while the insert runs changes neither the metric nor the wake. [NpgsqlOutboxWriter.cs:count]
  [Princz.Outbox.Test/TestCases/NpgsqlOutboxWriterInboxTests.cs:ListClearedWhileTheInsertRuns_IsCounted_AndWakesOnce]
- A session overload marks the session only after an insert of at least one event succeeded. The session wakes the
  dispatcher once, after its commit has succeeded, through `NotifyCommitted`; a rollback or a failed commit wakes nothing.
  [NpgsqlOutboxWriter.cs:Inserted]
  [Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxRepository.cs:CommitAndWakeAsync]
  [Princz.Outbox.Test/TestCases/NpgsqlOutboxWriterInboxTests.cs:EventsCommitWithTheMarker_AndTheDispatcherIsWokenOnce_AfterTheCommit]
  [Princz.Outbox.Test/TestCases/NpgsqlOutboxWriterInboxTests.cs:HandlerThrowsOrCommitFails_StoresNothing_AndWakesNothing]
- If opening the connection, beginning the transaction or building the unit fails, the provider releases both and rethrows.
  [NpgsqlOutboxUnitOfWorkProvider.cs:CreateUnitOfWorkAsync]

## Side Effects

- Each unit holds one connection from creation until disposal. Its transaction, at the default isolation level, is open from
  creation until the commit or the disposal. [NpgsqlOutboxUnitOfWorkProvider.cs:BeginTransactionAsync]
- `CommitAsync` inserts one row per message into `outbox.outbox_messages`, or one row into each of
  `outbox.outbox_message_records` and `outbox.outbox_message_state` under the Split layout, and commits.
  [NpgsqlOutboxUnitOfWork.cs:CommitAsync]
- After a commit with messages it adds the message count to the `outbox.messages_enqueued` counter.
  [OutboxWriterLifetime.cs:CountEnqueued]
- `NpgsqlOutboxWriter.InsertAsync` adds to the same counter at the insert, before the caller commits, so a rollback leaves
  its messages counted. The first call on a physical connection prepares the insert there, and the first call whose events
  differ in serializer format prepares its second form. [NpgsqlOutboxWriter.cs:CountEnqueued]
- The batch overloads prepare the caller's commands too. Each distinct command text stays prepared on the physical
  connection, and rows the commands return are discarded. [NpgsqlOutboxWriter.cs:PrepareAsync]
- After a commit with messages it records `outbox.commit_duration`, from the start of `CommitAsync` (`BeginCommit`
  returns it) to the end of COMMIT, before the notifier. The business command overload includes its command. Failed and
  canceled commits record nothing, and the clock is read only while the histogram has a listener, so the commit path
  allocates nothing for it. `NpgsqlOutboxWriter` records no value, because the caller sends the COMMIT.
  [OutboxWriterLifetime.cs:Committed] [OutboxWriterLifetime.cs:BeginCommit]
- After a commit with messages it calls `IOutboxNotifier.SignalNewMessages()`. [OutboxWriterLifetime.cs:SignalNewMessages]
- `AddOutboxMessage` reads the ambient `Activity` and stores its W3C traceparent when the activity is recorded.
  [NpgsqlOutboxUnitOfWork.cs:CurrentTraceParent]
- Each provider keeps two buffer pools of at most twice the processor count each, and each writer one such pool.
  [NpgsqlOutboxUnitOfWorkProvider.cs:WriteBuffersRetained]
- The Batch and Copy writer rents row metadata and payload memory from the process-wide array pools.
  [NpgsqlOutboxUnitOfWork.cs:ArrayPool]

## Verification

Both commands run from the repository root and need Docker (Testcontainers).

- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Narrowed: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxWriterPerformanceContractTests|FullyQualifiedName~NpgsqlBusinessCommandCommitTests|FullyQualifiedName~NpgsqlOutboxWriter|FullyQualifiedName~OutboxWriterLifetimeTests|FullyQualifiedName~MessageIdentityTests|FullyQualifiedName~OutboxContentColumnsTests"`
