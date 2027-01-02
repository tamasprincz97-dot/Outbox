# Database area: long material (2027-01-02, code at 7da34c95)

Labels: MEASURED (own probe, counts only), READ (file or URL), REASONED. Probe scripts and outputs are in
`database/`. Probes ran on postgres:17.11-alpine, postgres:19.0-alpine and SQL Server 2025
CU11 in containers with one session unless stated. No time is used as evidence.

## 1. PostgreSQL statements of the hot path (READ unless marked)

| Statement | Where | Index | Round trips | Judgement |
|---|---|---|---|---|
| Outbox insert (unnest, VALUES, COPY) | `OutboxStorageLayout.cs:296-315` | PK, partial fresh | 1, or shares one with the group | Nothing to gain |
| Group: markers, recorded SQL, events | `NpgsqlRecordedBatch.cs` | PK + `IX_inbox_messages_processed` | 1 for up to 16 messages | The second marker index is task DBT-2 |
| Claim fresh | `:220-225` | `IX_outbox_messages_fresh` | 1, with BEGIN | 117 buffers for 100 (RECORDED); lower bound by `FreshClaimBound` |
| Claim due | `:226-232` | `IX_outbox_messages_due` | 1 | Good |
| Complete | `:233-249` | PK | 1, with COMMIT | Never HOT, by design: the column is in the partial index predicates |
| Schedule move | `OutboxScheduleMover.cs` | `IX_scheduled_messages_due` | 3 for up to 500 messages | 0.006 a message when full: leave it |
| Inbox purge | `:184-189` | `IX_inbox_messages_processed` | 1 per 1,000 markers | The WAL and the vacuum after it are the cost: DBT-2 |
| Outbox purge | `:481-488` | PK range | 1 per 1,000 | Closed (`DeleteMessage` exists) |
| Session reset | Npgsql `NpgsqlConnector.cs:2672-2758` (v10.0.3) | - | 0, up to 7 statements ahead of the next command | DBT-4 |

## 2. What new versions offer

| Feature | Use here |
|---|---|
| PG 17 MERGE RETURNING, streaming I/O, smaller vacuum memory | None needed in our SQL. Vacuum gains by itself |
| PG 18 asynchronous I/O (`io_method=worker` is the default) | Vacuum, sequential and bitmap scans gain by themselves. The claim is an index scan of cached pages |
| PG 18 skip scan | No statement lacks its leading column |
| PG 18 `uuidv7()`, `RETURNING OLD/NEW` | Ids must exist before the insert (payload, trace). No statement reads the old row back |
| PG 18 `autovacuum_vacuum_max_threshold` (100 million) | Starts the inbox vacuum after about 9 h at 3,000/s; the repository knows it (`performance-ideas-2026-12-22.md`, idea 14) |
| **PG 19, released 2026-11-19** (https://www.postgresql.org/docs/19/release-19.html) | `NOTIFY` wakes only listeners of the channel; lz4 is the TOAST default; JIT is off by default; parallel index vacuum by autovacuum, off by default (`autovacuum_max_parallel_workers` = 0, MEASURED), with the table parameter `autovacuum_parallel_workers`; `pg_stat_autovacuum_scores`; `REPACK (CONCURRENTLY)` replaces pg_repack advice. `outbox.sql` runs twice on 19.0 without an error (MEASURED). `ON CONFLICT DO SELECT` would save one statement of the one-line idempotent call only: not worth a second SQL text |
| Npgsql 11.0 (https://www.npgsql.org/doc/release-notes/11.0.html) | Multiplexing and large objects removed, DI package merged, pool metric label changed. No new fast path. The suite already runs on it (`ci/test-npgsql-11.sh`), and `NpgsqlOutboxDataSourceExtensions.cs:50` avoids the removed property |
| Npgsql 10.0.4 | On nuget.org; the repository has 10.0.3 as its floor, and a floor should stay low |

## 3. Inbox: today against time slices

`inbox.sql`: 3 million markers in groups of 16 with time-ordered ids, each group its own transaction, one session, PostgreSQL 17.11, MEASURED.

| Figure | Today | Slices with BRIN |
|---|---:|---:|
| WAL of the insert, commit included, B/marker | 241.6 | 175.6 (-27%) |
| Disk, B/marker | 123.3 (heap 60.2, key 40.6, time index 22.5) | 100.9 (-18%) |
| WAL to purge, B/marker (after a checkpoint) | 173.1 | see below |
| WAL of the vacuum after it, B/marker | 65.7 | none |
| Emptying 1 million expired markers, WAL in total | 238.8 MB | 108,504 B as detach and drop, 47,376 B as `TRUNCATE` |
| Whole life of a marker, WAL | 480 B | about 176 B (-63%) |
| Buffers to check that a slice has expired | - | 30 |
| Buffers of one insert of 16 | 149 | 186 |

`slices.sql`: 522 weekly slices (10 years) and two catch-alls, MEASURED: 1,572 relations, 16 MB empty; an insert of 16 with the kept generic plan
opens one slice and its key (2 relation locks), the second one in a session reads 50 buffers; 16 random v4 ids open 3 relations at most in that run (15 of 16 in the top
catch-all); `TRUNCATE` locks only the slice and its indexes, not the parent; an id of an emptied slice is still accepted.
`DETACH CONCURRENTLY` is refused when a DEFAULT partition exists (MEASURED, error text), which is why there is no DEFAULT partition and no DROP.

```sql
CREATE TABLE outbox.inbox_messages (
    processed_on_utc timestamptz NOT NULL DEFAULT clock_timestamp(),
    message_id uuid NOT NULL,
    consumer_id integer NOT NULL,
    CONSTRAINT "PK_inbox_messages" PRIMARY KEY (message_id, consumer_id),
    CONSTRAINT "CK_inbox_messages_message_id_not_empty" CHECK (message_id <> '00000000-0000-0000-0000-000000000000')
) PARTITION BY RANGE (message_id);
-- inbox_messages_low   FROM (MINVALUE)  TO (bound of the first Monday)      foreign ids
-- inbox_messages_p...  one for each week, ten years, made once
-- inbox_messages_high  FROM (last bound) TO (MAXVALUE)                      random ids
-- each slice:  CREATE INDEX ... USING brin (processed_on_utc) WITH (pages_per_range = 32);   low and high: btree, as today
```

Cleanup, for each slice whose end is older than `InboxRetentionDuration`:

```sql
SET LOCAL lock_timeout = '2s';
SELECT EXISTS (SELECT 1 FROM outbox.inbox_messages_p20270104 WHERE processed_on_utc >= $1);  -- BRIN
LOCK TABLE outbox.inbox_messages_p20270104 IN ACCESS EXCLUSIVE MODE;  -- then ask once more
TRUNCATE outbox.inbox_messages_p20270104;
```

If a younger marker is there (a message handled long after its creation, or a random id that fell into the week), the slice is left, and after
twice the retention its expired markers are deleted row by row. So a marker never goes before its time.

Retention compared: Wolverine keeps handled messages 5 minutes by default (`DurabilitySettings.cs:894`), MassTransit's EF inbox 30 minutes
(`EntityFrameworkOutboxConfigurator.cs:31`), this library 32 days (`OutboxOptions.cs:233`), because a dead letter can be replayed for 30 days.
That is a stronger promise and up to about 9,000 times more rows, so the inbox is our largest table at a high rate: 1.1 TB for one consumer at 3,000/s (guide, "Retention at a high rate").
Wolverine's own inbox partitioning is by status, off by default, and moves each row to another partition when it is handled (`DurabilitySettings.cs:693-707`).

### 3.1 Upgrade of an existing database (`upgrade.sql`, MEASURED with 300,000 markers on 17.11)

The present table becomes the lowest slice. It is not rewritten (same file), the whole change wrote 44,240 B of WAL, all markers stay, and a marker that is there is still refused
through the new parent.

```sql
ALTER TABLE outbox.inbox_messages ADD CONSTRAINT ck_low CHECK (message_id < '<first bound>') NOT VALID;   -- a Monday at least a week ahead
ALTER TABLE outbox.inbox_messages VALIDATE CONSTRAINT ck_low;      -- reads the table, blocks no insert; fails where a random id is above the bound
BEGIN;
ALTER TABLE outbox.inbox_messages RENAME TO inbox_messages_low;
ALTER TABLE outbox.inbox_messages_low RENAME CONSTRAINT "PK_inbox_messages" TO "PK_inbox_messages_low";
CREATE TABLE outbox.inbox_messages (LIKE outbox.inbox_messages_low INCLUDING DEFAULTS, CONSTRAINT "PK_inbox_messages" PRIMARY KEY (message_id, consumer_id)) PARTITION BY RANGE (message_id);
ALTER TABLE outbox.inbox_messages ATTACH PARTITION outbox.inbox_messages_low FOR VALUES FROM (MINVALUE) TO ('<first bound>');
-- then the weekly slices and inbox_messages_high
COMMIT;
```

A database that holds random (v4, NewId) message ids cannot take this way, because the check fails. It keeps the present table. The secondary indexes belong to each slice and not to the parent, so the low slice keeps
its btree. Not tested: prepared statements of running hosts across the swap, and grants, which the new parent needs again.

## 4. Creating the tables at the start

Three simultaneous runs of `outbox.sql` on an empty database: two fail with `duplicate key value violates unique constraint "pg_namespace_nspname_index"` and
`"pg_type_typname_nsp_index"`. With `SELECT pg_advisory_lock(...)` in front all three end without an error (MEASURED, PostgreSQL 17.11). Several replicas of a new service
start together, so the lock is part of the feature and not a refinement.

### 4.1 One statement for the start check (ran on 17.11: found a dropped index and a table with autovacuum off)

```sql
SELECT w.name, CASE WHEN c.oid IS NULL THEN 'missing' WHEN NOT i.indisvalid THEN 'invalid' END AS problem
FROM unnest(ARRAY['IX_outbox_messages_fresh','IX_outbox_messages_due','IX_inbox_messages_processed','IX_scheduled_messages_due']) AS w(name)
LEFT JOIN pg_class c ON c.relname = w.name AND c.relnamespace = to_regnamespace('outbox') LEFT JOIN pg_index i ON i.indexrelid = c.oid
WHERE c.oid IS NULL OR NOT i.indisvalid
UNION ALL
SELECT c.relname, 'autovacuum is off' FROM pg_class c WHERE c.relnamespace = to_regnamespace('outbox') AND c.relkind = 'r' AND c.reloptions && ARRAY['autovacuum_enabled=off','autovacuum_enabled=false']
UNION ALL
SELECT c.relname, 'storage settings of the library are missing' FROM pg_class c WHERE c.relnamespace = to_regnamespace('outbox') AND c.relname IN ('outbox_messages','scheduled_messages') AND c.relkind = 'r' AND c.reloptions IS NULL;
```

## 5. SQL Server

### 5.1 Versions (READ)

- Microsoft.Data.SqlClient 8.0.0, 2026-11-26: https://github.com/dotnet/SqlClient/blob/main/release-notes/8.0/8.0.0.md . Wolverine's main pins 7.1.2 (`Directory.Packages.props:182`).
- SQL Server 2025: optimized locking needs accelerated database recovery, is off by default on a server of one's own, and needs READ_COMMITTED_SNAPSHOT for its second half;
  `UPDLOCK` keeps its row locks anyway: https://learn.microsoft.com/en-us/sql/relational-databases/performance/optimized-locking . So the claim gains nothing from it, the update does.

### 5.2 Tables (ran on SQL Server 2025 CU11)

```sql
CREATE TABLE outbox.outbox_messages (
  position bigint IDENTITY NOT NULL,
  id uniqueidentifier NOT NULL,
  type_id int NOT NULL, content_format smallint NOT NULL, content_encoding smallint NOT NULL,
  retry_count int NOT NULL DEFAULT 0,
  next_retry_at datetime2(3) NULL, processed_on_utc datetime2(3) NULL, failed_permanently_on_utc datetime2(3) NULL,
  trace_parent binary(55) NULL, correlation_id uniqueidentifier NULL, error nvarchar(2000) NULL,
  metadata varbinary(max) NULL, content varbinary(max) NOT NULL,
  CONSTRAINT PK_outbox_messages PRIMARY KEY CLUSTERED (position) WITH (OPTIMIZE_FOR_SEQUENTIAL_KEY = ON));
CREATE UNIQUE INDEX UX_outbox_messages_id ON outbox.outbox_messages(id);
CREATE INDEX IX_outbox_messages_fresh ON outbox.outbox_messages(position)
  WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL;
CREATE INDEX IX_outbox_messages_due ON outbox.outbox_messages(next_retry_at, position)
  WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NOT NULL;
ALTER TABLE outbox.outbox_messages SET (LOCK_ESCALATION = DISABLE);
CREATE TABLE outbox.inbox_messages (
  message_id uniqueidentifier NOT NULL, consumer_id int NOT NULL,
  processed_on_utc datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(),
  CONSTRAINT PK_inbox_messages PRIMARY KEY NONCLUSTERED (message_id, consumer_id));
CREATE CLUSTERED INDEX CX_inbox_messages ON outbox.inbox_messages(processed_on_utc);
CREATE TYPE outbox.id_list AS TABLE (id uniqueidentifier NOT NULL PRIMARY KEY);
CREATE TYPE outbox.position_list AS TABLE (position bigint NOT NULL PRIMARY KEY);
```

Why an identity as the clustered key: `uniqueidentifier` sorts by its last six bytes first, which are random in a version 7 id. 200,000 rows in groups of 100 (MEASURED): 8,858 pages
clustered by the id against 6,281 + 1,632 for the unique index, and 209 MB against 187 MB of log. The price: an identity value is taken before the commit, so a later one can be visible first. The claim does not use a
lower bound, so no row is lost by it.

### 5.3 Claim and completion

```sql
SELECT TOP (@n) position, id, type_id, retry_count, content_format, content_encoding, trace_parent, correlation_id, metadata, content
FROM outbox.outbox_messages WITH (INDEX(IX_outbox_messages_fresh), UPDLOCK, READPAST, ROWLOCK)
WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL
ORDER BY position;

UPDATE m SET processed_on_utc = SYSUTCDATETIME()
FROM outbox.outbox_messages m JOIN @positions p ON p.position = m.position;
```

MEASURED with 90,000 processed rows in front of 10,000 pending ones, 1 KB each: without the index hint the claim of 100 reads 15,097 pages, with fresh full statistics 15,114, because the
optimizer walks the clustered key; with the hint 318. It holds 200 key locks (U), 100 in each index. A second session gets the next 100 at once, and an insert is not held up. Marking 100 rows logs 31,720 B, deleting them 152,120 B,
because a delete logs the row: on SQL Server `MarkProcessed` is the cheap completion, the opposite of PostgreSQL.

Lock escalation begins at about 5,000 locks for a statement, which is why it is switched off for the table (from memory, not read or measured here).

### 5.4 One round trip for a group

| Way | Result (MEASURED, SqlClient 8.0.0, counted by `sys.dm_exec_connections`) |
|---|---|
| `SqlBatch` with `BEGIN TRANSACTION` and `COMMIT` as commands | **Error 266**: each command is a call of `sp_executesql`, which must leave the transaction count as it was |
| `BeginTransactionAsync`, `SqlBatch`, `CommitAsync` | 3 round trips, 1,740 B/message in groups of 16 |
| One `SqlCommand` with one text, each recorded statement through `EXEC sp_executesql` | **1 round trip**, 1,501 B/message without any reuse of objects |

```sql
SET XACT_ABORT ON; BEGIN TRANSACTION;
INSERT outbox.inbox_messages(message_id, consumer_id) SELECT id, @c FROM @ids;              -- 2627 = duplicate, everything rolls back
EXEC sp_executesql N'UPDATE dbo.orders SET n = n + @p0 WHERE id = @p1', N'@p0 int, @p1 int', @s0p0, @s0p1;
-- ... one line for each recorded statement
INSERT outbox.outbox_messages(...) SELECT ... FROM @events;
COMMIT TRANSACTION;
```

The repeated group of a duplicate failed with 2627 and left the business row unchanged (MEASURED). A statement that fails in the middle of a group was not tested: that probe stopped on a parameter mistake of its own.
REASONED: the exception does not name the inner statement, so the library must keep a step variable in `TRY/CATCH`. At most 2,100 parameters go in one request, so a group of 16 may use about 130 for each message. PostgreSQL takes 129 B/message for a group of 16 with one insert and one event each, which is not the same work and is a tuned path, so this is no comparison of the databases (`messaging-performance-guide-2026-12-31.md`, 3.2).

Not chosen: memory-optimised tables (no `READPAST` queue pattern, a filegroup of their own, limits on Azure tiers), native `json` and `vector` (the payload is bytes that are not queried), `SqlBulkCopy` (its own round trips, pays
off far above 100 rows), `MERGE` (needs `HOLDLOCK`), Service Broker and Change Tracking (a second system to run; polling plus the in-process signal is enough). All REASONED.

### 5.5 What plugs in and what leaks

| Part | State |
|---|---|
| `IOutboxStore`, `IOutboxReadBatch`, `IOutboxRetention`, `IInboxRepository`, `IInboxProcessingSession` (`DbTransaction`), `IOutboxUnitOfWork(Provider)`, `IStandaloneOutbox`, `IOutboxNotifier` | Neutral. Dispatcher, retries, isolation by destination, metrics and all seven transports work on them. Only comments in `Princz.Outbox` name Npgsql |
| `OutboxSavedOutcomes SaveAsync(ReadOnlyMemory<Guid>)` | By id. The SQL Server batch keeps the positions of its rows itself |
| `IOutbox`, `BatchOutbox`, `StandaloneOutbox`, `TransactionOutbox`, `NpgsqlOutboxWriter`, LISTEN/NOTIFY, WAL watcher, schedule mover, partitions, start checks | In the Npgsql package |
| `Princz.Outbox.Persistence.EFCore` | Npgsql provider, model and interceptor SQL |
| `Princz.Messaging` | References the Npgsql package; 2,281 of 3,397 lines are in files that name an Npgsql type. Public: `TransactionContext.Connection` is an `NpgsqlConnection`, `UseNpgsql`; `RecordedSql` writes `$1` and follows PostgreSQL's lexer |

### 5.6 Honest cost of two databases

- The Npgsql package has 8,710 lines without migrations, the EF package 3,201 (counted). The smallest SQL Server package is estimated at 2,000 to 2,500 lines (REASONED).
- Every statement, plan, lock and retention rule must be measured again: the pages and log figures above already turn two decisions around (index hint, completion mode).
- CI: one more image (2.2 GB unpacked, needs 2 GB of memory) and one more layout of the suite; the store, retention, inbox and recovery tests need a second run, and each later feature needs two SQL texts.
- The image needs the acceptance of Microsoft's licence; the Developer edition is free for tests.
- The project's own estimate is 20 to 30 days for outbox and inbox (`2026-11-26-feature-gaps-and-interop.md`, G12); messaging on top is REASONED at two to three weeks more.

### 5.7 The others on SQL Server

| | Claim | Writes | Creates its tables |
|---|---|---|---|
| MassTransit SQL transport | Stored procedure `FetchMessages`: CTE `WITH (ROWLOCK, READPAST, UPDLOCK)`, then an UPDATE with lock id and lease, OUTPUT into a table variable with 28 columns (`SqlServerDatabaseMigrator.cs:853-990`) | One call for each message | Yes, `AddSqlServerMigrationHostedService` |
| MassTransit EF outbox | `SELECT TOP 1 * ... WITH (UPDLOCK, ROWLOCK, READPAST) ORDER BY Created`, one outbox at a time (`SqlServerLockStatementFormatter.cs:38`) | EF `SaveChanges`, row by row sends | No, the user's EF migration |
| Wolverine | Sends from memory, table as backup; recovery by owner id; queues pop with `DELETE ... OUTPUT` and `UPDLOCK, READPAST, ROWLOCK` (`SqlServerQueueSql.cs:72`) | TVP of ids, several statements; clustered on a `uniqueidentifier` | Yes, by default (`AutoBuildMessageStorageOnStartup` = CreateOrUpdate) |

Sources: https://github.com/JasperFx/wolverine at 832ded6e (2027-01-01), https://github.com/MassTransit/MassTransit develop at 42e28676 (2026-12-13; the source there is the 8.x line, the source of 9.3.2 was not read).
