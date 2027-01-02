# Pooling

## Overview

This directory holds the two reusable write buffers behind the PostgreSQL outbox writers. `NpgsqlArrayWriteBuffer`
serves the Array writer mode: it collects one value list per column and sends a whole unit of work as one
`INSERT ... SELECT FROM unnest(...)`, or as a plain `INSERT` when it has one row and no `COMMIT`. `NpgsqlBatchWriteBuffer` serves the Batch writer mode: it keeps one prepared insert
command per message inside one `NpgsqlBatch`. The Copy writer mode uses neither.

Each provider owns one pool of each buffer, and each `NpgsqlOutboxWriter` one pool of the Array buffer. A buffer follows the cycle rent, fill, `Bind`, (the caller prepares and
executes), `TryReset`, return. The buffers only build commands and attach them to a connection; the units of work and the
writer in the parent directory do the database calls. The SQL text comes from `OutboxLayoutSql` in the Storage directory, so the same
buffer code serves both table layouts.

## Interface

Both types are internal. This directory declares no public type.

- `NpgsqlArrayWriteBuffer(OutboxLayoutSql sql)` holds the Array writer's value lists, payload buffer and insert commands.
  `NpgsqlArrayOutboxUnitOfWork` holds one for its whole life. [NpgsqlArrayWriteBuffer.cs:NpgsqlArrayWriteBuffer]
- `Payload` is the `PoolingArrayBufferWriter<byte>` that the unit of work serializes into directly.
  [NpgsqlArrayWriteBuffer.cs:Payload]
- `Add(id, typeId, offset, length, encoding, format, traceParent, correlationId, metadata)` records one row. The payload is stored
  as a position in `Payload`, not as bytes. `Count` is the number of rows added since the last reset.
  [NpgsqlArrayWriteBuffer.cs:Add]
- `Bind(connection, transaction, content, end)` on the Array buffer slices the payloads, selects the insert shape and
  returns the attached `NpgsqlCommand`. With `end: true` the command also carries `COMMIT`.
  [NpgsqlArrayWriteBuffer.cs:Bind]
- `BindBatchCommand(content)` on the Array buffer slices the payloads like `Bind` and returns a new positional insert as an
  `NpgsqlBatchCommand`, for the unit's commit that runs a business command in the same batch.
  [NpgsqlArrayWriteBuffer.cs:BindBatchCommand]
- `BindInsertIfAbsent(connection)` on the Array buffer binds the insert of the one-line call without a transaction, for one
  message. `Single` gives the columns of that message for the comparison with a stored row.
  [NpgsqlArrayWriteBuffer.cs:BindInsertIfAbsent]
- `BindSchedule` and `BindCancel` on the Array buffer bind the statements of a scheduled message, which the library does not
  prepare. `DropSchedule` lets go of both commands after an error. [NpgsqlArrayWriteBuffer.cs:BindSchedule]
- `NpgsqlBatchWriteBuffer(OutboxLayoutSql sql)` holds the Batch writer's reusable `NpgsqlBatch`. `NpgsqlOutboxUnitOfWork`
  rents one only for the duration of a commit. [NpgsqlBatchWriteBuffer.cs:NpgsqlBatchWriteBuffer]
- `Bind(connection, transaction, rows, content, end)` on the Batch buffer fills one insert per `OutboxContentMetadata`
  row, adds `COMMIT` when `end` is true, and returns the attached `NpgsqlBatch`. [NpgsqlBatchWriteBuffer.cs:Bind]
- Both types implement `IPooledResettable`: `TryReset()` empties the buffer and returns false when it is too large to
  keep (the Batch buffer first trims itself to 1024 inserts), and `Dispose()` resets and then disposes the commands.
  [NpgsqlBatchWriteBuffer.cs:TryReset]

## Invariants

- The caller must prepare the returned command or batch on every commit. `Bind` neither prepares nor executes.
  [NpgsqlArrayWriteBuffer.cs:Bind]
- The Batch buffer assigns each used command's `CommandText` to itself on every `Bind`, `COMMIT` included. This drops the
  statement that was prepared on the previous connection; without it the command fails on another connection with
  SQLSTATE 26000. [NpgsqlBatchWriteBuffer.cs:Reset]
- With `end: true` the Array insert and `COMMIT` are one command text, so one Sync covers both and a failed insert skips
  the `COMMIT`. [NpgsqlArrayWriteBuffer.cs:COMMIT]
- With `end: true` the Batch buffer adds `COMMIT` as the last batch command, after all inserts. With `end: false` neither
  buffer ends the transaction. [NpgsqlBatchWriteBuffer.cs:_commit]
- The Array parameter order is fixed: ids, types, encodings, format or formats, traceparents, correlations, contents, metadata.
  `SetFormat` sets the scalar format by position, at index 3. [NpgsqlArrayWriteBuffer.cs:FormatParameter]
- The Batch parameter order is fixed and differs from the Array order: id, type, format, encoding, correlation,
  traceparent, content, metadata. Both orders must match the statements in `OutboxLayoutSql`. [NpgsqlBatchWriteBuffer.cs:Insert]
- The insert alone uses positional parameters, because Npgsql parses named ones again each time a command moves to another
  connection. The insert with `COMMIT` uses named parameters, because positional ones cannot span two statements.
  [NpgsqlArrayWriteBuffer.cs:Create]
- The Array buffer sends one scalar format when all rows share it, and the per-row `smallint[]` shape only when the rows
  differ in format. [NpgsqlArrayWriteBuffer.cs:ContainsAnyExcept]
- All Array command shapes share the same list instances as parameter values. The lists may be cleared but never replaced.
  [NpgsqlArrayWriteBuffer.cs:TypedValue]
- `TryReset` must run between two binds (`Bind`, or `BindBatchCommand` on the Array buffer). They append without clearing,
  so a second call would repeat payload slices or commands; there is no guard. [NpgsqlArrayWriteBuffer.cs:_contents]
- The batch command of `BindBatchCommand` is built for each commit and the buffer keeps no reference to it, so it never
  moves to another connection with a prepared statement, and `TryReset` releases its payload slices by clearing the
  shared lists. [NpgsqlArrayWriteBuffer.cs:BindBatchCommand]
- `content` must stay valid until the buffer is reset, because the commands refer to slices of it and do not copy it.
  [NpgsqlBatchWriteBuffer.cs:Slice]
- The Array reset clears the payload slices and unbinds the command before it calls `Payload.Clear()`, which returns the
  array to the shared pool. Reversing the order would leave a command pointing at memory that another user can rent.
  [NpgsqlArrayWriteBuffer.cs:TryReset]
- The Batch buffer sets `_bound` before its fill loop, so that a bind which fails midway is still cleared in full.
  [NpgsqlBatchWriteBuffer.cs:_bound]
- A pooled buffer holds no connection: `TryReset` sets the connection and the transaction to null.
  [NpgsqlBatchWriteBuffer.cs:TryReset]
- An Array buffer whose id list has a capacity above 4096 is not kept in the pool. [NpgsqlArrayWriteBuffer.cs:RetainedRows]
- A Batch buffer keeps at most 1024 cached insert commands, so a larger unit builds only the inserts beyond them. A
  buffer whose last unit had more than 2048 messages is not kept in the pool, because its insert list and its batch's
  command list keep arrays sized for that unit. [NpgsqlBatchWriteBuffer.cs:MaxRetained]
  [NpgsqlBatchWriteBuffer.cs:RemoveRange]
- One buffer serves one unit of work at a time. Neither class synchronizes its mutable state.
  [NpgsqlArrayWriteBuffer.cs:_bound]
- `Bind` adds only inserts and the optional `COMMIT`. For a nonempty unit of work, notification happens after a
  successful commit, outside the batch. [NpgsqlBatchWriteBuffer.cs:Bind]
  [Princz.Outbox.Persistence.Npgsql/Outbox/UnitOfWork/Npgsql/NpgsqlOutboxUnitOfWork.cs:_lifetime.Committed]

## Side Effects

- The Array payload buffer rents from `ArrayPool<byte>.Shared`, and returns its array on `TryReset` and `Dispose`.
  [NpgsqlArrayWriteBuffer.cs:ArrayPool]
- `Bind` sets the connection and the transaction on a pooled command or batch. Neither class performs I/O, starts tasks,
  takes locks, logs or emits metrics. [NpgsqlBatchWriteBuffer.cs:Bind]
- When the caller executes the bound command, it inserts into `outbox.outbox_messages`, or into
  `outbox.outbox_message_records` and `outbox.outbox_message_state` under the Split layout.
  [Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxStorageLayout.cs:InsertUnnest]

## Verification

Both commands run from the repository root and need Docker (Testcontainers).

- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Narrowed: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~NpgsqlBatchWriteBufferTests|FullyQualifiedName~NpgsqlBatchCommandResetTests|FullyQualifiedName~OutboxWriterPerformanceContractTests|FullyQualifiedName~NpgsqlBusinessCommandCommitTests"`
