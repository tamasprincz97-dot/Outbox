# Inbox

## Overview

The inbox makes message handling idempotent. Before a consumer processes a message, it claims the pair of message id and
consumer id by inserting a marker row in the transaction that also carries its business writes. A second delivery of the
same message is skipped while the committed marker exists.

There are two ways to use it. `NpgsqlInbox` claims on a connection and a transaction that the caller already owns, for
handlers with their own unit of work. `AddNpgsqlInboxServices` registers an `IInboxRepository` that opens the connection and
the transaction itself. Both run the same SQL, which is in the [Npgsql repository directory](./Repository/Npgsql/EGM.md).

## Interface

- `NpgsqlInbox.TryClaimAsync(connection, transaction, messageId, consumerId, ct)` (public) returns true when the message is
  new and false when its marker already exists. [NpgsqlInbox.cs:TryClaimAsync]
- `NpgsqlInbox.TryClaimManyAsync(connection, transaction, messageIds, consumerId, ct)` (public) claims a group in one
  statement and returns the ids that are new. [NpgsqlInbox.cs:TryClaimManyAsync]
- An internal overload of `TryClaimAsync` takes a lock-wait limit in milliseconds. The EF Core package calls it; the public
  methods apply no limit. [NpgsqlInbox.cs:lockWaitMilliseconds]
- Await the value of either public claim method exactly once, and do not read it with a blocking call before it completes.
  Both come from pooled async builders that reuse the state after the first read. This is documented and not enforced.
  [NpgsqlInbox.cs:pool]
  [Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxInsert.cs:PoolingAsyncValueTaskMethodBuilder]
- `AddNpgsqlInboxServices(services, dataSource)` and `AddNpgsqlInboxServices(services, dataSource, lockWaitTimeout)`
  (public) register the repository as a singleton `IInboxRepository`.
  [NpgsqlInboxServiceCollectionExtensions.cs:AddNpgsqlInboxServices]
- A handler on the registered repository inserts events with `NpgsqlOutboxWriter.InsertAsync(session, ...)`; the session
  wakes the dispatcher after its commit. A handler on `NpgsqlInbox` calls `NotifyCommitted` after its own commit.
  [Princz.Outbox.Persistence.Npgsql/Outbox/UnitOfWork/Npgsql/NpgsqlOutboxWriter.cs:NpgsqlSession]
- Subdirectory: [Repository](./Repository/EGM.md) holds the repository implementation and the marker inserts.
  [NpgsqlInboxServiceCollectionExtensions.cs:NpgsqlInboxRepository]

## Invariants

- Process a message only when its claim succeeded, and do so in the same transaction. The marker then commits together with
  the business writes, and a rollback removes it so that a redelivery can claim the message again. This is documented and
  not enforced. [NpgsqlInbox.cs:transaction]
- Keep markers for every possible redelivery, including dead-letter replay. After cleanup deletes a marker, the same
  message can be processed again. `OutboxOptions.InboxRetentionDuration` defaults to 30 days.
  [Princz.Outbox/Outbox/Options/OutboxOptions.cs:InboxRetentionDuration]
- `AddNpgsqlInboxServices` registers neither retention nor cleanup. Even a consumer-only database needs a process
  with an outbox store providing `IOutboxRetention` and `AddOutboxCleanupService` for automatic deletion. The
  [store](../Outbox/Storage/EGM.md) deletes markers in `PurgeAsync`.
  [NpgsqlInboxServiceCollectionExtensions.cs:AddNpgsqlInboxServices]
  [Princz.Outbox.Persistence.Npgsql/Outbox/Storage/OutboxStorageLayout.cs:InboxPurgeSql]
- The caller commits or rolls back. The claim methods do neither. [NpgsqlInbox.cs:TryClaimAsync]
- Acknowledge the delivery to the broker, or store its offset, only after the commit. Otherwise a crash between the two
  loses the message. [NpgsqlInbox.cs:Acknowledge]
- `NpgsqlInbox` and `InboxProcessor` reject `Guid.Empty` with `ArgumentException` before issuing SQL. The registered
  `IInboxRepository` does not validate ids. A direct call with an empty id fails at the database check constraint.
  [NpgsqlInbox.cs:Empty] [Princz.Outbox/Inbox/InboxProcessor.cs:ProcessAsync]
  [Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxRepository.cs:BeginProcessingAsync]
- `transaction.Connection` must be the supplied connection, otherwise `ArgumentException` is thrown. Npgsql runs a command
  on the connection's active transaction and does not check the pair itself. [NpgsqlInbox.cs:ReferenceEquals]
- `consumerId` must stay the same for a consumer across restarts and deployments, for example
  `InboxConsumerId.Of(typeof(MyHandler))`. This is documented and not enforced. [NpgsqlInbox.cs:consumerId]
- A concurrent claim of the same key waits for the transaction that holds it. At isolation levels above READ COMMITTED,
  PostgreSQL can report a serialization failure instead. [NpgsqlInbox.cs:serialization]
- Under a retrying execution strategy, the claim and the handler must be retried as one unit on a new transaction.
  [NpgsqlInbox.cs:retrying]
- After a handler fails within a group, roll back and process the group one message at a time to find the failing message.
  [NpgsqlInbox.cs:TryClaimManyAsync]
- After argument checks, `NpgsqlInbox.TryClaimManyAsync` returns an empty set for an empty group without issuing SQL.
  Calling `IInboxRepository.BeginBatchProcessingAsync` directly instead runs the insert and returns null for that group.
  [NpgsqlInbox.cs:FrozenSet]
  [Princz.Outbox.Persistence.Npgsql/Inbox/Repository/Npgsql/NpgsqlInboxRepository.cs:BeginBatchProcessingAsync]
- Only one non-keyed `IInboxRepository` may be registered. Repeating the call with the same data source and timeout changes
  nothing; any other existing registration throws `InvalidOperationException`.
  [NpgsqlInboxServiceCollectionExtensions.cs:InboxRepositoryRegistration]
- `lockWaitTimeout` is validated at registration. Null keeps the database's own setting; when a limit is reached, the claim
  throws `InboxClaimTimeoutException` and the message should be redelivered.
  [NpgsqlInboxServiceCollectionExtensions.cs:lockWaitTimeout]
- The caller keeps ownership of the data source. The registration never disposes it.
  [NpgsqlInboxServiceCollectionExtensions.cs:ownership]

## Side Effects

- A claim inserts into `outbox.inbox_messages` on the caller's transaction, and the new marker blocks other claims of the
  same key until that transaction ends. [NpgsqlInbox.cs:TryInsertAsync]
- Registration adds two singleton descriptors to the service collection and opens no connection.
  [NpgsqlInboxServiceCollectionExtensions.cs:Singleton]

## Verification

Both commands run from the repository root and need Docker (Testcontainers).

- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Narrowed: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~InboxCallerTransactionTests|FullyQualifiedName~InboxProcessingTests|FullyQualifiedName~OutboxRegistrationCompatibilityTests"`
