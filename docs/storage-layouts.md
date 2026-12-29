# Storage layouts and partitioning

The outbox has two table layouts and an optional partitioned mode. All three choices are made when the database is created; none can be converted later. A different choice means a new database.

| Choice | How | Default |
|---|---|---|
| Layout `SingleTable` | `outbox.sql` or the `OutboxDbContext` migrations | yes |
| Layout `Split` (immutable `outbox_message_records` + mutable `outbox_message_state`) | `outbox-split.sql` or the `OutboxSplitDbContext` migrations, plus `AddOutboxStorageLayout(OutboxStorageLayout.Split)` on the Npgsql path | no |
| Id-range partitioning (experimental), either layout | `OutboxPartitioning.EnableSql(layout, interval, ahead)` once, on the new, empty database, plus `AddOutboxPartitioning(interval, ahead)` in every process | no |

## Choosing a layout

**E12 core results (2026-11-10, [write-up](performance/experiments-2026-11-10-e12.md); 99 of 126 runs, stopped early):**

| WAL per message, median | 256 B | 1 KiB | 4 KiB JSON | 64 KiB | M |
|---|---:|---:|---:|---:|---:|
| SingleTable, MarkProcessed (`L1-U`) | 1,157 | 2,719 | 3,290 | 71,643 | 2,252 |
| SingleTable, fillfactor 50 (`L1-UF`) | 1,102 | 2,588 | 3,214 | 71,462 | 2,180 |
| SingleTable, DeleteMessage (`L1-D`) | 662 | 1,452 | 1,744 | 76,480 | 1,406 |
| Split, MarkProcessed (`S-U`) | 992 | 1,766 | 2,043 | 71,105 | 1,699 |

- **SingleTable stays the default.** At profile M Split writes about 22% less WAL than the better SingleTable arm; the rule needs 25%. Drain, claim p99 and size pass.
- **Split is recommended for 1-4 KiB payloads with MarkProcessed or retries** (32-36% less WAL). At 256 B and 64 KiB it gains about 10% and 0%: use SingleTable. Without a need for history, SingleTable with DeleteMessage is the cheapest below 64 KiB.
- **DeleteState**, a Split-only mode that deleted the state row and kept the record as history, saved 10.6% over MarkProcessed against a required 15%. It was removed.
- **fillfactor 50** saves 2-5% and roughly doubles the heap: not recommended. Nothing sets a heap fillfactor by default; `OutboxSchema.ChurnFillFactorSql(layout, fillFactor)` returns the statement for a measurement. (Superseded 2026-11-12: the measurement of the next section's paragraph on `fillfactor` replaces this line; with 5-minute checkpoints fillfactor 70 is an option for MarkProcessed rows near 1 KiB.) `toast_tuple_target = 128` (`L1-T`) wrote 59% more WAL: rejected.
- Caveats: no per-record WAL breakdown (pg_walinspect missing), retention ran only about twice per run, and the producer committed 10 messages at a time (realistic: 1-5).

The rules E12 applied, fixed before the data:

- **Default switch:** Split becomes the default only if, at profile M (80% 500 B, 18% 4 KB, 2% 64 KB) with MarkProcessed, it writes at least 25% less WAL per message than the better of SingleTable and SingleTable with `fillfactor = 50` (non-overlapping ranges over three runs), drains at 0.95x or better, has claim p99 at most 1.2x, ends no larger, and is no more than 10% worse on WAL at 256 B.
- **Per payload size and completion mode:** Split is recommended where it wins WAL by at least 25%; SingleTable (or SingleTable with DeleteMessage) where Split loses or lands within 10%; "either" in between.
- **DeleteState** had to win WAL over MarkProcessed under Split by at least 15% with claim p99 at most 1.1x. It did not.
- **`fillfactor` and `lz4`** (`lz4` was measured in E14 on 2026-11-11 and not adopted: it compressed that JSON to 1.90x against pglz's 2.06x at 16 kB, [write-up](performance/experiments-2026-11-11-e14.md). E14 did not measure the time that compression takes; there `lz4` wins, see [payload column compression](performance/options.md#payload-column-compression); since 0.2.0 the payload column uses it) are documented as options where they win at least 10% WAL or drain throughput without raising claim p99 by more than 10%. Fillfactor did not, so that question was closed. It is open again since 2026-11-11: on a quiet table fillfactor 50 cut the completion's WAL from 764 to 240 B per row at 512 B, which E12's totals do not show, and E12 had no per-record breakdown to say why. The arms `L1-UF`, `L1-UF60` and `L1-UF70` apply `OutboxSchema.ChurnFillFactorSql` and write that breakdown. Measured 2026-11-12 ([write-up](performance/experiments-2026-11-12-pr10.md)): the update stays on its page (86 B instead of 904 B at 1 KiB), but at E12's 30-second checkpoints vacuum's full-page images take the saving back, and at 256 B the update is already small. No fillfactor is set by default. With checkpoints 5 minutes apart, fillfactor 70 wrote 19.5% less WAL at 1 KiB for a heap 1.23x as large (one run, quiet KVM host, 2 vCPU AMD EPYC 9645, Linux 6.12), so it is an option for rows of that size. Scope: the arms used `MarkProcessed`, and a fillfactor helps only rows the save UPDATEs (`MarkProcessed`, the rows above 2,000 stored payload bytes that `DeleteInline` marks, and retries). It does nothing for `DeleteMessage` (the default in 0.1.0 only), and it is untested on a partitioned parent (partitions made by maintenance do not get it).

| | SingleTable | Split |
|---|---|---|
| A completion or retry rewrites | the whole row, payload included (TOASTed content is not copied, but the inline part and every index entry are) | only the narrow state row; the record is never updated |
| Claim | one index scan | index scan on state, then one primary-key probe on records per message (`LATERAL ... LIMIT 1`) |
| Insert | one row | two rows in one statement (two COPY targets for the COPY writer) |
| Dead tuples left for vacuum | wide rows | narrow state rows (plus records at retention) |
| Claim order | id (enqueue time) | id (enqueue time) |

Measured (E12): Split pays off at 1-4 KiB with MarkProcessed or retries, where SingleTable rewrites wide inline rows; at 64 KiB the payload is TOASTed and written once either way, and SingleTable with DeleteMessage stays the cheapest when no history is kept.

**Switching.** There is no conversion: a layout (and partitioning) is chosen when the database is created. To change it, create a new database with the other migration set, point new producers at it, and drain the old one with a dispatcher of the old layout until it is empty.

**Raw SQL and EF caveats under Split.**
- Anything that reads or writes `outbox.outbox_messages` directly (dashboards, CDC, scripts, the queries in older versions of monitoring.md) breaks: the table does not exist. Use `outbox_message_records` for content and type, `outbox_message_state` for status; `docs/monitoring.md` has both forms.
- EF: `ExecuteDelete` is not supported on the split entity; `ExecuteUpdate` works only when its filter and setters touch one table. The library uses neither.
- A record without a state row is invisible to the claims (they read state first). Never delete from `outbox_message_state` by hand to "complete" a message: its record then stays forever, because retention removes a record only together with its state row.

**Per-table tuning.** Autovacuum targets the churn table: `outbox_message_state` under Split, `outbox_messages` under SingleTable. `outbox_message_records` changes only by insert and retention, so its defaults rarely need tuning. Fillfactor below 100 on the churn table leaves room to keep the new version of a row on the same page. These updates are never HOT, because they change columns that the partial indexes use; E12's `L1-UF` (SingleTable, 50) and `S-UF` (state, 70) arms price it.

**A two-partition table (pending / processed).** Some implementations partition the outbox `BY LIST ((processed_on_utc IS NULL))`, so completion moves a row to a processed partition. The library does not ship it. E12's `L1-LP` arm measures it with the library's SQL unchanged (PostgreSQL 17 accepts the DDL; the parent has no primary key, each partition has its own). Completion then becomes a cross-partition move, and a concurrent claim can fail with SQLSTATE 40001 "tuple to be locked was already moved to another partition". The fixed rule: it is documented as an alternative only if it shows no such failure at ConcurrentBatches 8, writes at least 15% less WAL per message than both SingleTable and Split, and keeps claim p99 within 1.1x of Split (the rule named Split's DeleteState mode, since removed); otherwise this section records it as measured and rejected. Result: not measured; the L1-LP cells were not in E12's core run.

## Physical schema (both layouts)

The schema `outbox` in this document is the default.
[Several services in one database](guide.md#several-services-in-one-database) each have their own.

- **No foreign keys.** Neither `outbox_message_types` nor (under Split) the records table is referenced. The library never reads or writes `outbox_message_types`; it stays in the schema (and on `IOutboxDbContext`) for compatibility and for operators who record type names there. Writers take type ids only from `MessageTypeHelper`, which throws for an unregistered type. Under Split the writers insert a record and its state row in one statement or transaction, and every statement that removes a message deletes both tables explicitly, state first. Delete a message through its state row, never by hand from records alone. EF's `ExecuteDelete` is not supported on the split entity; `ExecuteUpdate` works only when it touches one table.
- **Indexes:** the primary keys (btree `fillfactor = 100`: ids arrive nearly in order), the fresh index `(id)`, the due index `(next_retry_at, id)` and the dead-letter index, all partial. No processed index: retention walks the primary key by id range (`id < outbox.id_upper_bound(cutoff)`; a message is processed after its id time), in id order, keyset-paged, so pending and dead-letter rows inside the range are read once per cleanup run.
- **Storage parameters** on the churn table (`outbox_messages`, or `outbox_message_state` under Split): `vacuum_truncate = off`, and autovacuum by row count (`autovacuum_vacuum_scale_factor = 0`, `autovacuum_vacuum_threshold = 1000`, the same for insert and analyze, `autovacuum_vacuum_cost_delay = 0`). `outbox_message_records` has `vacuum_truncate = off` only. They are defaults (`OutboxSchema.ChurnStorageParameters`); tune them with `ALTER TABLE ... SET (...)`.
- **What EF cannot express** is in `OutboxSchema.PostCreateSql(layout)`: the functions `outbox.message_time(id)` and `outbox.id_upper_bound(t)`, the PK fillfactor, and under Split the fresh index on state `(id)` (EF would also index `id` on records), the state autovacuum parameters and the removal of EF's entity-splitting link `state.id -> records.id`, and the payload compression below. Each migration set runs it in a hand-written migration (`OutboxPostCreate`, `OutboxSplitPostCreate`), and the `.sql` scripts include it. **A database created with `EnsureCreated` must run it once afterwards** (`ExecuteSqlRaw(OutboxSchema.PostCreateSql(layout))`); it is idempotent.
- **Metadata:** `outbox_messages.metadata`, or `outbox_message_records.metadata` under Split, is `text`, nullable, and NULL for a message without an [outside message id](guide.md#a-message-id-from-outside). It holds `{"v":1,"messageId":"..."}`; `v` is the format version and always comes first. `OutboxSchema.MetadataColumnSql(layout, schema)` adds it to an existing database, detached partitions included, within 5 s or not at all. It is not set to `lz4`.
- **Payload compression:** the payload column (`outbox_messages.content`, or `outbox_message_records.content` under Split) uses `lz4` TOAST compression, set by `OutboxSchema.PayloadCompressionSql(layout)`. It is part of `PostCreateSql`, and the migrations `OutboxPayloadCompression` and `OutboxSplitPayloadCompression` run it on databases created by 0.1.x. It affects rows written afterwards only, and rows below about 2 KB are not compressed at all. On a server without lz4 the column keeps the default (`pglz`). The `ALTER`s take `ACCESS EXCLUSIVE` locks, the parent's held while each partition waits, and wait at most 5 s in all (one attempt; a retrying execution strategy repeats it, see the [guide](guide.md)); then it fails with 55P03 and changes nothing. A repeated run takes no lock. On a partitioned table it sets the parent and every attached partition, because PostgreSQL does not pass `SET COMPRESSION` from a partitioned parent to its existing partitions; partitions that maintenance creates later copy it from the parent (`LIKE ... INCLUDING COMPRESSION`). Measured with 8 KB JSON (E20): insert 84.6 µs per row with `pglz`, 32.0 µs with `lz4`; WAL 3,987 and 4,114 B per row; dispatcher read 17.2 and 11.7 µs per row ([details](performance/options.md#payload-column-compression)).

## Completion modes

| `OutboxCompletion` | Layouts | Save | Retention of processed messages |
|---|---|---|---|
| `MarkProcessed` (default) | both | sets `processed_on_utc` | rows with `processed_on_utc < cutoff` |
| `DeleteMessage` | both | deletes the message (both tables under Split) | nothing left to purge |
| `DeleteInline` | both | deletes rows up to 2,000 stored payload bytes, marks larger rows | marked rows older than the cutoff |

Select with `AddOutboxCompletion(...)` (or `NpgsqlOutboxStore.Completion`). `MarkProcessed` is the default from 0.1.1 (it was before 0.1.0 too): the library targets 4-8 KB messages, and at 8 KB it completed 1.5x faster than `DeleteMessage`, which also deletes the TOAST chunks; it keeps processed rows for auditing until retention removes them. `AddOutboxCompletion(OutboxCompletion.DeleteMessage)`, the 0.1.0 default, writes the least WAL below 64 KiB (E12) and completes fastest at 512 B (about 1.7x), but it leaves no history, so read processed counts from the `outbox.messages_*` counters ([options](performance/options.md#completion-mode) has the numbers and their limits). Dead letters keep their state rows in every mode and go after `FailedRetentionDuration`. In partitioned mode a partition pair is dropped when its state partition holds no pending row and no unexpired dead letter, and rows are purged one by one only inside partitions older than `ProcessedRetentionDuration`: with a shorter `FailedRetentionDuration`, a dead letter stays until its partition passes the processed cutoff.

## Partitioning by id

Every message id is a ULID or UUIDv7, so its first 48 bits are its enqueue time in milliseconds. With partitioning, the outbox tables are `PARTITION BY RANGE (id)` with bounds built from times, and retention drops whole partitions instead of deleting rows: no per-row WAL, no dead tuples, no vacuum of purged pages. The primary key stays `(id)` and rows never move. Under Split, records and state get identical bounds. The inbox is not partitioned.

**Experimental: the measured verdict is pending.** E12's `-P` arms decide it, and they were not in the core run of 2026-11-10; until they run, partitioning is opt-in and unmeasured on this codebase, so do not enable it without a reason. The rule, fixed before the data: partitioning is recommended for a layout only if, at profile M with MarkProcessed, it writes at least 20% less WAL per message (non-overlapping) or ends at least 30% smaller with 30% less autovacuum time, drains at 0.95x or better, and keeps claim p99 and insert p99 during maintenance within 1.2x, with no maintenance stall above 50 ms at p99. E12 also sets the `MaxPartitions` default (the largest of 14, 25 or 38 partitions whose claim p99 stays within 1.3x with LockManager waits under 5%) and decides whether the `SET LOCAL plan_cache_mode` prefix stays.

### Turning it on

1. Create the database with the layout's migration (or `.sql` script).
2. Run `OutboxPartitioning.EnableSql(layout, interval, ahead)` once:
   - shipped contexts: `await db.Database.MigrateAsync(); await db.Database.ExecuteSqlRawAsync(OutboxPartitioning.EnableSql(layout, interval, ahead));`
   - your own EF migrations: paste the generated text into `migrationBuilder.Sql(...)` at the end of the migration that creates the outbox tables (pasting keeps it frozen); its `Down` drops the parents, which drops their partitions, plus `DROP FUNCTION IF EXISTS` for the `outbox.*` functions below;
   - Npgsql only: run `outbox.sql` / `outbox-split.sql` (in the folder `sql` of the package `Princz.Outbox.Persistence.Npgsql`), then the `EnableSql` text in one `NpgsqlCommand`.

   It raises 55000 if any outbox row exists, and is a no-op on tables that are already partitioned. The text contains no braces, so it is safe for `ExecuteSqlRaw`.
3. Call `services.AddOutboxPartitioning(interval, ahead)` in every process. A producer-only process whose database is maintained by a dispatcher deployment passes `runCleanupService: false`. A store built by hand takes `Partitioning = new OutboxPartitioning { Interval = ..., Ahead = ... }`. To set `DetachTimeout` or `MaxPartitions` through registration, pass the whole record: `services.AddOutboxPartitioning(new OutboxPartitioning { Interval = ..., Ahead = ..., DetachTimeout = ... }, runCleanupService: true)`.

`AddOutboxPartitioning` also sets `OutboxOptions.MaxIdAge` to 1 day when it is null: writers then reject ids older than `now - MaxIdAge` with `ArgumentException`, instead of failing with 23514 (no partition) inside your business transaction. That covers the writers `AddNpgsqlOutboxServices` registers. `OutboxSaveChangesInterceptor` takes `maxIdAge` as a constructor argument instead; without it an old id fails with 23514 in `SaveChanges`.

### What it does at run time

Partition maintenance runs inside retention (`OutboxCleanupService`, once at start and then every cleanup period) on every
instance that runs cleanup, serialised by one transaction-scoped advisory lock (key `OutboxPartitioning.PartitionLockKey`;
[another schema](guide.md#several-services-in-one-database) has its own key). It works through PgBouncer in transaction mode.
After a stop, the first run creates every partition missing since the newest one in a single transaction. With a short `Interval`
and a stop of weeks that is over a thousand partitions per table, which can exhaust the lock table (SQLSTATE 53200): raise
`max_locks_per_transaction` for that run, or create a new database.

- **Ensure:** creates partitions contiguously from the newest bound to `now + Interval * Ahead`. A new partition is `CREATE TABLE ... (LIKE parent)` with its own `<name>_bounds` CHECK, then `ATTACH`, which the CHECK makes scanless. Changing `Interval` realigns from the next boundary.
- **Retire:** a partition whose upper bound is older than the processed cutoff is detached (`DETACH ... CONCURRENTLY`, never blocking DML) and dropped only if every row in it would already be deleted by retention: no pending row (fresh, due or waiting retry), no processed row newer than the cutoff, no unexpired dead letter. Otherwise it stays, and its expired rows go by the normal row purge. Anything left standalone after a crash, a timeout or a replay racing the detach is re-checked and dropped or re-attached by the next cycle.
- **Row purge:** only inside expired partitions that had to stay. Processed rows therefore live from `ProcessedRetentionDuration` up to `ProcessedRetentionDuration + Interval + cleanup period`.
- The save batch starts with `SET LOCAL plan_cache_mode = force_custom_plan`, so the outcome statements prune to the partitions that hold the batch's ids.

### Choosing the values

`AddOutboxPartitioning` validates (at the first options resolve):

1. `Interval` is whole seconds, at least 1 s (1 h or more in production); `Ahead` is at least 2.
2. `Interval * Ahead >= MaxIdClockSkew + 2 * cleanup period`, where the cleanup period is `OutboxOptions.CleanupInterval` (default 5 min).
3. `MaxIdAge + MaxIdClockSkew <= ProcessedRetentionDuration`.
4. `ceil(ProcessedRetentionDuration / Interval) + Ahead + 1 <= MaxPartitions` (default 48). Each claim locks every partition and its indexes, so keep the count small.
5. `DetachTimeout` exceeds `PublishBatchTimeout + BatchReadTimeout`. Registration raises it to `max(2 min, 2 * PublishBatchTimeout + BatchReadTimeout)` when that is larger, and keeps a larger value set by the application.
6. `DetachTimeout`, also the raised value, is at most 4,294,967 s (about 49.7 days), the longest command timeout Npgsql takes. A store built by hand and `AddOutboxPartitioning(partitioning, runCleanupService)` refuse a larger value, or one of zero or less, with `ArgumentOutOfRangeException`.

The defaults (1 day, 7 ahead, 7 days of processed retention) give about 15 partitions.

### Failure modes

- **Running out of partitions.** If no instance runs cleanup for `Interval * Ahead`, inserts fail with 23514. A startup check logs Critical when the tables are partitioned and the process neither maintains them nor declares that another process does, or when the newest partition is less than one Interval ahead. Alert on `outbox.partition.headroom` below one Interval.
- **Startup fails** on a schema the store cannot serve: `AddOutboxPartitioning` over plain tables, only one Split table partitioned, or a DEFAULT partition on an outbox table. A partitioned schema without `AddOutboxPartitioning` keeps working: retention maintains it with the defaults and logs a warning once.
- **Pinned partitions.** A pending row or an unexpired dead letter keeps its partition; rows of a type no process can dispatch keep theirs forever. An Error log names expired partitions kept alive once the count exceeds `MaxPartitions`.
- **Long transactions** (for example `pg_dump`) delay `DETACH CONCURRENTLY` and `FINALIZE`; retention of those partitions waits, DML does not.
- **Replay racing a detach.** Replaying an *expired* dead letter while its partition is being detached can make a batch that claimed it fail its save once (22012) and publish again: at-least-once, as documented.

### Requirements and operations

- The application role must own the outbox tables (or be a member of the owner role) and have CREATE on their schema.
- There are no foreign keys between the partitioned outbox tables or to `outbox_message_types`, and never a DEFAULT partition.
- Every new partition gets its table's storage parameters (above) and a fillfactor-100 primary key; tune them per partition with `ALTER TABLE outbox.<partition> SET (...)`. A partitioned parent takes no storage parameters.
- `partition_guard` has no processed index to use: for each expired candidate partition under `MarkProcessed` it reads the partition's heap once per cleanup cycle until the partition goes, and once more before the drop. Under `DeleteMessage` an expired partition holds only dead letters and rows still to be published, so that read is short. Each read may take up to `DetachTimeout`, not the connection's command timeout. When it takes longer, a warning names the partition and the limit, its drop is skipped, and the cleanup goes on with the other partitions and the inbox purge. After a timeout of the first read the partition stays attached, so the row purge deletes its expired rows with `DELETE`, 1,000 at a time. After a timeout of the second read it is already detached: its rows stay in that table until a later cleanup finishes the scan, so raise `DetachTimeout`. Raise it too if the warning repeats. `DetachTimeout` is only the client's limit: a `statement_timeout` of the role, the database or the connection also limits each read. When the server ends a read that way, a warning names the partition and quotes PostgreSQL's message, and the drop is skipped in the same way; keep `statement_timeout` above `DetachTimeout` for the cleanup's role.
- Later migrations: ADD/DROP/ALTER COLUMN on a parent recurses to the attached partitions. It does not reach a detached partition, nor one whose detach is not finished: let the cleanup finish those first. Such a table cannot be attached again (SQLSTATE 42804). While it holds rows that retention keeps, such as pending ones, every cleanup skips it with a warning that names it and quotes PostgreSQL's message, which names the column, and its pending rows are not sent until the column is added to it. On Split the column can be missing in the records partition only; the warning then names that table; without such rows it is dropped. On PostgreSQL 17 the cleanup goes on with the other partitions. On PostgreSQL 18 a partition whose detach is not finished also cannot be finalized, and no other partition of that table can be detached meanwhile, so no partition is dropped until the column is added; the row and inbox purge still run. `CREATE INDEX` on a parent recurses but cannot be CONCURRENTLY; use `CREATE INDEX ON ONLY parent`, then CONCURRENTLY per partition, then `ALTER INDEX ... ATTACH PARTITION`. Anything touching the (absent) foreign keys needs `IF EXISTS`.
- CDC needs `publish_via_partition_root = true`. Sum sizes and statistics over `pg_partition_tree` (see [monitoring](monitoring.md)).
- There is no way back (no DisableSql): recreate the database to leave partitioned mode.

### SQL functions

When upgrading an existing partitioned database, execute the SQL in `OutboxPartitioning.FunctionsSql` from the updated
package as the function owner. This refreshes `partition_guard` in place and can be repeated while tables contain data.
Updating the application binaries alone leaves the installed functions unchanged.

The functions are in the schema of the tables. `FunctionsSql` is the text for `outbox`;
`FunctionsSqlFor(schema)` gives it for [another schema](guide.md#several-services-in-one-database).

`EnableSql` and `OutboxPartitioning.FunctionsSql` (idempotent `CREATE OR REPLACE`) install, in schema `outbox`: `message_time(id)`, `id_upper_bound(t)` (the lowest uuid whose time is at or after `t`; partition bounds and retention use it), `uuid_constant` (reads a bound from the constraint's stored node text, an internal PostgreSQL format; it raises rather than return NULL when a new major version changes that format), `partition_tables(parent)` (every attached, pending or standalone table of a parent, with its bounds), `create_partitions`, `partition_guard`, `attach_standalone` and `finish_partition`.

## E12

`benchmarks/Experiments/e12-split-layout` (README there) runs every arm through the real registrations against a fresh database per cell and writes `results.md` with the rules above applied mechanically. `--smoke` checks the pipeline in about a minute; `--profile standard` (default) is about 5 hours; `--profile full` is design §7's matrix with its longer windows. Core results (layouts and completion modes, 2026-11-10): [experiments-2026-11-10-e12.md](performance/experiments-2026-11-10-e12.md). Partitioning, N11 and L1-LP: pending. lz4 was measured separately (E14, E20) and is the default since 0.2.0.
