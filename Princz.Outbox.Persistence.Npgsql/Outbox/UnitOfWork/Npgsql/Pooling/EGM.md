# Pooling

## Overview

This directory holds the two reusable write buffers behind the PostgreSQL outbox writers. `NpgsqlArrayWriteBuffer`
serves the Array writer mode: it collects one value list per column and sends a whole unit of work as one
`INSERT ... SELECT FROM unnest(...)`. `NpgsqlBatchWriteBuffer` serves the Batch writer mode: it keeps one prepared insert
command per message inside one `NpgsqlBatch`. The Copy writer mode uses neither.

Each provider owns one pool of each buffer. The EF Core unit of work also writes through the Array buffer, from one pool per
layout for each context type. A buffer follows the cycle rent, fill, `Bind`, (the caller prepares and executes),
`TryReset`, return. The Batch buffer only builds commands and attaches them to a connection; the units of work in the
parent directory do its database calls. The Array buffer's `InsertAsync` binds, prepares and executes its insert for both
of its units of work. The SQL text comes from `OutboxLayoutSql` in the Storage directory, so the same
buffer code serves both table layouts.

## Interface

Both types are internal. This directory declares no public type.

- `NpgsqlArrayWriteBuffer(OutboxLayoutSql sql)` holds the Array writer's value lists, payload buffer and insert commands.
  `NpgsqlArrayOutboxUnitOfWork` holds one for its whole life; `EFCoreOutboxUnitOfWork` rents one at its first message and
  returns it on disposal. [NpgsqlArrayWriteBuffer.cs:NpgsqlArrayWriteBuffer]
- `Add<T>(message, id, serializers)` serializes the message into `Payload` and records its row. A serializer or type lookup
  that throws records no row; the bytes it wrote stay unreferenced until the reset. [NpgsqlArrayWriteBuffer.cs:Add]
- `InsertAsync(connection, transaction, end, commandTimeout, ct)` binds the insert to `Payload`, prepares it on the
  connection and executes it. A non-null `commandTimeout` is set on the pooled command first.
  [NpgsqlArrayWriteBuffer.cs:InsertAsync]
- `Payload` is the `PoolingArrayBufferWriter<byte>` that the unit of work serializes into directly.
  [NpgsqlArrayWriteBuffer.cs:Payload]
- `Add(id, typeId, offset, length, encoding, format, traceParent, correlationId)` records one row. The payload is stored
  as a position in `Payload`, not as bytes. `Count` is the number of rows added since the last reset.
  [NpgsqlArrayWriteBuffer.cs:Add]
- `Bind(connection, transaction, content, end)` on the Array buffer slices the payloads, selects the insert shape and
  returns the attached `NpgsqlCommand`. With `end: true` the command also carries `COMMIT`.
  [NpgsqlArrayWriteBuffer.cs:Bind]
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
- The Array parameter order is fixed: ids, types, encodings, format or formats, traceparents, correlations, contents.
  `Bind` sets the scalar format by position, at index 3. [NpgsqlArrayWriteBuffer.cs:FormatParameter]
- The Batch parameter order is fixed and differs from the Array order: id, type, format, encoding, correlation,
  traceparent, content. Both orders must match the statements in `OutboxLayoutSql`. [NpgsqlBatchWriteBuffer.cs:Insert]
- The insert alone uses positional parameters, because Npgsql parses named ones again each time a command moves to another
  connection. The insert with `COMMIT` uses named parameters, because positional ones cannot span two statements.
  [NpgsqlArrayWriteBuffer.cs:Create]
- The Array buffer sends one scalar format when all rows share it, and the per-row `smallint[]` shape only when the rows
  differ in format. [NpgsqlArrayWriteBuffer.cs:ContainsAnyExcept]
- All Array command shapes share the same list instances as parameter values. The lists may be cleared but never replaced.
  [NpgsqlArrayWriteBuffer.cs:TypedValue]
- `TryReset` must run between two calls to `Bind`. Both `Bind` methods append without clearing, so a second call would
  repeat payload slices or commands; there is no guard. [NpgsqlArrayWriteBuffer.cs:_contents]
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
- `Bind` sets the connection and the transaction on a pooled command or batch. Only the Array buffer's `InsertAsync`
  performs I/O: a prepare on a connection that lacks the statement, and the insert. Neither class starts tasks, takes
  locks, logs or emits metrics. [NpgsqlBatchWriteBuffer.cs:Bind] [NpgsqlArrayWriteBuffer.cs:InsertAsync]
- When the caller executes the bound command, it inserts into `outbox.outbox_messages`, or into
  `outbox.outbox_message_records` and `outbox.outbox_message_state` under the Split layout.
  [Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxStorageLayout.cs:InsertUnnest]

## Verification

Both commands run from the repository root and need Docker (Testcontainers).

- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Narrowed: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~NpgsqlBatchWriteBufferTests|FullyQualifiedName~NpgsqlBatchCommandResetTests|FullyQualifiedName~OutboxWriterPerformanceContractTests"`
