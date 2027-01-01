# Storage

## Overview

This directory is the dispatcher's view of PostgreSQL. A store claims a batch of messages by locking their rows, and the
read batch holds that connection, transaction and set of locks while the dispatcher publishes. Saving the outcomes and
committing ends the batch. If the process dies in between, PostgreSQL releases the locks and another dispatcher reads the
same messages, so delivery is at least once.

Messages are read through two lanes: Fresh for messages that wait for no retry (never tried, released without an outcome,
or replayed alone), and Due for retries whose time has come and for dead letters replayed in bulk.
`NpgsqlOutboxStore` contains the shared behaviour. `NpgsqlPooledOutboxStore` takes a connection from the Npgsql pool for
each batch, and `NpgsqlLaneOutboxStore` keeps a few connections open. Every statement that depends on the table layout is
in `OutboxLayoutSql`, which has one instance for the SingleTable layout and one for the Split layout. The remaining files
cover retention, optional range partitioning by id, the schema parts that EF Core cannot express, and a schema check at
startup.

## Interface

Stores:

- `NpgsqlOutboxStore` (public, abstract) implements `IOutboxStore` and `IOutboxRetention`. Its constructors are
  `private protected`, so other assemblies cannot derive from it. [NpgsqlOutboxStore.cs:NpgsqlOutboxStore]
- `ClaimEarlyAsync` (`IOutboxEarlyClaimStore`) looks at no more than 100,000 waiting rows and then claims the marked ones among
  them, in one transaction. Its commands are not prepared. [NpgsqlOutboxStore.cs:ClaimEarlyAsync]
- `CountPausedAsync` counts the marked rows among the first 100,000 waiting ones, on a connection of its own.
  [NpgsqlOutboxStore.cs:CountPausedAsync]
- `ReadBatchAsync(batchSize, lane, ct)` locks and reads up to `batchSize` messages of one lane.
  [NpgsqlOutboxStore.cs:ReadBatchAsync]
- `GetDeadLettersAsync(limit, ct)`, `ReplayAsync(id, ct)` and `GetBacklogAsync(ct)` are the administrative calls. Replay
  returns the number of rows it reset. The store's `ReplayWindow` limits the age of the id, by the clock of PostgreSQL.
  [NpgsqlOutboxStore.cs:ReplayAsync] [NpgsqlOutboxStore.cs:ReplayWindow]
- `CountDeadLettersAsync(filter, ct)` and `ReplayManyAsync(filter, ct)` are the dry run and one run of a replay of many. `AttemptsLeft`
  is `MaxAttempts` - 1, at least 1; a store built by hand reports null, because it has no options.
  [NpgsqlOutboxStore.cs:CountDeadLettersAsync] [NpgsqlOutboxStore.cs:ReplayManyAsync]
- `PurgeAsync(processedBefore, failedBefore, inboxBefore, batchSize, ct)` deletes old outbox and inbox rows, and maintains
  partitions on partitioned tables. [NpgsqlOutboxStore.cs:PurgeAsync]
- The init-only properties `Completion`, `Layout`, `Partitioning`, `TimeProvider` and `Logger` configure a store that is
  built by hand. The registrations set the same values through the internal `Configure`, which also sets
  `StrictContentLeases` from `OutboxOptions`. A store built by hand cannot turn that check on.
  [NpgsqlOutboxStore.cs:Configure]
- `NpgsqlPooledOutboxStore(dataSource)` (public) is the default store. [NpgsqlPooledOutboxStore.cs:NpgsqlPooledOutboxStore]
- `NpgsqlLaneOutboxStore(dataSource, lanes)` (public) keeps up to `lanes` idle connections open with prepared commands.
  [NpgsqlLaneOutboxStore.cs:NpgsqlLaneOutboxStore]
- Internal constructors of both stores take a factory for an unopened template connection instead of a data source. The EF
  Core package uses them. [NpgsqlPooledOutboxStore.cs:createTemplate]
- `NpgsqlOutboxReadBatch` (internal) is the `IOutboxReadBatch` the stores return. `SaveAsync` saves the outcomes and
  commits; `SaveAndReadNextAsync` also claims the next fresh batch in the same round trip.
  [NpgsqlOutboxReadBatch.cs:SaveAndReadNextAsync]
- A read that finds no rows returns the shared `EmptyOutboxReadBatch` (internal) instead. It holds no connection, its save
  does nothing, and it rejects every outcome. [NpgsqlOutboxReadBatch.cs:EmptyOutboxReadBatch]
- `NpgsqlOutboxReadCommand` and `NpgsqlOutboxSaveCommand` (internal) are the pooled commands of a batch. An
  `IOutboxDispatchSession` lends them and takes the connection back. [NpgsqlOutboxCommands.cs:NpgsqlOutboxSaveCommand]
- `FreshClaimBound` (internal) is a store's lower id bound for fresh claims. `GetBacklogAsync` sets it, `ReplayAsync`
  clears it, and while there is one the read and the chained claim send `FreshReadFrom` with the bound as `$2`, otherwise
  `FreshRead`. [FreshClaimBound.cs:FreshClaimBound] [NpgsqlOutboxStore.cs:FreshBound]

Configuration:

- `OutboxStorageLayout` (public enum): `SingleTable` (the default) or `Split`. [OutboxStorageLayout.cs:OutboxStorageLayout]
- `OutboxCompletion` (public enum): `MarkProcessed` (the default), `DeleteMessage`, or `DeleteInline`, which deletes
  rows with a stored payload of at most 2,000 bytes and marks larger ones. [OutboxStorageLayout.cs:OutboxCompletion]
- `OutboxDispatchConnections` (public enum): `Pooled`, or `Lanes`, which is marked obsolete.
  [OutboxDispatchConnections.cs:OutboxDispatchConnections]
- `UseOutboxDispatchSettings(builder, concurrentBatches, connections)` (public) sets the connection string options of a data
  source that only the dispatcher uses. [NpgsqlOutboxDataSourceExtensions.cs:UseOutboxDispatchSettings]

Schema and partitioning:

- `OutboxSchemaName` (internal) holds the rule for the name of the schema and what follows from it: the publication and the
  partition lock key. `In(sql, schema)` moves SQL that is written for `outbox`. Every public method and property that takes a
  schema calls `Validate` before it builds SQL. [OutboxSchemaName.cs:Validate]
- `NpgsqlOutboxStore.Schema` (public, default `outbox`) selects the schema of the store. [NpgsqlOutboxStore.cs:Schema]
- `OutboxSchema.CreateSql(layout, schema)` (public) returns the packed script for a schema. Its migration history is in that
  schema; for `outbox` the text is the packed file. [OutboxSchema.cs:CreateSql]
- `OutboxSchema.PostCreateSql(layout, schema)` (public) returns the statements that complete a schema created by EF Core.
  [OutboxSchema.cs:PostCreateSql]
- `OutboxSchema.PayloadCompressionSql(layout, schema)` (public) returns the idempotent statement that puts the payload column
  (`content` of `outbox_messages`, or of `outbox_message_records` under Split) and its partitions on lz4. `PostCreateSql`
  includes it, and the EF migrations `OutboxPayloadCompression` and `OutboxSplitPayloadCompression` run it on older
  databases. [OutboxSchema.cs:PayloadCompressionSql]
- `OutboxSchema.MetadataColumnSql(layout, schema)` (public) returns the idempotent statement that adds the `metadata`
  column to the table and its partitions, detached ones included. The library's migrations run it, and so do those of an
  application with its own context. [OutboxSchema.cs:MetadataColumnSql]
- `OutboxSchema.ScheduledMessagesSql(schema)` (public) returns the idempotent statements that create `scheduled_messages` and its
  index. `PostCreateSql` includes them, and the newest migration of each set runs them on older databases.
  [OutboxSchema.cs:ScheduledMessagesSql]
- `OutboxScheduleSql` (internal) holds the statements of the scheduled messages, and `OutboxScheduleMover` (internal) moves due ones
  into the outbox of a store. [OutboxScheduleMover.cs:MoveAsync]
- `OutboxSchema.ChurnFillFactorSql(layout, fillFactor, schema)` (public) returns an optional statement for the heap fillfactor;
  `PostCreateSql` does not include it. The extra space can help updates, including retries, but not rows deleted on
  completion. [OutboxSchema.cs:ChurnFillFactorSql]
- `OutboxSchema.FreshFilter` and `OutboxSchema.ChurnStorageParameters` (public) are the partial-index predicate and the
  autovacuum settings that the EF Core model also uses. [OutboxSchema.cs:ChurnStorageParameters]
- `OutboxPartitioning` (public record) holds `Interval` (1 day), `Ahead` (7), `MaxPartitions` (48) and `DetachTimeout`
  (2 minutes). `DetachTimeout` also limits each scan of `outbox.partition_guard`, alone or inside `finish_partition`. The
  registrations raise `DetachTimeout` to max(2 minutes, 2 * `PublishBatchTimeout` + `BatchReadTimeout`) when that is larger,
  and keep a larger value set by the application.
  [OutboxPartitioning.cs:WithDetachTimeout]
- `DetachTimeout` must be positive and at most 4,294,967 s (about 49.7 days), because Npgsql arms `CancelAfter` with the
  command timeout. The store's `Partitioning` and `AddOutboxPartitioning(partitioning, runCleanupService)` throw
  `ArgumentOutOfRangeException` for another value, and the validator refuses a derived value above it.
  [OutboxPartitioning.cs:DetachTimeoutProblem]
  [Princz.Outbox.Test/TestCases/OutboxPartitioningTests.cs:DetachTimeout_OutsideWhatNpgsqlTakes_IsRefusedWhereItIsGiven]
  [Princz.Outbox.Test/TestCases/OutboxPartitioningTests.cs:LargestDetachTimeout_WorksForEveryMaintenanceCommand]
- `OutboxPartitioning.EnableSql(layout, interval, ahead, schema)` (public) returns the script that converts empty outbox tables into
  partitioned ones. [OutboxPartitioning.cs:EnableSql]
- `OutboxPartitioning.FunctionsSql` (public) creates or replaces the SQL functions that maintenance calls. `EnableSql`
  includes it. A package upgrade does not change the functions already installed in a database; running this script does.
  `FunctionsSqlFor(schema)` is the same for another schema.
  [OutboxPartitioning.cs:FunctionsSql]
- `OutboxLayoutSql` (internal) holds the SQL text. `For(layout, schema)` returns one shared instance for each pair. The
  stores, the writers and the
  write-ahead log watcher use it. [OutboxStorageLayout.cs:OutboxLayoutSql]
  `InsertIfAbsent` and `StoredMessage` are the two statements of the one-line call. [OutboxStorageLayout.cs:InsertIfAbsent]
- `OutboxSchemaCheck` (internal hosted service) compares the store's configuration with the database at startup.
  [OutboxSchemaCheck.cs:OutboxSchemaCheck]
- `OutboxRegistration` (internal record) is where an `AddOutboxServices` context or the unit-of-work provider saves: a name
  for the log, a key, and a function that returns an unopened connection and the layout, or null when there is nothing to
  compare. `Add` keeps one record per key. [OutboxRegistration.cs:OutboxRegistration]
- `CreateUnopenedConnection()` (internal) returns an unopened connection to what the store reads: from its data source, or
  a clone of its template. [NpgsqlOutboxStore.cs:CreateUnopenedConnection]

## Invariants

Claiming and saving:

- Outcomes can be saved only on the connection and transaction that read the batch. The row locks last until that
  transaction ends, so nothing may reconnect or commit in between. [NpgsqlOutboxReadBatch.cs:SaveAsync]
- A claim locks with `FOR NO KEY UPDATE SKIP LOCKED`, so concurrent dispatchers take different rows. Under Split only state
  rows are locked, and the records are read without a lock. [OutboxStorageLayout.cs:FreshRead]
- The Fresh lane is ordered by id and the Due lane by `next_retry_at`, id. The order relies on time-ordered ids (ULID or
  UUIDv7), which the writers check. [OutboxStorageLayout.cs:DueRead]
- A fresh claim with a bound reads only ids at or above it; without one it sends the old text and reads everything. A
  backlog query that started at most 15 s after the previous one sets the bound at or below the oldest pending fresh row it
  saw (locked rows included) and at least 10 s before the query started, with the time taken before the query is sent, so
  no row the query saw is hidden. The bound is used for 15 s after its query started. A query that finds a pending fresh
  row below the previous bound turns the bound off for 10 minutes, and a replay turns it off until the next query. A query
  after a longer pause, or the first one, sets no bound. A row that becomes visible later with an older id is therefore
  claimed after the next query, not at once. The due lane has no bound.
  [FreshClaimBound.cs:Observed] [NpgsqlOutboxStore.cs:GetBacklogAsync] [OutboxStorageLayout.cs:FreshReadFrom]
- A query sets a bound only while the highest share of NULL `processed_on_utc` in the statistics of the outbox tables and
  partitions with at least 1,000 rows is at most 0.5, or there are none. With more pending rows the planner would run the
  bounded text on the primary key, past every completed row, so the query sets no bound and the claims run as before until
  an ANALYZE (autovacuum's, after 1,000 changed rows) says otherwise. Smaller tables and the partitioned parents' statistics
  do not count; a table whose statistics the role may not read counts as all pending. With `DeleteMessage` nearly every
  live row is pending, so the bound stays off; the table stays small and the vacuum cleans its index. `DeleteInline` does
  the same for rows up to 2,000 stored bytes and keeps larger ones as `MarkProcessed` does.
  [FreshClaimBound.cs:MaxPendingShare] [OutboxStorageLayout.cs:PendingShareSql]
- The bound is a single immutable object that is swapped whole, so concurrent claims never read half of one, and a claim
  allocates nothing to read it. It sits in a sub-select, so its value does not move the plan to the primary key. Each text
  has its own pooled command and chained batches, so a bound that comes and goes prepares nothing again.
  [FreshClaimBound.cs:State] [OutboxStorageLayout.cs:SELECT $2::uuid] [NpgsqlOutboxCommands.cs:FreshFrom]
- A batch accepts one save. A second save, or a save after a failed or rejected one, throws `InvalidOperationException`; a
  save after disposal throws `ObjectDisposedException`. [NpgsqlOutboxReadBatch.cs:BeginSave]
- Each outcome must belong to the batch, and a message has at most one outcome. The check runs before any SQL is sent.
  Messages without an outcome are only counted; the commit leaves them for a later read.
  [NpgsqlOutboxReadBatch.cs:RequireOwned]
- Each outcome statement must change exactly the rows it names. On a mismatch its guard divides by zero (SQLSTATE 22012), the
  `COMMIT` in the same batch does not run, and the save throws `InvalidOperationException`. A change to these statements must
  keep the guard. [OutboxStorageLayout.cs:Complete]
- A save without outcomes sends `SELECT 1` before `COMMIT`, so that an aborted transaction is reported instead of being
  rolled back silently. [NpgsqlOutboxCommands.cs:ProbeSql]
- In a chained save the order is: outcomes, `COMMIT`, `BEGIN`, a marker row, the next claim. Once the reader has reached the
  marker the save counts as committed, so a later failure is not reported as a failed save.
  [NpgsqlOutboxReadBatch.cs:committed]
- A chained read happens only for the Fresh lane and only with at least one outcome. When it returns messages, the next batch
  takes over the connection and the transaction. [NpgsqlOutboxReadBatch.cs:_handedOver]
- After disposal a batch reports zero messages, and its indexer throws, because its pooled buffers may already belong to
  another batch. [NpgsqlOutboxReadBatch.cs:Count]
- A failure's `RetryCount` must not be below -1 (-1 is a deferral of a row never charged), `Error` must not be null
  and `RetryAfter` must not be negative. A null `RetryAfter` dead-letters the message. [NpgsqlOutboxCommands.cs:RetryAfter]
- A save batch that moves to another connection must have its command texts assigned again, for the reason described in
  [Utils](../../Utils/EGM.md). Only the lane store keeps the connection reference that makes this unnecessary.
  [NpgsqlOutboxCommands.cs:_preparedOn]

Store lifetime:

- `Layout`, `Completion` and `Partitioning` are set once, before the first use. `Layout` and `Partitioning` must match the
  schema. [NpgsqlOutboxStore.cs:Layout]
- `PurgeAsync` throws `InvalidOperationException` when `Partitioning` is set on plain tables. Partitioned tables without
  `Partitioning` are maintained with the default values, and one warning is logged. [NpgsqlOutboxStore.cs:Maintenance]
- `PurgeAsync` detects once per store whether the tables are partitioned and keeps the result. After running
  `EnableSql`, restart every process that runs cleanup, because a store that has already purged the plain tables creates
  no partitions. `PurgeAsync` also throws when only some of the outbox tables are partitioned.
  [NpgsqlOutboxStore.cs:ModeAsync]
- The caller owns the data source. Disposing the store releases its commands, buffers and idle connections, and later calls
  throw `ObjectDisposedException`. [NpgsqlOutboxStore.cs:ThrowIfDisposed]
- The lane count should be `ConcurrentBatches` + 1, the extra one for the retry lane. A connection returned above that limit
  is given back to the Npgsql pool. [NpgsqlLaneOutboxStore.cs:CreateIdle]
- When a batch ends on a lane whose connection broke, the lane store clears the data source's whole pool and drops every idle
  lane. Use a data source that nothing else shares. An idle lane found broken by the next read is only dropped.
  [NpgsqlLaneOutboxStore.cs:ClearPool]
- `UseOutboxDispatchSettings` sets `No Reset On Close`, turns off enlistment in an ambient `TransactionScope`, and sets
  a maximum pool size of `concurrentBatches` + 3. Use it only for a data source that the dispatcher owns.
  [NpgsqlOutboxDataSourceExtensions.cs:NoResetOnClose]
- It also sets the minimum pool size (`concurrentBatches` + 1 for Pooled, 0 for Lanes), turns pooling on and
  multiplexing off, and sets a keepalive of 30 seconds. These overwrite existing values. Multiplexing is set by
  name and only where the connection string builder knows it: Npgsql 11 has no such setting, and the property compiled
  against 10.0.3 is missing there. The application name `outbox-dispatcher` is set only when none is set. [NpgsqlOutboxDataSourceExtensions.cs:MinPoolSize]

SQL text and schema:

- The Single and Split instances of `OutboxLayoutSql` must keep the same parameter positions and the same eleven read columns.
  The readers and writers use positions, so a difference is not caught at compile time.
  [OutboxStorageLayout.cs:OutboxLayoutSql]
- Under Split, insert the record and state together in one transaction, record first. Delete state first, then the
  record. No foreign key enforces the pair. Both lanes lock and limit state rows **before** joining records. A pending
  state row without a record consumes a slot on every read but yields no message to complete and has no retention
  timestamp to purge. A full batch of such rows at the head of a lane can return an empty result and stall that lane.
  [OutboxStorageLayout.cs:Split] [OutboxStorageLayout.cs:CROSS JOIN LATERAL]
- The outbox purge walks by id. Each batch must pass the largest id it deleted as the next start, otherwise the purge scans
  the rows it keeps again for every batch. [OutboxStorageLayout.cs:PurgeProcessed]
- The inbox purge walks by `processed_on_utc`. Each batch must pass the largest time it deleted as the next start, otherwise
  it walks over the index entries of the rows that earlier batches deleted. The start is inclusive because times are not
  unique: rows of one time can span batches, so only a short batch ends the pass, not an unchanged time.
  [OutboxStorageLayout.cs:InboxPurgeSql]
- A purge position lives only inside one pass and must never be stored. Rows that were locked, or that committed behind the
  position, are found by the next pass, which starts from the beginning. [NpgsqlOutboxStore.cs:PurgeAsync]
- After `EnsureCreated`, run `PostCreateSql` on plain tables **before** `EnableSql` copies their indexes. Otherwise
  Split retains EF's linking foreign key and lacks the fresh index, and startup rejects the incomplete schema.
  [OutboxSchema.cs:PostCreateSql] [OutboxPartitioning.cs:EnableSql]
- Repeat `PostCreateSql` only while the tables are plain. PostgreSQL rejects its storage parameters on partitioned
  indexes and, for Split, on the partitioned state table. `ChurnFillFactorSql` likewise fails on a partitioned parent.
  [OutboxSchema.cs:ALTER INDEX] [OutboxSchema.cs:ChurnFillFactorSql]
- `MetadataColumnSql` changes everything or nothing. All its locks together wait at most 5 s (55P03), and it refuses with
  55000 while the detach of a partition is not finished. [OutboxSchema.cs:MetadataColumnSql]
  [Princz.Outbox.Test/TestCases/OutboxMetadataSchemaTests.cs:OutboxMetadataSchemaTests]
- `PayloadCompressionSql` alone works on partitioned tables too: PostgreSQL does not pass `SET COMPRESSION` from a
  partitioned parent to its existing partitions, so it sets the parent first and then each attached partition. Partitions
  that `create_partitions` makes later copy the parent's method (`LIKE ... INCLUDING COMPRESSION`); ATTACH does not copy it.
  [OutboxSchema.cs:PayloadCompressionOf] [OutboxPartitioning.cs:INCLUDING COMPRESSION]
- `PayloadCompressionSql` reads only the catalog before its ALTER, so it takes no lock on a server without lz4 or on a
  column (and partitions) already on lz4. Otherwise its ALTERs wait for their ACCESS EXCLUSIVE locks at most 5 s in all,
  parent and partitions together (the parent stays locked while each partition waits), or the caller's `lock_timeout`
  when that is shorter. The caller's `lock_timeout` is restored afterwards, also inside a transaction, or by the rollback
  when the wait fails with 55P03. [OutboxSchema.cs:v_limit_ms]
  [Princz.Outbox.Test/TestCases/OutboxPhysicalSchemaTests.cs:PayloadCompressionSql_OnAPartitionedTable_HasOneLockLimitForAllPartitions]
  [Princz.Outbox.Test/TestCases/OutboxPhysicalSchemaTests.cs:PayloadCompressionSql_Blocked_KeepsAShorterLockTimeoutOfTheCaller]
- `ReplayAsync` commits with `synchronous_commit = on` even when the data source turns it off, because a lost replay would
  leave the message dead-lettered without a trace. [NpgsqlOutboxStore.cs:synchronous_commit]
- `ReplayManyAsync` commits the same way. It throws `ArgumentOutOfRangeException` for a `FailedBefore` after the store's
  `TimeProvider`, because letters that fail again would then be replayed without end. [NpgsqlOutboxStore.cs:FailedBefore]
- A replay of many takes at most 1,000 rows, ordered by failure time, with `FOR NO KEY UPDATE SKIP LOCKED`, and sets `retry_count` to
  1 and `next_retry_at` to the current time. The due lane has no lower bound, so it does not clear the fresh claim bound.
  [OutboxStorageLayout.cs:ReplayManySql]
- The filter's times select by `failed_permanently_on_utc` over the dead-letter index, never by id, because a message can be much older
  than its failure. The replay window is a bound on the id, computed again in every statement. The dry run counts the letters
  below it apart. Under Split the type is read with one primary key probe of the records for each letter left.
  [OutboxStorageLayout.cs:FilterSql] [OutboxStorageLayout.cs:SplitTypeId]
  [Princz.Outbox.Test/TestCases/OutboxLayoutTests.cs:ReplayMany_AndItsDryRun_ReadTheDeadLetterIndex]
- The dead-letter count in the backlog stops at 10,001. [OutboxStorageLayout.cs:DeadLetterCountCap]
- `OldestPending` returns the fresh time, the due time, the dead-letter count and the statistics' share of pending rows as
  four columns; the store reports the earlier time, and only the fresh time and the share move the bound. The share comes
  from `pg_stats` and `pg_class` and costs about 7 ms with 200 partitions of at least 1,000 rows.
  [OutboxStorageLayout.cs:OldestPending] [NpgsqlOutboxStore.cs:GetBacklogAsync]
- The startup check throws, and so stops the host, for a missing outbox table of the configured layout, half-partitioned
  tables, a DEFAULT partition, an incomplete Split schema, or partitioning configured on plain tables. An unreachable database
  only logs a warning. The check then runs every 5 s until the database answers, and logs Critical what would have failed the
  start; it does not stop the running host. [NpgsqlOutboxStore.cs:CheckSchemaAsync] [OutboxSchemaCheck.cs:ExecuteAsync]
  [Princz.Outbox.Test/TestCases/OutboxPartitioningTests.cs:SchemaCheck_OnAnUnreachableDatabase_RunsAgainWhenItAnswers]
- `OutboxSchemaCheck` stops the start when a registration has another schema than the store.
  [OutboxRegistration.cs:CheckSchemasAsync]
  [Princz.Outbox.Test/TestCases/OutboxSchemaTests.cs:TwoSchemasInOneProcess_StopTheStart]
- Once the host has started, it also logs the tables with their schema. [OutboxSchemaCheck.cs:LogTables]
- Once the host has started, `OutboxSchemaCheck` logs one Information entry with the active settings. It builds no
  service and lets no exception out: the wake and the publisher are named from the registration, and the options are read only
  in a host that runs the worker or the cleanup. [OutboxSchemaCheck.cs:StartedAsync]
  [Princz.Outbox.Test/TestCases/OutboxDispatchTargetCheckTests.cs:StartedHost_NamesItsRegistrations_AndBuildsNoneOfThem]
- The missing-table check runs first. Its error names every missing table and the script that creates it, and names the other
  layout when the database has that layout's tables. It does not look for the inbox and the types table. A table without the `metadata` column fails it too.
  [NpgsqlOutboxStore.cs:CheckTablesAsync]
  [Princz.Outbox.Test/TestCases/OutboxPartitioningTests.cs:SchemaCheck_NamesEachMissingTable_AndItsScript]
- In a host that runs the worker, a startup check that passed then compares every recorded registration with the store. When
  the database was unreachable at the start, this waits too, until the later check has passed. The same
  layout, host, port and database is silent and opens nothing. A different layout logs Error. Different addresses ask
  both servers for the postmaster start time and the database oid, and an identity that differs logs Error. A
  registration that cannot be checked within 5 s in all, counted from the first question to a server, or whose function
  throws, logs a warning and the next registration is still checked; only the host's own cancellation stops startup. Each
  function runs in a service scope of its own, and a scoped service that throws on dispose logs the same warning. The
  reference is the store, not the first registration, so a store built by hand and a dispatch data source are compared as
  they are. [OutboxRegistration.cs:CheckAsync] [OutboxSchemaCheck.cs:OutboxWorkerMarker]
- Npgsql does not cancel a startup that the server never answers, so the check gives up the wait and leaves the open to
  the connection's own `Timeout`; the abandoned ask disposes its clone, and its fault is observed, so it is not reported
  as an unobserved task exception. [OutboxRegistration.cs:IdentityAsync]
- The Split check resolves `outbox."IX_outbox_message_state_fresh"` by name. It rejects a constraint named
  `FK_outbox_message_state_outbox_message_records_id` only if it is a foreign key from `outbox.outbox_message_state`
  to `outbox.outbox_message_records`. A matching name alone does not stop startup.
  [NpgsqlOutboxStore.cs:CheckSplitSchemaAsync]

Partitioning:

- `EnableSql` creates the first partitions, and after that only cleanup creates them. If no instance runs cleanup for
  `Interval` * `Ahead`, inserts fail with SQLSTATE 23514. [OutboxPartitioning.cs:Ahead]
- There must be no DEFAULT partition. The application role must own the outbox tables and have `CREATE` on their schema.
  [OutboxPartitioning.cs:DEFAULT]
- `EnableSql` works only on empty tables. It raises SQLSTATE 55000 when a row exists, and leaves tables that are already
  partitioned unchanged. [OutboxPartitioning.cs:EnableSql]
- An attached partition of `outbox_messages`, or of the Split state table, is detached only when its upper bound is not
  later than the cutoff for processed messages and `outbox.partition_guard` finds no row that retention would keep. The
  guard runs again after the detach, and the partition is attached again if it fails.
  [OutboxPartitioning.cs:partition_guard]
- A detach that timed out or was cancelled is finalized first in the next cleanup, without a check, and the partition is
  then judged like any other detached one. [OutboxPartitioning.cs:MaintainAsync]
- A partition that is already detached is judged by the guard alone, without the check of its upper bound. Do not detach
  a partition by hand to keep its rows. Under Split, a detached records partition is attached again when its state twin
  is attached or is attached again by the guard, and is dropped without a guard when the twin is gone.
  [OutboxPartitioning.cs:finish_partition]
- On partitioned tables the row purge deletes only inside partitions that are past the cutoff for processed messages and
  had to stay. [OutboxPartitioning.cs:PurgeBound]
- Each maintenance transaction sets `lock_timeout` to 2 seconds, takes the advisory lock without waiting, and then locks the
  parent tables, records before state. `DETACH ... CONCURRENTLY` must run outside any transaction.
  [OutboxPartitioning.cs:InPrologueAsync]
- Under Split the state partition is detached first. The records partition follows without a guard of its own: when its
  state twin is standalone, or when the twin is gone and the upper bound of the records partition is past the cutoff. In
  the second case it is dropped without any guard. [OutboxPartitioning.cs:MaintainAsync]
- A maintenance step is skipped when another instance holds the advisory lock, on the SQLSTATEs listed in `Tolerated`, or on
  a client timeout. The guard scan is such a step. A skip leaves that partition, and the cleanup goes on with the others
  and with the row and inbox purge, except in the PostgreSQL 18 case below. The next cleanup repeats it. Skips are logged at
  Debug, except the three below. Other errors of a step propagate. [OutboxPartitioning.cs:Tolerated]
- A guard scan, or the scan inside `finish_partition`, that takes longer than `DetachTimeout` is logged as a warning with
  the partition and the limit. Its drop is skipped. A partition skipped by the guard stays attached, so the row purge
  deletes its expired rows with `DELETE`, one batch at a time.
  [Princz.Outbox.Test/TestCases/OutboxPartitioningTests.cs:GuardScan_LongerThanDetachTimeout_SkipsOnlyItsPartition_AndTheCleanupGoesOn]
  [Princz.Outbox.Test/TestCases/OutboxPartitioningTests.cs:FinishScan_LongerThanDetachTimeout_IsSkippedWithAWarning]
- A scan that the server cancels (57014 without a cancel by the caller), for example by a `statement_timeout` shorter than
  `DetachTimeout`, is skipped the same way and logged as a warning with the partition and PostgreSQL's message. That
  warning does not name `DetachTimeout` as the limit. [OutboxPartitioning.cs:LogPartitionScanCanceled]
  [Princz.Outbox.Test/TestCases/OutboxPartitioningTests.cs:Scan_EndedByTheServersStatementTimeout_IsSkippedWithAWarning]
- When a client timeout closes the connection (the server answers the cancel later than Npgsql waits for it), the cleanup
  opens it again after the ensure step, before each partition, before the last step of a partition, and before the row
  purge. [OutboxPartitioning.cs:ReopenAsync]
  [Princz.Outbox.Test/TestCases/OutboxPartitioningTests.cs:LateCancel_InTheEnsureStepOrARecordsDetach_TheCleanupGoesOn]
- A column added to a parent with a plain `ALTER TABLE` (`MetadataColumnSql` also visits the detached ones) does not reach a detached partition, nor one whose detach is not finished. That table then
  cannot be attached again (42804). While it holds rows that retention keeps, such as pending
  ones, it is skipped in every cleanup with a warning that names it and quotes PostgreSQL's message, which names the column,
  and its pending rows are not sent until somebody adds the column to it; without such rows it is dropped. On Split the
  finish step attaches both twins, and the warning names the one whose attach failed, read from the statement in the
  error's context, with or without the schema (it is left out when `outbox` is on the search_path); when the context does
  not show it, the warning names both. On PostgreSQL 17 the FINALIZE of a pending detach works and the attach fails.
  On PostgreSQL 18 the FINALIZE fails too, the partition stays pending, and no other partition of that parent can be
  detached (55000): no partition is dropped until the column is added. The row and inbox purge still run.
  [Princz.Outbox.Test/TestCases/OutboxPartitioningTests.cs:Standalone_WithoutAColumnOfTheParent_IsSkipped_AndTheCleanupGoesOn]
  [Princz.Outbox.Test/TestCases/OutboxPartitioningTests.cs:Standalone_OnSplitWithoutAColumnOfTheRecordsParent_TheWarningNamesTheRecordsTable]
  [OutboxPartitioning.cs:LogSkipped]
  [Princz.Outbox.Test/TestCases/OutboxPartitioningTests.cs:PendingDetach_WithoutAColumnOfTheParent_Warns_AndTheInboxPurgeRuns]
- `OutboxOptions` validation fails when the interval, retention, id age, clock skew and timeouts do not fit the partitioning.
  The exact rules are in `Validate`. [OutboxPartitioning.cs:Validate]
- `MaxPartitions` is checked at validation from an estimate. At run time, exceeding it only logs an error.
  [OutboxPartitioning.cs:MaxPartitions]

- One transaction moves scheduled messages: a try-lock with the schema in its key, a count of at most `Cap` (500) fresh outbox rows, and one
  statement that deletes and inserts. Without room it moves nothing, or `Floor` (50) messages when the caller says that they have
  waited long enough. [OutboxScheduleMover.cs:Cap]
  [Princz.Outbox.Test/TestCases/ScheduledMessagesTests.cs:AMove_OnlyFillsTheRoom_AndTheFirstDueGetsTheLowestId]
- A moved row gets a new id of that moment, because `FreshClaimBound`, retention and partitions read the time from it. The wire id is in the
  metadata from the time of scheduling. [OutboxScheduleSql.cs:Move]
- The statement that cancels has no `SKIP LOCKED`, so that it waits for a move and answers correctly. What is due is decided
  by `statement_timestamp()` and never by a clock of a process. [OutboxScheduleSql.cs:Cancel]
  [Princz.Outbox.Test/TestCases/ScheduledMessagesTests.cs:ACancelDuringAMove_WaitsForItsEnd_AndThenTellsTheTruth]
- The start check wants `scheduled_messages` only in a host with `AddOutboxScheduleService`. [NpgsqlOutboxStore.cs:CheckScheduleTableAsync]

## Side Effects

- A read opens a READ COMMITTED transaction and locks rows in `outbox.outbox_messages`, or in `outbox.outbox_message_state`
  under Split. [NpgsqlOutboxStore.cs:ReadBatchAsync]
- A save updates or deletes the batch's rows and commits, in one round trip plus preparation when needed. With partitioning
  it first sets `plan_cache_mode` for the transaction. [NpgsqlOutboxCommands.cs:CustomPlansSql]
- `GetBacklogAsync` sets the store's fresh claim bound, and a `ReplayAsync` that reset a row clears it. Both read the
  store's `TimeProvider`. [NpgsqlOutboxStore.cs:Observed] [NpgsqlOutboxStore.cs:Clear]
- `PurgeAsync` deletes from the outbox tables and from `outbox.inbox_messages`, in batches and without a surrounding
  transaction. [NpgsqlOutboxStore.cs:InboxPurgeSql]
- Partition maintenance creates, detaches and drops tables in the schema of the store. Their names are the table name, `_p` and the
  14 digits of the UTC start time (`yyyyMMddHHmmss`). It takes the transaction-scoped advisory lock `0x4F7574626F785054`.
  [OutboxPartitioning.cs:PartitionLockKey]
- The pooled store rolls back an empty read in a background task and does not log its errors.
  [NpgsqlOutboxReadBatch.cs:EndInBackgroundAsync]
- The lane store holds open connections for its whole life, and they count against the data source's pool.
  [NpgsqlLaneOutboxStore.cs:_idle]
- Each store keeps a pool of message buffers, and the pooled store also keeps pools of commands.
  [NpgsqlPooledOutboxStore.cs:_saves]
- Maintenance writes a process-wide value that backs the `outbox.partition.headroom` gauge.
  [OutboxPartitioning.cs:PartitionHeadroomSeconds]
- The registration check logs one Error per registration that this host never dispatches. It names the registration
  and both outboxes as host:port/database (layout), never a user name, password or connection string; hosts that each carry
  a port get no default port. A registration it cannot check logs one warning with the exception.
  [OutboxRegistration.cs:LogOutboxNotDispatched] [OutboxRegistration.cs:LogOutboxTargetCheckSkipped]
- Logs cover only the schema check, the registration check and partition maintenance. Low headroom is logged at Critical by
  the startup check and at Error by maintenance. [NpgsqlOutboxStore.cs:LogPartitionHeadroomCritical]
- The startup check also logs at Critical when the tables are partitioned and the process registers neither the cleanup
  service nor `AddOutboxPartitioning`. [NpgsqlOutboxStore.cs:LogPartitionsNotMaintained]
- `PayloadCompressionSql` affects only rows written after it; stored rows keep their compression and bytes.
  [OutboxSchema.cs:PayloadCompressionSql]
- The SQL returned by `PostCreateSql` and `EnableSql` has no effect until the caller executes it. `EnableSql` then takes
  ACCESS EXCLUSIVE locks and recreates the outbox tables. [OutboxPartitioning.cs:EXCLUSIVE]

## Verification

All commands run from the repository root and need Docker (Testcontainers).

- Run: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release`
- Narrowed, stores and batches: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxStoreContractTests|FullyQualifiedName~OutboxChainedReadTests|FullyQualifiedName~OutboxRowLockOwnershipTests|FullyQualifiedName~OutboxDispatchDataSourceTests|FullyQualifiedName~OutboxDispatchTargetCheckTests|FullyQualifiedName~OutboxFreshClaimBoundTests"`
- Narrowed, SQL, schema and retention: `dotnet test Princz.Outbox.Test/Princz.Outbox.Test.csproj -c Release --filter "FullyQualifiedName~OutboxLayout|FullyQualifiedName~OutboxPhysicalSchemaTests|FullyQualifiedName~RetentionTests|FullyQualifiedName~OutboxPartitioningTests"`
