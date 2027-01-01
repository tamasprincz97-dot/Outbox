# BackgroundService

## Overview

This directory connects the PostgreSQL storage to the dispatcher that runs in `Princz.Outbox`. It has two parts.
`NpgsqlOutboxServiceCollectionExtensions` contains the dependency injection registrations. The other two classes are
notifiers: they wake the dispatcher soon after a commit when the producer runs in another process.

`NpgsqlOutboxNotifier` uses LISTEN/NOTIFY and needs a registration in both the producer and the dispatcher process.
`NpgsqlWalOutboxNotifier` reads the write-ahead log through logical replication, so the producers send nothing. Both only
shorten the delay. The dispatcher keeps polling, so a lost signal delays a message and never loses it.

## Interface

- `AddNpgsqlOutboxServices(services, dataSource, writerMode, dispatchDataSource, connections)` (public) registers the store,
  the unit-of-work provider, the `NpgsqlOutboxWriter` singleton, retention, the startup schema check, the dispatcher and
  `IOutbox`. It registers no serializer, no
  publisher, no hosted dispatch worker and no cleanup service; the application adds those itself.
  [NpgsqlOutboxServiceCollectionExtensions.cs:AddNpgsqlOutboxServices]
- `AddOutboxListenNotify(services, listenDataSource, channel)` (public) replaces the registered `IOutboxNotifier` with
  the LISTEN/NOTIFY notifier. The default channel is the name of the schema, so `outbox` by default.
  [NpgsqlOutboxServiceCollectionExtensions.cs:AddOutboxListenNotify] [NpgsqlOutboxNotifier.cs:DefaultChannel]
- `AddOutboxWalWatcher(services, connectionString, publication)` (public) replaces the registered `IOutboxNotifier` with
  the write-ahead log watcher. The default publication is `<schema>_wal`, so `outbox_wal` by default.
  [NpgsqlOutboxServiceCollectionExtensions.cs:AddOutboxWalWatcher] [NpgsqlWalOutboxNotifier.cs:DefaultPublication]
- `AddOutboxCompletion(services, completion)` (public) selects what happens to a published message. The default is
  `MarkProcessed`. [NpgsqlOutboxServiceCollectionExtensions.cs:AddOutboxCompletion]
- `AddOutboxStorageLayout(services, layout)` (public) selects the table layout for the store, the writer and retention. The
  default is `SingleTable`. With the EF Core registration the layout comes from the model, and a different value here
  throws when the store is first resolved. [NpgsqlOutboxServiceCollectionExtensions.cs:AddOutboxStorageLayout]
- `AddOutboxSchema(services, schema)` (public) selects the schema of all library tables for the store, the writer, retention,
  the inbox and the notifiers. A second call with another name throws. With EF Core the model holds the schema, and a different
  value here stops the start. [NpgsqlOutboxServiceCollectionExtensions.cs:AddOutboxSchema]
- `AddOutboxPartitioning(services, interval, ahead, runCleanupService)` (public) turns on partition maintenance. The
  defaults are 1 day and 7 intervals. The code documents it as experimental.
  [NpgsqlOutboxServiceCollectionExtensions.cs:AddOutboxPartitioning]
- `AddOutboxPartitioning(services, partitioning, runCleanupService)` (public) does the same with a whole
  `OutboxPartitioning`, so `DetachTimeout` and `MaxPartitions` reach the stores of both registrations; null means
  `OutboxPartitioning.Default`. `runCleanupService` has no default, so no earlier call becomes ambiguous. The other
  overload calls it. [NpgsqlOutboxServiceCollectionExtensions.cs:OutboxPartitioning? partitioning]
  [Princz.Outbox.Test/TestCases/OutboxPartitioningTests.cs:AddOutboxPartitioning_WithTheWholeRecord_SetsItsDetachTimeoutOnTheStoresOfBothPaths]
- The internal helpers `AddRetention`, `Configure`, `Lanes` and `RegisteredLayout` are shared with the EF Core package.
  [NpgsqlOutboxServiceCollectionExtensions.cs:RegisteredLayout]
- `NpgsqlOutboxNotifier(dataSource, channel, logger, timeProvider)` (public) exposes `SignalNewMessages`, `WaitAsync` and
  `Channel`. `Wake()` wakes only the local waiter and sends no NOTIFY. [NpgsqlOutboxNotifier.cs:NpgsqlOutboxNotifier]
- `NpgsqlWalOutboxNotifier(connectionString, layout, publication, logger, timeProvider, schema)` (public) exposes the same signal
  and wait methods, `Publication`, and `StatusInterval` (10 seconds by default).
  [NpgsqlWalOutboxNotifier.cs:NpgsqlWalOutboxNotifier]
- On both notifiers `DisposeAsync` waits until the connections are released, while `Dispose` only requests the stop. A
  `DisposeAsync` that follows an earlier `Dispose` returns without waiting. [NpgsqlWalOutboxNotifier.cs:DisposeAsync]
- `AddStandaloneOutbox(dataSource)` registers `IStandaloneOutbox` as a singleton with a writer of its own, and an
  `OutboxRegistration` for the start check. A second registration, also of the EF Core one, throws
  `InvalidOperationException`. [NpgsqlOutboxServiceCollectionExtensions.cs:AddStandaloneOutbox]
- `AddOutboxScheduleService()` (public) registers `OutboxScheduleService` (internal hosted service), which moves due scheduled messages
  into the outbox of the registered store. [NpgsqlOutboxServiceCollectionExtensions.cs:AddOutboxScheduleService]

## Invariants

Registration:

- The store, unit-of-work provider, retention, completion, layout and partitioning registrations use `TryAdd`, so the first
  call wins. [NpgsqlOutboxServiceCollectionExtensions.cs:TryAddSingleton]
- `AddNpgsqlOutboxServices` also records the unit-of-work provider as an `OutboxRegistration`, once however often it is
  called. The record resolves the provider at the startup check, so it compares the writer the host really uses, also one
  that the application registered or replaced itself. A provider that is not an `NpgsqlOutboxUnitOfWorkProvider`, and any
  provider in a host without a registered `IOutboxSerializer`, are not compared. Only the first store is dispatched, so a host with
  the worker logs an Error at start for a writer on another database or layout than the store reads. Nothing throws at
  registration. [NpgsqlOutboxServiceCollectionExtensions.cs:OutboxRegistration.Add]
- The two notifier registrations use `Replace`, so the last call wins. [NpgsqlOutboxServiceCollectionExtensions.cs:Replace]
- The producer and the dispatcher must use the same LISTEN/NOTIFY channel on the same database. This is not checked.
  With different names, the messages of another process wait for the next poll or for a wake-up that something else causes.
  [NpgsqlOutboxNotifier.cs:DefaultChannel]
- `AddNpgsqlOutboxServices` throws `InvalidOperationException` when `dispatchDataSource` is given but an `IOutboxStore` is
  already registered, because the argument would have no effect.
  [NpgsqlOutboxServiceCollectionExtensions.cs:dispatchDataSource]
- A custom `IOutboxStore` must implement `IOutboxRetention` or come with its own registration of it. Otherwise resolving
  `IOutboxRetention` throws `InvalidOperationException`. [NpgsqlOutboxServiceCollectionExtensions.cs:IOutboxRetention]
- The Lanes connection mode keeps up to `ConcurrentBatches` + 1 idle connections, the extra one for the retry lane. This is
  not a cap: it opens another connection when none is idle. It clears its
  data source's pool when a lane breaks, so it needs a dedicated dispatch data source. This is documented and not enforced.
  [NpgsqlOutboxServiceCollectionExtensions.cs:Lanes]
- `AddOutboxPartitioning` requires a schema created with `OutboxPartitioning.EnableSql` and the same interval. It also sets
  `OutboxOptions.MaxIdAge` to 1 day when it is null. [NpgsqlOutboxServiceCollectionExtensions.cs:MaxIdAge]
- After `EnableSql` has created the first partitions, only cleanup creates more. `runCleanupService: false` is therefore
  valid only when another process runs cleanup for the same database. It skips adding the cleanup service, not the
  startup check for less than one interval of partition headroom.
  [NpgsqlOutboxServiceCollectionExtensions.cs:runCleanupService]
- `synchronous_commit=off` is allowed on the dispatch data source. A server crash can then forget recent outcomes and send
  those messages again; saved messages are not affected. [NpgsqlOutboxServiceCollectionExtensions.cs:synchronous_commit]
- The caller owns every data source passed in. Nothing here disposes one.
  [NpgsqlOutboxServiceCollectionExtensions.cs:dataSource]

Both notifiers:

- A connection opens only on the first `WaitAsync`, and at most one loop starts, under `_gate`. A process that only produces
  therefore never holds a LISTEN or replication connection. [NpgsqlOutboxNotifier.cs:_listening]
- Every successful connect and every connection failure signals the local waiter once, so that messages committed while
  nobody listened are found. [NpgsqlOutboxNotifier.cs:ListenAsync]
- The reconnect delay doubles from 1 second to at most 30 seconds and starts again at 1 second after a successful connect.
  [NpgsqlWalOutboxNotifier.cs:failures]
- Channel and publication names must match `[a-z_][a-z0-9_]*` with at most 63 characters. The names are placed into SQL
  text, so this check must not be relaxed. [NpgsqlOutboxNotifier.cs:IsValidChannel]
- `_stop` is never disposed, because late signals and waiters still read its token. [NpgsqlWalOutboxNotifier.cs:_stop]
- The loops (`NOTIFY`, `LISTEN` and the watcher) start without the context of their first caller, through
  `ExecutionContext.SuppressFlow` around `Task.Run`. Started in it, a loop's connection would join the caller's
  `TransactionScope`: the caller's commit then fails, a `LISTEN` is undone with a rollback, and the watcher's new slot
  waits for the end of that transaction. The loop would also keep the caller's trace and `AsyncLocal` values for its life.
  [NpgsqlOutboxNotifier.cs:StartDetached]
  [Princz.Outbox.Test/TestCases/OutboxWriterPerformanceContractTests.cs:ListenNotify_FirstSignalInsideATransactionScope_IsSentAtOnce_AndTheScopeCommits]
  [Princz.Outbox.Test/TestCases/OutboxWalWatcherTests.cs:FirstWaitInsideATransactionScope_StaysOutOfIt]

LISTEN/NOTIFY:

- NOTIFY must stay outside the producer's transaction. A transaction that notifies takes a cluster-wide lock while it
  commits, which would serialize all producers. One background sender covers all signals since its previous NOTIFY.
  [NpgsqlOutboxNotifier.cs:SendAsync]
- After a failed NOTIFY the sender waits 1 second and does not send the failed signal again; only a later signal starts a new
  attempt. [NpgsqlOutboxNotifier.cs:LogNotifyFailed]
- The LISTEN data source must be one whose pool nothing clears, so not the dispatch source in Lanes mode. This is documented
  and not enforced. [NpgsqlOutboxNotifier.cs:Lanes]

Write-ahead log watcher:

- The server needs `wal_level = logical`, a free replication slot and a free WAL sender. The role needs `REPLICATION`, and
  the connection must not pass through a transaction pooler. Nothing checks this in advance; a failure is logged and
  retried. [NpgsqlWalOutboxNotifier.cs:wal_level]
- The replication slot must stay temporary. The server drops it with the connection, so a stopped dispatcher does not make
  the server keep WAL. [NpgsqlWalOutboxNotifier.cs:temporarySlot]
- While connected, the watcher confirms all received WAL every `StatusInterval`. Without that the server would keep every
  segment written since the connection opened. [NpgsqlWalOutboxNotifier.cs:ConfirmReceivedAsync]
- The watcher signals once per transaction that inserted outbox rows, and nothing is published from the log.
  [NpgsqlWalOutboxNotifier.cs:CommitMessage]
- An existing publication with the configured name is used without checking its definition. It must cover inserts on
  `outbox.outbox_messages`, or on `outbox.outbox_message_state` under the Split layout.
  [NpgsqlWalOutboxNotifier.cs:EnsurePublicationAsync]

## Side Effects

- The LISTEN notifier holds one connection for its life, runs `LISTEN` on it, and runs `SELECT 1` after 30 seconds of
  silence. [NpgsqlOutboxNotifier.cs:PingAfter]
- The LISTEN notifier sends `pg_notify` with an empty payload on a pooled connection, with `synchronous_commit` off for that
  transaction. [NpgsqlOutboxNotifier.cs:_notifySql]
- The LISTEN notifier runs up to two background loops: one that listens and one that sends.
  [NpgsqlOutboxNotifier.cs:_sending]
- The watcher holds one replication connection and creates a temporary slot named `outbox_wal_` plus a GUID.
  [NpgsqlWalOutboxNotifier.cs:CreatePgOutputReplicationSlot]
- The watcher creates the publication when it is missing, which needs ownership of the table and `CREATE` on the database.
  It never drops the publication. From PostgreSQL 15 only the id column is published.
  [NpgsqlWalOutboxNotifier.cs:PUBLICATION]
- The watcher opens a separate connection without pooling before every connect, to look up the publication.
  [NpgsqlWalOutboxNotifier.cs:_setupConnectionString]
- Connection and NOTIFY failures are logged at Warning, and each reconnect at Information. The gauge
  `outbox.wake_connected` follows the connection. [NpgsqlOutboxNotifier.cs:LogListenFailed]
  [NpgsqlOutboxNotifier.cs:LogListenReconnected] [NpgsqlWalOutboxNotifier.cs:LogWalWatchReconnected]
- `AddNpgsqlOutboxServices` registers the hosted service `OutboxSchemaCheck`, which queries the database at startup and can
  stop the host from starting. [NpgsqlOutboxServiceCollectionExtensions.cs:OutboxSchemaCheck]
- `AddOutboxPartitioning` also registers the cleanup service, unless `runCleanupService` is false.
  [NpgsqlOutboxServiceCollectionExtensions.cs:AddOutboxCleanupService]
- `OutboxScheduleService` asks the database every `RetryPollInterval`, or earlier when the next message is due, on a pooled
  connection. After a move it adds to `outbox.messages_enqueued` and signals the notifier. An error is logged and delays the next try; it
  never stops the host. [OutboxScheduleService.cs:LogScheduleMoveFailed]
  [Princz.Outbox.Test/TestCases/ScheduledMessagesTests.cs:ANotifierThatFails_AndAnErrorOfTheDatabase_DoNotStopTheService]

## Verification

Both commands run from the repository root and need Docker (Testcontainers).

- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Narrowed: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxWalWatcherTests|FullyQualifiedName~OutboxWriterPerformanceContractTests|FullyQualifiedName~OutboxRegistrationCompatibilityTests|FullyQualifiedName~OutboxDispatchDataSourceTests|FullyQualifiedName~OutboxPartitioningTests|FullyQualifiedName~OutboxOptionsValidatorTests|FullyQualifiedName~OutboxDispatchTargetCheckTests"`
