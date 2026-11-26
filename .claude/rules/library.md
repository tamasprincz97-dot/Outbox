---
paths:
  - "Princz.Outbox/**"
  - "Princz.Outbox.Abstractions/**"
  - "Princz.Outbox.Persistence.*/**"
  - "Princz.Outbox.Transport.*/**"
  - "Princz.Outbox.Serialization.*/**"
  - "Princz.Outbox.Compression.*/**"
---

# Library code

## Style

- Write `await` without `ConfigureAwait(false)`. The analyzers that ask for it are switched off on purpose in `.editorconfig`.
- Comments are plain English and say why, in a line. A deliberate shortcut gets a comment of the form `ponytail: <the limit>, <when to upgrade>`, so the next reader knows it was a choice.
- Public members carry XML documentation that states the contract a caller must know: ordering, ownership, what throws.
- Add an option, an interface or an abstraction when the task needs it, and use what the code base already has first.

## Hot paths

- The dispatch and write paths allocate nothing per message when warm. Async methods there use `[AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]`, and a `ValueTask` is awaited exactly once.
- Pooled objects implement `IPooledResettable` and come from `NpgsqlCommandPool.Create`.
- `OutboxDispatcherAllocationTests` and `OutboxDispatcherWindowTests` hold the allocation bounds. Run them in Release.

## SQL and Npgsql

- Every statement whose text depends on the table layout lives in `OutboxLayoutSql`, one instance per layout. Change a statement for both `SingleTable` and `Split`, and test both.
- Dispatch saves and the Batch writer use positional `NpgsqlBatchCommand` statements. Npgsql 10.0.3 retains prepared names across connection changes unless each batch command is reset by assigning its own `CommandText`. Keep the named parameters in the Array writer's combined INSERT and COMMIT command.
- A save ends with `COMMIT` in the same command. Its `1 / CASE` guard raises 22012 before the `COMMIT` when an outcome did not update its row.
- A failed reply does not prove that a commit failed. After a failed save, dispose the batch and read again; the same save is never sent on another connection.
- In a multi-statement command the server skips everything after the first error, and the reader reports the error when it reaches that statement. A marker result after a `COMMIT` is how `SaveAndReadNextAsync` knows the commit succeeded.
- `BEGIN ISOLATION LEVEL ...` has to come before the transaction's first query.

## Dispatch invariants

- A batch owns its payload memory until it is disposed. Every publish must have finished before the batch is disposed, on the error paths too. The one exception is a send that holds the payload through the message's `ContentLease` (`RabbitMqOutboxPublisherOptions.ZeroCopyBody`): the batch then leaves its slab to that hold and takes a new one.
- A publisher reports each outcome as an `OutboxPublishResult` and throws only for bugs and cancellation.
- A batch in which nothing was confirmed is an outage and spends no retries. Retries are for messages that fail while the broker works.
- Each phase of a batch has a time limit, because the batch holds a connection and row locks across broker I/O.
- The limit is a reused source (`OutboxPhaseDeadline`): reset with `TryReset` when it did not fire, replaced when it did. A token is valid until its call returns, so nothing keeps one.

## Schema

A schema change touches all of these: both migration sets (`Migrations/` and `Migrations/Split/` in `Princz.Outbox.Persistence.EFCore`), `outbox.sql` and `outbox-split.sql` in `Princz.Outbox.Persistence.Npgsql`, and `OutboxSchema.PostCreateSql` for what EF cannot express. A database made by `EnsureCreated` runs `PostCreateSql` afterwards.

## Packages and internals

- `Princz.Outbox.Abstractions` holds the contracts and references only the ULID package. The core (`Princz.Outbox`) references the Abstractions and no database, broker client or codec. `PackageBoundaryTests` fails when either rule breaks, or when a satellite references more than its own dependency.
- A namespace is its package's name. The Abstractions and the core share `Princz.Outbox`; the EF migrations keep `.Migrations` and `.Migrations.Split`. Folders inside a project group files and do not add namespace segments.
- Inside `Princz.Outbox.Persistence.*` and `Princz.Outbox.Transport.*`, the names `Npgsql` and `MassTransit` mean the library's own namespaces. Import the driver with a `using` at the top of the file, or write `global::Npgsql` and `global::MassTransit`.
- Each project except the Abstractions has a `Global.cs` that lists who sees its internals. The core lists the two persistence projects and all seven transports (RabbitMQ, RabbitMQ over AMQP 1.0, MassTransit, Kafka, Kafka over Dekaf, NATS and Wolverine). `InboxConsumer<T>` itself uses only the public `InboxProcessor`, so a consumer on another transport has what it has; the MassTransit publisher uses core internals. The Npgsql persistence project lists the EF Core one. These relationships are why the packages are released together. Each also lists the tests, `Outbox.Tuning`, `Princz.Outbox.Benchmark` and `E12.SplitLayout`. `Outbox.Comparisons` uses the public API only, which keeps its rows honest.
- A registration method lives in its package's own extension class, in the package's namespace.
