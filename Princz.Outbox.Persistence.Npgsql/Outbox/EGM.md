# Outbox

## Overview

This directory groups the PostgreSQL implementation of the outbox. Its five source files hold the injected service of the
publishing calls, `IOutbox.cs`, the handle of an Npgsql transaction, `TransactionOutbox.cs` and `TransactionOutbox.Schedule.cs`, the handle of a caller's
batch, `BatchOutbox.cs`, and the one-line call without a transaction, `StandaloneOutbox.cs`. A producer saves
messages through a unit of work. The dispatcher in `Princz.Outbox` then claims them through a store, publishes them, and
saves the outcomes through the same store. A notifier shortens the time between those two steps, and retention in the store
removes finished rows.

The SQL text and the table layout belong to Storage, and the other two directories depend on it. The service registrations
in BackgroundService connect the parts.

## Interface

- `IOutbox` is a public interface. `For(connection, transaction)` and `For(session)` return a `TransactionOutbox`;
  `For(batch)` and `For(session, batch)` return a `BatchOutbox`;
  `CommitAsync(connection, transaction, ct)` commits and wakes the dispatcher; `NotifyCommitted()` wakes it after a commit
  that the library does not see. `outbox.For(db).Stage(message)` is an extension method of the EF Core package, so an
  application without EF Core gets no reference to it. [IOutbox.cs:IOutbox]
- `OutboxService` is its one internal implementation. `AddNpgsqlOutboxServices` and the EF Core `AddOutboxWriter` both
  register it with `TryAdd` and a factory, so their order does not matter. Its only state is the `NpgsqlOutboxWriter` of the
  handles, taken from the container at the first use, or built there for the registered layout (`SingleTable` without
  `AddOutboxStorageLayout`) when only EF Core is registered. [IOutbox.cs:CreateWriter]
- `TransactionOutbox` is a public readonly struct with `InsertAsync(message, ct)`, `InsertAsync(message, eventId, ct)`,
  `InsertAsync(message, options, ct)` and `InsertManyAsync(messages, ct)`. It holds the writer, the connection, the transaction and, for `For(session)`, the Npgsql
  inbox session, which then wakes the dispatcher after its commit. `default` refuses every call. [TransactionOutbox.cs:Writer]
- `TransactionOutbox` also has `ScheduleAsync(message, dueAt, ct)` and `ScheduleAsync(message, dueAt, options, ct)`, which store a
  message that is sent later and return its event id, and `CancelScheduledAsync(id, ct)`, which deletes it again and returns whether it
  was still there. [TransactionOutbox.Schedule.cs:CancelScheduledAsync]
- `BatchOutbox` is a public readonly struct with `ExecuteAndInsertAsync(message, ct)`, `ExecuteAndInsertAsync(message,
  eventId, ct)`, `ExecuteAndInsertAsync(message, options, ct)` and `ExecuteAndInsertManyAsync(messages, ct)`. It holds the writer, the caller's `NpgsqlBatch` and, for
  `For(session, batch)`, the Npgsql inbox session. Each call runs the batch's commands again and the insert after them, as
  `NpgsqlOutboxWriter.InsertAsync(batch, ...)` does; nothing refuses a second call. `default` refuses every call.
  [BatchOutbox.cs:Writer]
- `StandaloneOutbox` (internal, abstract) implements `IStandaloneOutbox`. A subclass only opens the connection of one call and
  returns it with a lease: `NpgsqlStandaloneOutbox` here, from a data source, and `EFCoreStandaloneOutbox<TContext>` in the EF
  Core package. [StandaloneOutbox.cs:OpenAsync]

## Invariants

- A mistake that the handles or `CommitAsync` notice is thrown by the call, before there is a task. Cancellation and
  database errors arrive through the task. [TransactionOutbox.cs:InsertAsync]
- `CommitAsync` refuses inside a `TransactionScope` (`Transaction.Current`), because a raw `COMMIT` there stores the rows even
  when the scope is not completed. It wakes the dispatcher after every successful commit and never after a failed or
  unknown one. [IOutbox.cs:CommitAsync]
- `For(session)` accepts only a session of the Npgsql inbox repository; the error for another session names
  `GetDbContext`. [IOutbox.cs:For]
- `StandaloneOutbox` returns the buffer and the lease after every outcome, and swallows an error of the lease, because the
  outcome is known by then. It wakes the dispatcher after `Stored` and after `AlreadyStored`, never after an error. It
  refuses inside a `TransactionScope`. [StandaloneOutbox.cs:StoreAsync]
  [Princz.Outbox.Test/TestCases/StandaloneOutboxTests.cs:TheConnectionIsReturned_AfterEveryOutcome]
  [Princz.Outbox.Test/TestCases/StandaloneOutboxTests.cs:AFailureAfterTheCommit_DoesNotHideIt]

## Subdirectories & Boundaries

- BackgroundService: [./BackgroundService/EGM.md](./BackgroundService/EGM.md) - The dependency injection registrations of the
  outbox, and the two notifiers that wake a dispatcher in another process: LISTEN/NOTIFY and the write-ahead log watcher.
- Storage: [./Storage/EGM.md](./Storage/EGM.md) - The dispatch stores, every SQL statement for both table layouts, retention,
  partitioning, schema completion and the startup schema check.
- UnitOfWork: [./UnitOfWork/EGM.md](./UnitOfWork/EGM.md) - The writers that save messages in the business transaction.
