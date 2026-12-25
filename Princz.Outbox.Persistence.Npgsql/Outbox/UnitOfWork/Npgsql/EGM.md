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
- `OutboxContentMetadata` (public struct) describes one buffered row: id, type id, payload position, encoding, format,
  traceparent and correlation id. [OutboxContentMetadata.cs:OutboxContentMetadata]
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
- An exception from `CommitAsync` caused by cancellation, a timeout or a lost connection does not prove a rollback,
  because `COMMIT` may already have reached the server. With `commitWithInsert` this window covers the whole insert, so
  use it only where a retry by the caller is idempotent. See [Options](../../../../Princz.Outbox/Outbox/Options/EGM.md).
  The check is the caller's: docs/guide.md, "Retrying with the Npgsql writer".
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
- With `CommitWithInsert` and at least one message, `CommitAsync(ct)` does not call `transaction.CommitAsync`. A unit
  without messages always commits through the transaction. [NpgsqlArrayOutboxUnitOfWork.cs:CommitWithInsert]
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
- If opening the connection, beginning the transaction or building the unit fails, the provider releases both and rethrows.
  [NpgsqlOutboxUnitOfWorkProvider.cs:CreateUnitOfWorkAsync]

## Side Effects

- Each unit holds one connection from creation until disposal. Its transaction, at the default isolation level, is open from
  creation until the commit or the disposal. [NpgsqlOutboxUnitOfWorkProvider.cs:BeginTransactionAsync]
- `CommitAsync` inserts one row per message into `outbox.outbox_messages`, or one row into each of
  `outbox.outbox_message_records` and `outbox.outbox_message_state` under the Split layout, and commits.
  [NpgsqlOutboxUnitOfWork.cs:CommitAsync]
- After a commit with messages it adds the message count to the `outbox.messages_enqueued` counter.
  [OutboxWriterLifetime.cs:MessagesEnqueued]
- After a commit with messages it records `outbox.commit_duration`, from the start of `CommitAsync` (`BeginCommit`
  returns it) to the end of COMMIT, before the notifier. The business command overload includes its command. Failed and
  canceled commits record nothing, and the clock is read only while the histogram has a listener, so the commit path
  allocates nothing for it. [OutboxWriterLifetime.cs:Committed] [OutboxWriterLifetime.cs:BeginCommit]
- After a commit with messages it calls `IOutboxNotifier.SignalNewMessages()`. [OutboxWriterLifetime.cs:SignalNewMessages]
- `AddOutboxMessage` reads the ambient `Activity` and stores its W3C traceparent when the activity is recorded.
  [NpgsqlOutboxUnitOfWork.cs:CurrentTraceParent]
- Each provider keeps two buffer pools of at most twice the processor count each.
  [NpgsqlOutboxUnitOfWorkProvider.cs:WriteBuffersRetained]
- The Batch and Copy writer rents row metadata and payload memory from the process-wide array pools.
  [NpgsqlOutboxUnitOfWork.cs:ArrayPool]

## Verification

Both commands run from the repository root and need Docker (Testcontainers).

- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Narrowed: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxWriterPerformanceContractTests|FullyQualifiedName~NpgsqlBusinessCommandCommitTests|FullyQualifiedName~OutboxWriterLifetimeTests|FullyQualifiedName~MessageIdentityTests|FullyQualifiedName~OutboxContentColumnsTests"`
