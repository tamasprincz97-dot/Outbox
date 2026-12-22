# Utils

## Overview

This directory holds two small helpers that every hot path in the package uses. `NpgsqlCommandPool` creates pools of
command objects, separate from Npgsql's connection pool. `NpgsqlPreparation` attaches a pooled command to a connection,
prepares it there, and detaches it again. Keeping the two apart means that a pooled command never holds a connection: each
use binds it to whichever connection the caller has opened.

## Interface

All types are internal. This directory declares no public type.

- `NpgsqlCommandPool.Create<T>(create, maximumRetained)` returns a new `ObjectPool<T>`. `T` must be a class that implements
  `IPooledResettable`. [NpgsqlCommandPool.cs:Create]
- `NpgsqlCommandPool.MaximumRetained` is the default retention limit: twice the processor count, and at least 100.
  [NpgsqlCommandPool.cs:MaximumRetained]
- `EnsurePreparedAsync(this NpgsqlCommand, ct)` prepares the command unless it is already prepared on its connection.
  There is no overload for `NpgsqlBatch`. [NpgsqlPreparation.cs:EnsurePreparedAsync]
- `Bind(connection, transaction)` on a command or a batch sets both properties and returns the same instance.
  [NpgsqlPreparation.cs:Bind]
- `Unbind()` on a command or a batch sets both properties to null. [NpgsqlPreparation.cs:Unbind]

## Invariants

- A pooled type's `TryReset` must set the connection and the transaction of its command or batch to null, which `Unbind`
  does, and clear references to caller data. The pool only calls `TryReset`; it does not check the result of the cleanup.
  [NpgsqlPreparation.cs:Unbind]
- A returned object is kept only when `TryReset()` returns true. A type that grows must return false above its own limit,
  because the pool does not bound the size of an object. [NpgsqlCommandPool.cs:TryReset]
- Return an object only after its database round trip has ended. Otherwise the reset clears values that Npgsql is still
  writing. [Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxInsert.cs:Return]
- A prepared `NpgsqlBatchCommand` keeps its statement name when its batch moves to another connection, and then fails with
  SQLSTATE 26000 even after preparing again (observed with Npgsql 10.0.3). A pooled batch must assign each command's
  `CommandText` again before it is prepared on a new connection. A plain `NpgsqlCommand` does not need this.
  [NpgsqlPreparation.cs:NpgsqlBatchCommand]
- Prepared statements belong to the physical connection and are keyed by SQL text. Preparing costs one round trip once per
  connection and statement, so statement texts should stay constant. [NpgsqlPreparation.cs:EnsurePreparedAsync]
- The default retention of 100 matches Npgsql's default maximum pool size. A data source with a larger pool can have more
  objects in use than the pool keeps; the surplus is disposed and built again. [NpgsqlCommandPool.cs:MaximumRetained]

## Side Effects

- `EnsurePreparedAsync` makes a database round trip when the statement is not yet prepared on the connection.
  [NpgsqlPreparation.cs:PrepareAsync]
- `Bind` and `Unbind` change the command or batch in place. They do not open, close or dispose a connection.
  [NpgsqlPreparation.cs:Bind]
- Each call to `Create` allocates an independent pool that the caller owns. The pool disposes the objects it rejects, and
  the objects it retains when it is disposed itself. [NpgsqlCommandPool.cs:DefaultObjectPoolProvider]

## Verification

Both commands run from the repository root and need Docker (Testcontainers).

- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Narrowed: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~NpgsqlCommandPoolTests|FullyQualifiedName~NpgsqlCommandReuseTests|FullyQualifiedName~NpgsqlBatchResetTests"`
