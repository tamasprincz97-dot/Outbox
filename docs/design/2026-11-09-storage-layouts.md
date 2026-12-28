# Outbox storage seam and optional split layout: final implementation plan

Status: history (note of 2026-12-28). This plan was built in 0.1.0 and changed on the way. For what holds today read
[storage layouts](../storage-layouts.md) and the code. Different from this text:

- The LIST partitions of REVISION 7 were not measured and are not in the library.
- `DeleteState` does not exist. The completions are `MarkProcessed` (the default), `DeleteMessage` and `DeleteInline`.
- The outbox tables have no index on `processed_on_utc` and no foreign key between them, also where the SQL below shows them. The
  inbox table keeps its index on `processed_on_utc`.
- `time_bound` is `id_upper_bound`. `create_partitions` sets the storage parameters of each partition.
- `partition_guard` reads the whole partition. An id range cannot shorten that: a row can be processed long after its id.
- One claim over 17 partitions takes 35 to 126 relation locks (run), not 33 to 136.

## REVISION 7 (owner decision, 2026-11-09): E12 arm for the two-partition (processed / unprocessed) design

Measure Trade Republic's design directly instead of arguing it. **Harness-only**: the library does not support it, and the arm changes only DDL on a fresh SingleTable cell.

- **Arm `L1-LP`:** SingleTable `outbox_messages` re-created as `PARTITION BY LIST ((processed_on_utc IS NULL))` with two partitions, `outbox_messages_pending` (`FOR VALUES IN (true)`) and `outbox_messages_processed` (`FOR VALUES IN (false)`). PostgreSQL cannot put an expression partition key in a primary key, so, as in the article, the parent has **no PK**: each partition gets `PRIMARY KEY (id)` plus the library's partial indexes created on the parent (fresh, due, dead letters). Storage parameters as REVISION 6 sets on the churn table, on each partition. If PostgreSQL 17 rejects any part of this, use the closest legal form (e.g. a plain boolean column maintained by the writers' SQL is not allowed since the library SQL must stay unchanged, so document the rejection instead) and report it in results.md.
- **Library SQL unchanged.** Completion `UPDATE ... SET processed_on_utc` becomes a cross-partition move (DELETE + INSERT). DeleteMessage is not run on this arm (nothing would move).
- **Cells:** 1 KiB, 4 KiB JSON, 64 KiB and profile M, MarkProcessed, 0% and 5% retries; ConcurrentBatches 1, 4 and 8 (the moved-row race needs concurrent claimers). Compare with L1-U, S-U and S-DS at the same cells.
- **Extra metrics:** count of claim/save failures with SQLSTATE 40001 and the message "tuple to be locked was already moved to another partition" (from the timing decorator and the dispatcher logs), batches republished because of them, duplicates they caused (id ledger), and per-partition size, dead tuples and buffer residency.
- **Decision rule (fixed now):** the arm is a reference point only. It is recommended to users, never shipped in the library, and only documented as an alternative, if it has zero moved-row failures at ConcurrentBatches 8, wins WAL per message over both L1-U and S-DS by at least 15% with non-overlapping ranges, and claim p99 is at most 1.1x of S-DS. Otherwise the docs record it as measured and rejected, with the numbers.

## REVISION 6 (owner decision, 2026-11-09): physical tuning, no foreign keys, state-delete completion. Breaking

Applies to both layouts and to partitioned mode unless stated. Where it conflicts with earlier revisions, this wins.

1. **Fresh index on `(id)` only.** Split currently has `IX_outbox_message_state_fresh (id, retry_count)` because EF entity splitting maps an index to every fragment holding its key columns and `id` is in both. Make it `(id)` with the same predicate. Preferred mechanism: keep EF from creating that index (or create it on the correct table through a model annotation/convention, if one works) and create it with SQL in a hand-written migration that follows the generated one (the owner accepts a second migration in the Split set; the generated one stays untouched). `EnsureCreated` in tests must produce the same index (a post-create SQL step in the fixture if EF cannot). A schema test pins the definition `(id) WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL` on `outbox_message_state`.

2. **No foreign keys anywhere in the outbox tables.** Drop `state.id -> records.id` and `records.type_id / outbox_messages.type_id -> outbox_message_types.id` in both layouts (partitioned mode already has none). Every multi-table statement already deletes both tables explicitly; the Split claim's inner join assumes every state row has its record, which the writers guarantee by inserting both in one statement or transaction. Keep `outbox_message_types` as the registry. If any write path could store an unregistered `type_id`, add a C# check (no SQL constraint). Tests that relied on FK violations change to the C# check, or are removed if no path can trigger it.

3. **No foreign-key-convention indexes.** After item 2 no FK exists, so EF creates no FK index. Keep `OutboxModelConventions` suppressing any convention index on `type_id`, remove `ForeignKeyIndexConvention` in the shipped contexts' `ConfigureConventions`, and add a schema test: the only indexes on the outbox tables are the PKs and the ones this design names. **Owner follow-up (2026-11-09):** remove all foreign-key indexes. `AddOutboxConventions` removes `ForeignKeyIndexConvention` for the whole model, so derived and bring-your-own contexts lose their automatic FK indexes too (the review fix that scoped it to the outbox entity was reverted).

4. **Retention walks the primary key by id range; drop the processed indexes.** A message is processed or dead-lettered after it was created, so `processed_on_utc < cutoff` implies `message_time(id) < cutoff`. Add `outbox.id_upper_bound(timestamptz) RETURNS uuid` (the smallest uuid whose 48-bit time prefix is >= the cutoff, other bits zero) next to `outbox.message_time`. Non-partitioned purge (partitioned mode keeps REVISION 4's partition drops and uses this for the remainder):
   ```sql
   -- PurgeProcessed, SingleTable ($1 cutoff, $2 limit, $3 resume-after id; the zero uuid on the first batch)
   WITH picked AS MATERIALIZED (
       SELECT id FROM outbox.outbox_messages
       WHERE id > $3 AND id < outbox.id_upper_bound($1)
         AND processed_on_utc IS NOT NULL AND processed_on_utc < $1
       ORDER BY id LIMIT $2 FOR UPDATE SKIP LOCKED)
   DELETE FROM outbox.outbox_messages m USING picked WHERE m.id = picked.id RETURNING m.id
   ```
   The loop keeps the largest returned id as the next `$3` (keyset), so pending and dead-letter rows inside the range are walked once per purge run, not once per batch. Split: the same on state, then delete the matching records rows. PurgeFailed: the same shape on `failed_permanently_on_utc`. Drop `IX_outbox_messages_processed` and `IX_outbox_message_state_processed`. Keep the dead-letter index (listing; written only on dead-lettering). EXPLAIN test: purge uses an index scan on the PK with an id range condition.

5. **Completion modes replace `DeleteOnComplete`.**
   ```csharp
   public enum OutboxCompletion
   {
       /// <summary>Set processed_on_utc; rows stay until retention. Both layouts. Default.</summary>
       MarkProcessed,
       /// <summary>Delete the whole message (both tables under Split). No processed history.</summary>
       DeleteMessage,
       /// <summary>Split only: delete the state row and keep the immutable record as processed history until retention.
       /// "Processed" means a record without a state row. No processed time is stored (the id gives the creation time).</summary>
       DeleteState,
   }
   ```
   `DeleteState` with `SingleTable` throws at registration and at store construction. Under `DeleteState`:
   - Complete = `DELETE FROM outbox.outbox_message_state WHERE id = ANY(@completed::uuid[]) AND processed_on_utc IS NULL RETURNING id` with the count guard; records untouched.
   - `processed_on_utc` stays in the state schema for MarkProcessed; under DeleteState it is never set.
   - Retention of processed messages deletes records by id range that have no state row (`NOT EXISTS (SELECT 1 FROM outbox.outbox_message_state s WHERE s.id = r.id)`), keyset by id, LIMIT-bounded, `FOR UPDATE SKIP LOCKED` on records. Dead letters keep their state rows and are purged as in item 4. Partitioned mode drops a partition pair only when its state partition holds no pending or dead-letter rows.
   - Processed counts come from the `outbox.messages_*` counters, not the table; say so in the monitoring docs.
   Rename `AddOutboxDeleteOnComplete` to `AddOutboxCompletion(OutboxCompletion)`, the store property `DeleteOnComplete` to `Completion`, and the save command accordingly; contract suites run every valid layout x completion combination.

6. **Storage parameters on the churn table** (`outbox_message_state` under Split; `outbox_messages` under SingleTable, which has the same truncation stall):
   ```sql
   ALTER TABLE ... SET (vacuum_truncate = off,
       autovacuum_vacuum_scale_factor = 0, autovacuum_vacuum_threshold = 1000,
       autovacuum_vacuum_insert_scale_factor = 0, autovacuum_vacuum_insert_threshold = 1000,
       autovacuum_vacuum_cost_delay = 0, autovacuum_analyze_scale_factor = 0, autovacuum_analyze_threshold = 1000);
   ```
   `outbox_message_records` gets `vacuum_truncate = off` only. Set them in the model (Npgsql `HasStorageParameter`) so migrations and EnsureCreated agree; fall back to the hand-written migration step if the provider cannot express one. Partitioned mode sets them on every partition (EnableSql and maintenance). Document the values as defaults users may tune.

7. **Primary-key btree fillfactor 100** on `outbox_messages`, `outbox_message_records` and `outbox_message_state` (ids arrive nearly in order, so the rightmost-split reserve is wasted). In the model if Npgsql EF can express it, otherwise in the hand-written migration step; partitioned mode creates partition PKs with it. Schema test pins `fillfactor=100` on the three PKs.

8. **E12.** Remove the arms that tested FK removal and the processed index (adopted). Add `S-DS` (Split + DeleteState) at every payload size and profile M, and in partitioned mode; `S-UF` (Split, state `fillfactor = 70`); `-lz4` (`ALTER COLUMN content SET COMPRESSION lz4` on the table holding content) for L1-U and S-U at 4 KiB JSON, 16 KiB JSON and profile M. Keep L1-UF, L1-T, the partitioned arms and N11. Added decision-rule clauses: recommend DeleteState over MarkProcessed under Split when it wins WAL per message by at least 15% with non-overlapping ranges and claim p99 is at most 1.1x; document `fillfactor` or `lz4` as options when they win at least 10% WAL or throughput without regressing claim p99 by more than 10%.

## REVISION 5 (owner decision, 2026-11-09): article review, "Integration" bundle; no existing databases

Source: docs/reviews/2026-11-09-outbox-articles-review.md (sections 2-4; item ids below refer to it). Owner answers: bundle **Integration**; `error` capped at **2 KiB, exception type + message**; **there is no old database**; `MaxIdClockSkew` default **1 minute** (overrides REVISION 3's 5 min).

**No legacy data, so drop every compatibility path** (breaking, intended): no reading of rows with `content_format = Unknown` by sniffing, no reading of `PBOXMPK`-prefixed MessagePack bodies, no `OutboxLayoutSwitch` conversion (a layout is chosen when the database is created; document "new database per layout"), no v4-id handling. `content_format` and `content_encoding` become `NOT NULL` with **no default**; writers always set them, and `Unknown = 0` is removed from `OutboxContentFormat` (start at `Json = 1`). Remove the tests that covered those paths.

**New columns** (immutable, so on `outbox_messages` in SingleTable and `outbox_message_records` in Split; never on state):
```sql
traceparent    text NULL CHECK (traceparent IS NULL OR octet_length(traceparent) = 55),  -- W3C traceparent; NULL when no recorded Activity
correlation_id uuid NULL                                                                   -- business correlation, opt-in per event
```
- `traceparent`: captured at enqueue on every write path from `Activity.Current` when it is non-null and `Recorded` (format `00-{traceid}-{spanid}-{flags}`); no `IOutboxEvent` change. Claims return it; the RabbitMQ publisher sets the `traceparent` AMQP header only when non-null. 0 bytes when NULL.
- `correlation_id`: new opt-in interface `IOutboxCorrelated { Guid? CorrelationId { get; } }`; an event implementing it stores the value at enqueue. Claims return it; the publisher sets AMQP `CorrelationId` (one `ToString("D")` per correlated message; none otherwise).
- Claim output columns after the existing ones, in this order: `content_format, content_encoding, traceparent, correlation_id`. `OutboxStoredMessage` gains `TraceParent` (string?) and `CorrelationId` (Guid?). Reading `traceparent` allocates one string per traced row; nothing when NULL. EF entity, COPY targets (`CopyColumns.TraceParent | CorrelationId`), unnest arrays and batch INSERT all carry both.

**Non-column changes:**
- N1 `error`: store `"{ExceptionType}: {Message}"` truncated to 2048 characters in C# (`OutboxDispatcher` where it builds the retry error); full `ToString()` only in logs. Keep the existing 2000-character SQL-side guard consistent (use one constant).
- N2 AMQP `timestamp` property from `OutboxMessageIds.GetTimestamp(id)` (seconds), on the reused properties, no allocation.
- N3 `outbox.messages_enqueued` counter (after commit, in the writers); N4 `outbox.messages_purged` counter tagged `kind` = processed / failed / inbox (from `OutboxPurged`).
- N5 `outbox.message_age_at_publish` histogram (now minus id time, per completed message); N8 dead-letter count gauge on the existing periodic query (count over the dead-letter partial index). No pending-count gauge.
- Per-batch `ActivitySource` span (guarded by `HasListeners()`), linking the stored traceparents of the batch (links only for non-null values; no per-message spans).
- N6 per-type routing key: `RabbitMqOutboxPublisherOptions` gets an optional `Func<int typeId, string?>`-style map resolved once per type into a cached table (no per-message lookup allocation); default unchanged.
- N7 `OutboxProcessorBatchSize` validator rejects values above 1000.
- N9 docs: run the dispatcher as its own deployment where API replicas scale independently; no per-entity ordering (put an aggregate version in the event); producer clock effects bounded by `MaxIdClockSkew`; at-least-once, never exactly-once; traceparent and correlation id usage.
- N10 is input to REVISION 4 (partitioning). N11 (`vacuum_index_cleanup`) is an E12 soak arm.

**Tests:** traceparent stored and published only when an Activity is recorded; correlation id stored/published only for `IOutboxCorrelated` events; error text capped and shaped; AMQP timestamp equals the id time; routing map used per type; batch-size validator; counters/histogram/gauge emitted; batch span links; allocation tests unchanged when tracing is off.

## REVISION 4 (2026-11-09): optional id-range partitioning, both layouts. Default off. Breaking only where stated

**Answer to the request** ("If ids always contain date then we can partition straight up by ids"): **yes.** REVISION 3 requires every id to be a ULID or a UUIDv7, both of which carry the Unix ms time in the first 48 bits. So the outbox tables can be `PARTITION BY RANGE (id)`, with bounds built from times. There is no time column, the PK stays `(id)`, and no row ever moves (the id never changes). Retention then drops whole partitions instead of running DELETE and vacuum. It works for SingleTable and for Split (records and state get identical bounds). It is chosen as simply as a layout: one SQL step when the database is created, plus `services.AddOutboxPartitioning()`.

Three rules make it safe. A partition is dropped only when every row in it would already be deleted by retention. There is never a DEFAULT partition. Partitioned mode has no foreign keys.

This revision builds on the "simple" proposal: drop only fully expired partitions, with no rewritten tail. It fixes every defect the critique found and takes B's MaxIdAge, partition cap, `p_now`, relispartition rule, startup checks and resumable recovery. The table maps each critique item to its fix.

| Critique item | Fix (section) |
|---|---|
| Deadlock: LIKE's ACCESS SHARE, then ATTACH, against DETACH CONCURRENTLY | Every maintenance transaction runs `LOCK TABLE <parents> IN SHARE UPDATE EXCLUSIVE MODE` under `lock_timeout` before any other statement. 40P01 is tolerated (4.5) |
| A partition pending detach is invisible to the outcome statement, which raises 22012 and republishes the batch | Only partitions that pass the guard (no pending rows) are detached, so a claim can hold such a row only after a replay race. That race is narrow, its duplicate is explained, it is spiked and tested, and the re-guard recovers (4.6, 4.13 risk 3) |
| Generic plans do not prune `= ANY($1)` | In partitioned mode the save batch starts with `SET LOCAL plan_cache_mode = force_custom_plan`. Retry and the Split DeleteComplete gain a prunable `= ANY` qual. E12 arm `-gen` decides whether the SET stays (4.7, 4.12) |
| The Split claim might flip to a Merge Join at limit 1000 | A plan guard at batch size 1000. A pre-decided fallback replaces the join with a LATERAL subquery that has LIMIT 1 (4.7) |
| Nothing fails fast without maintenance | A startup schema check logs Critical when the tables are partitioned and this process neither runs maintenance nor acknowledges that another process does. It also checks headroom and exports a headroom gauge (4.8) |
| No existing databases (REVISION 5) | EnableSql raises an error if any outbox row exists. There is no data copy, no range check and no DisableSql. `MaxIdClockSkew` is 1 min (4.9) |
| E12 arms break their own validators | Arms are sized to pass the production validator with stated option values, with no override (4.12) |
| A: the re-attach bound overlaps a neighbour | Every partition carries its own `<name>_bounds` CHECK, created with it. Re-attach reads the bounds from that CHECK, never from neighbours, so a change of Interval is harmless (4.3) |
| A: DROP of a table that is still a partition stalls producers | Only `NOT relispartition` tables are dropped, checked in the same transaction (4.5 `finish_partition`) |
| A: FINALIZE inside BEGIN | The spike decides which of two fixed forms ships: a transaction with `lock_timeout`, or autocommit with a pg_locks pre-check (4.5) |
| A: the partition count is unbounded | The validator caps the estimated count with `MaxPartitions` (default 48, set by E12). At run time an Error log names the partitions that keep old ranges alive (4.5, 4.8) |
| A: ensure ignores the injected clock | `p_now` comes from `TimeProvider` (4.3, 4.5) |
| A: old ids fail late with 23514 | `MaxIdAge` rejects them at enqueue with `ArgumentException` (4.2) |
| A: the second DETACH transaction's lock was misstated | Corrected: SHARE UPDATE EXCLUSIVE on the parent plus ACCESS EXCLUSIVE on the partition (4.5) |
| B: tail rewrite, interval handling, lock order, replay wait, surface | The tail is not built. Partitions are created contiguously from the newest upper bound and realign to a new Interval. One advisory key. Replay is unchanged. One gauge, no new service (4.13) |

### 4.1 Decisions
- **Mode lives in the schema.** The tables are partitioned exactly when `OutboxPartitioning.EnableSql` ran on a new database. Every runtime statement text is the same in both modes, apart from 4.7's small additions. Only maintenance, retention and the save batch prefix differ. The store compares its configuration with the catalog and fails loudly on a mismatch (4.8).
- **Orthogonal to `OutboxStorageLayout`.** The four combinations are all supported.
- **No leader.** Maintenance runs inside `IOutboxRetention.PurgeAsync` on every instance that runs cleanup. It is serialised by one transaction-scoped advisory try-lock, which works through PgBouncer transaction mode. DETACH CONCURRENTLY runs in autocommit, and racing instances fail benignly by SqlState.
- **No foreign keys in partitioned mode.**
  - The records-to-state FK goes, for two reasons. Plain DETACH takes SHARE on the referencing table, which would block every claim. Its RI probe also locks every records partition. The Split statements already delete both tables explicitly (§3.5, §3.8).
  - The `type_id` FK to `outbox_message_types` goes too. DROP of a detached FK-holding table may take ACCESS EXCLUSIVE on the types table. If the spike shows it does not, the type FK comes back.
- **No DEFAULT partition, ever.** It forbids DETACH CONCURRENTLY, makes every ATTACH scan it, and turns the fresh lane's ordered Append into a Merge Append. The lookahead and `MaxIdAge` replace it.
- **The inbox is not partitioned.** Dedup needs global key uniqueness.

### 4.2 Public API (Princz.Outbox)

`Outbox/Storage/OutboxPartitioning.cs`:
```csharp
/// <summary>Range partitioning of the outbox tables by id (ULID/UUIDv7 time). Enabled by running EnableSql on a new database;
/// retention then drops whole partitions. Every instance that runs cleanup also creates and retires partitions.</summary>
public sealed record OutboxPartitioning
{
    public static readonly OutboxPartitioning Default = new();
    /// <summary>Width of one partition. Whole seconds, at least 1 s; 1 h or more in production. Default 1 day.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromDays(1);
    /// <summary>Intervals kept ready beyond now. At least 2. Default 7. Inserts fail (23514) once Interval * Ahead passes with
    /// no instance running cleanup.</summary>
    public int Ahead { get; init; } = 7;
    /// <summary>Upper bound on live partitions (estimated by the validator, checked at run time). Each claim locks every
    /// partition and its indexes. Default 48 until E12 sets it.</summary>
    public int MaxPartitions { get; init; } = 48;
    /// <summary>Client-side CommandTimeout of one DETACH ... CONCURRENTLY or FINALIZE. Registration sets
    /// max(2 min, 2 * PublishBatchTimeout + BatchReadTimeout).</summary>
    public TimeSpan DetachTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>CREATE OR REPLACE of the SQL functions in 4.3. Idempotent.</summary>
    public const string FunctionsSql = "...";
    /// <summary>FunctionsSql plus a DO block that turns the layout's (empty) outbox tables into partitioned tables and creates
    /// partitions from one Interval before now to Interval * ahead after it. A no-op when already partitioned; raises 55000
    /// when any outbox row exists. Contains no '{' or '}'.</summary>
    public static string EnableSql(OutboxStorageLayout layout, TimeSpan? interval = null, int ahead = 7);
}
```

**`NpgsqlOutboxStore`** gains `public OutboxPartitioning? Partitioning { get; init; }`, following the `DeleteOnComplete`/`Layout` pattern. The constructors do not change.

**`OutboxOptions`** gains:
```csharp
/// <summary>Oldest id time accepted at enqueue (now - MaxIdAge). Null = REVISION 3's 2020-01-01 floor.
/// AddOutboxPartitioning sets it to 1 day when null.</summary>
public TimeSpan? MaxIdAge { get; set; }
```
The REVISION 3 validator (every write path) uses the lower bound `max(2020-01-01, now - MaxIdAge)` and throws `ArgumentException` naming the id. `MaxIdClockSkew` stays at 1 min (REVISION 5).

**Registration** (`ServiceCollectionExtensions`, marker pattern):
```csharp
/// <summary>Turns on partition maintenance for the stores the outbox registrations build. The schema must have been created
/// with OutboxPartitioning.EnableSql. runCleanupService: false means another process runs cleanup (and with it partition
/// maintenance) for this database; this process then only acknowledges partitioned mode.</summary>
public static void AddOutboxPartitioning(this IServiceCollection services, TimeSpan? interval = null, int ahead = 7,
    bool runCleanupService = true)
{
    services.TryAddSingleton(new PartitioningMarker(new OutboxPartitioning { Interval = interval ?? TimeSpan.FromDays(1), Ahead = ahead }));
    services.PostConfigure<OutboxOptions>(static o => o.MaxIdAge ??= TimeSpan.FromDays(1));
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<OutboxOptions>, OutboxPartitioningValidator>());
    if (runCleanupService) services.AddOutboxCleanupService();
}
// Added before 0.3.0: the whole record, so DetachTimeout and MaxPartitions can be set. Null means Default; the overload above
// calls this one. runCleanupService has no default, so AddOutboxPartitioning(null) still binds to the overload above.
// Throws ArgumentOutOfRangeException for a DetachTimeout of zero or less, or above 4,294,967 s.
public static IServiceCollection AddOutboxPartitioning(this IServiceCollection services, OutboxPartitioning? partitioning,
    bool runCleanupService);
private sealed record PartitioningMarker(OutboxPartitioning Value);
private static OutboxPartitioning? Partitioning(IServiceProvider sp);   // marker value, DetachTimeout derived from OutboxOptions
```
- Both registration paths (`AddOutboxServices<T>`, `AddNpgsqlOutboxServices`) set `{ ..., Partitioning = Partitioning(sp) }` on the stores they build. The EF model does not change in partitioned mode.
- `AddOutboxCleanupService()` also does `TryAddSingleton(new CleanupMarker())`, which the startup check reads.
- Both registration paths also add the startup check: `TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, OutboxSchemaCheck>())` (4.8).
- Hand-built stores: `new NpgsqlPooledOutboxStore(ds) { Layout = OutboxStorageLayout.Split, Partitioning = new() { Interval = TimeSpan.FromHours(6) } }`.

**`OutboxPartitioningValidator`** (marker value + `OutboxOptions`). `CleanupPeriod = max(OutboxProcessorFrequencySeconds * 60 s, 60 s)`, exactly as `OutboxCleanupService` computes it. Rules:
1. `Interval` is whole seconds and at least 1 s. `Ahead >= 2`.
2. `Interval * Ahead >= MaxIdClockSkew + 2 * CleanupPeriod`.
3. `MaxIdAge > 0` and `MaxIdAge + MaxIdClockSkew <= ProcessedRetentionDuration`. So no accepted id can land in a partition old enough to be retired, even from a producer whose clock is behind by the full skew.
4. `ceil(ProcessedRetentionDuration / Interval) + Ahead + 1 <= MaxPartitions`.
5. `DetachTimeout > PublishBatchTimeout + BatchReadTimeout`.
6. `DetachTimeout`, also the raised value, is positive and at most 4,294,967 s (about 49.7 days): Npgsql arms `CancelAfter`
   with the command timeout, which takes at most `uint.MaxValue - 1` ms. Added before 0.3.0.

**`OutboxPurged`** gains trailing members with defaults (source compatible):
```csharp
public readonly record struct OutboxPurged(int Processed, int Failed, int Inbox, int PartitionsCreated = 0, int PartitionsDropped = 0);
```

**Turning it on:**
1. Create the database with the layout's migration.
2. Run `EnableSql(layout, interval, ahead)` once (4.9).
3. Call `services.AddOutboxPartitioning(interval, ahead)` in every process. Producer-only processes pass `runCleanupService: false` when a dispatcher deployment runs cleanup.

### 4.3 SQL functions (`FunctionsSql`; also used by EnableSql, maintenance and tests)

These need REVISION 3's `outbox.message_time`. The text contains no braces.

```sql
-- Lowest uuid whose 48-bit ms time is t. A ULID/UUIDv7 at time T satisfies time_bound(T) <= id < time_bound(T + 1 ms).
CREATE OR REPLACE FUNCTION outbox.time_bound(t timestamptz) RETURNS uuid
LANGUAGE sql IMMUTABLE PARALLEL SAFE
RETURN (lpad(to_hex(floor(extract(epoch FROM t) * 1000)::bigint), 12, '0') || repeat('0', 20))::uuid;

-- Every table of one parent: attached, pending detach, or standalone (detached, not dropped). Bounds come from the
-- table's own "<name>_bounds" CHECK, created with it; nothing is parsed from names or neighbours.
CREATE OR REPLACE FUNCTION outbox.partition_tables(parent regclass)
RETURNS TABLE (part regclass, lo uuid, hi uuid, attached boolean, detach_pending boolean)
LANGUAGE sql STABLE
BEGIN ATOMIC
    SELECT c.oid::regclass,
           substring(pg_get_constraintdef(k.oid) FROM 'id >= ''([0-9a-f-]+)''')::uuid,
           substring(pg_get_constraintdef(k.oid) FROM 'id < ''([0-9a-f-]+)''')::uuid,
           i.inhrelid IS NOT NULL,
           coalesce(i.inhdetachpending, false)
    FROM pg_catalog.pg_class c
    JOIN pg_catalog.pg_constraint k ON k.conrelid = c.oid AND k.contype = 'c' AND k.conname = c.relname || '_bounds'
    LEFT JOIN pg_catalog.pg_inherits i ON i.inhrelid = c.oid AND i.inhparent = parent
    WHERE c.relnamespace = 'outbox'::regnamespace AND c.relkind = 'r'
      AND c.relname ~ ('^' || (SELECT p.relname FROM pg_catalog.pg_class p WHERE p.oid = parent) || '_p[0-9]{14}$')
      AND (i.inhrelid IS NOT NULL OR NOT c.relispartition);
END;

-- Creates contiguous partitions from the newest upper bound of any table of this parent (or, when there is none, from the
-- bin containing p_now - step) until p_now + step * ahead. Bounds realign to a changed step: each new upper bound is the
-- next step boundary. CREATE TABLE ... LIKE + own bounds CHECK + ATTACH (scanless). Never CREATE TABLE ... PARTITION OF.
-- The caller must already hold SHARE UPDATE EXCLUSIVE on the parent (4.5).
CREATE OR REPLACE FUNCTION outbox.create_partitions(parent regclass, step interval, p_now timestamptz, ahead integer)
RETURNS integer LANGUAGE plpgsql SET lock_timeout = '2s' SET "TimeZone" = 'UTC' AS $fn$
DECLARE
    v_origin constant timestamptz := timestamptz '2020-01-01 00:00:00+00';
    v_table  text := (SELECT relname FROM pg_catalog.pg_class WHERE oid = parent);
    v_until  timestamptz := p_now + step * ahead;
    v_lo     timestamptz;
    v_hi     timestamptz;
    v_part   text;
    v_made   integer := 0;
BEGIN
    SELECT outbox.message_time(t.hi) INTO v_lo FROM outbox.partition_tables(parent) t ORDER BY t.hi DESC LIMIT 1;
    v_lo := coalesce(v_lo, date_bin(step, p_now - step, v_origin));
    WHILE v_lo < v_until LOOP
        v_hi   := date_bin(step, v_lo, v_origin) + step;
        v_part := v_table || '_p' || to_char(v_lo AT TIME ZONE 'UTC', 'YYYYMMDDHH24MISS');
        EXECUTE format('CREATE TABLE outbox.%I (LIKE %s INCLUDING DEFAULTS INCLUDING CONSTRAINTS INCLUDING STORAGE INCLUDING COMPRESSION, '
                       'CONSTRAINT %I CHECK (id >= %L::uuid AND id < %L::uuid))',
                       v_part, parent, v_part || '_bounds', outbox.time_bound(v_lo), outbox.time_bound(v_hi));
        EXECUTE format('ALTER TABLE %s ATTACH PARTITION outbox.%I FOR VALUES FROM (%L) TO (%L)',
                       parent, v_part, outbox.time_bound(v_lo), outbox.time_bound(v_hi));
        v_lo   := v_hi;
        v_made := v_made + 1;
    END LOOP;
    RETURN v_made;
END
$fn$;

-- True when every row of the table is one PurgeProcessed/PurgeFailed would delete now. Each EXISTS uses one partial index.
CREATE OR REPLACE FUNCTION outbox.partition_guard(part regclass, processed_before timestamptz, failed_before timestamptz)
RETURNS boolean LANGUAGE plpgsql STABLE AS $fn$
DECLARE v_live boolean;
BEGIN
    EXECUTE format($q$SELECT EXISTS (SELECT 1 FROM %1$s WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL)
        OR EXISTS (SELECT 1 FROM %1$s WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NOT NULL)
        OR EXISTS (SELECT 1 FROM %1$s WHERE processed_on_utc >= $1)
        OR EXISTS (SELECT 1 FROM %1$s WHERE failed_permanently_on_utc >= $2)$q$, part)
    INTO v_live USING processed_before, failed_before;
    RETURN NOT v_live;
END
$fn$;

-- Re-attaches a standalone table with the bounds of its own CHECK (implies the bound: no scan).
CREATE OR REPLACE FUNCTION outbox.attach_standalone(parent regclass, part regclass)
RETURNS void LANGUAGE plpgsql SET lock_timeout = '2s' AS $fn$
DECLARE v_lo uuid; v_hi uuid;
BEGIN
    SELECT t.lo, t.hi INTO v_lo, v_hi FROM outbox.partition_tables(parent) t WHERE t.part = attach_standalone.part AND NOT t.attached;
    IF v_lo IS NULL THEN
        RAISE EXCEPTION 'outbox: % is not a standalone partition of % with a bounds constraint', part, parent USING ERRCODE = '55000';
    END IF;
    EXECUTE format('ALTER TABLE %s ATTACH PARTITION %s FOR VALUES FROM (%L) TO (%L)', parent, part, v_lo, v_hi);
END
$fn$;

-- Resolves one suffix after its detaches: drops or re-attaches whatever is standalone. guard_parent = outbox_messages
-- (SingleTable) or outbox_message_state (Split); other_parent = NULL or outbox_message_records. Caller: own transaction,
-- after the advisory try-lock and LOCK TABLE <parents> IN SHARE UPDATE EXCLUSIVE MODE. Returns dropped|reattached|skipped.
CREATE OR REPLACE FUNCTION outbox.finish_partition(guard_parent regclass, other_parent regclass, suffix text,
    processed_before timestamptz, failed_before timestamptz)
RETURNS text LANGUAGE plpgsql SET lock_timeout = '2s' AS $fn$
DECLARE
    v_g regclass := to_regclass(format('outbox.%I', (SELECT relname FROM pg_catalog.pg_class WHERE oid = guard_parent) || '_p' || suffix));
    v_o regclass := CASE WHEN other_parent IS NOT NULL THEN
        to_regclass(format('outbox.%I', (SELECT relname FROM pg_catalog.pg_class WHERE oid = other_parent) || '_p' || suffix)) END;
    v_g_free boolean := v_g IS NOT NULL AND NOT (SELECT relispartition FROM pg_catalog.pg_class WHERE oid = v_g);
    v_o_free boolean := v_o IS NOT NULL AND NOT (SELECT relispartition FROM pg_catalog.pg_class WHERE oid = v_o);
BEGIN
    IF v_g IS NOT NULL AND NOT v_g_free THEN               -- guard table attached or pending: never drop its twin
        IF v_o_free THEN PERFORM outbox.attach_standalone(other_parent, v_o); RETURN 'reattached'; END IF;
        RETURN 'skipped';
    END IF;
    IF v_g_free AND NOT outbox.partition_guard(v_g, processed_before, failed_before) THEN   -- re-guard: frozen contents
        PERFORM outbox.attach_standalone(guard_parent, v_g);
        IF v_o_free THEN PERFORM outbox.attach_standalone(other_parent, v_o); END IF;
        RETURN 'reattached';
    END IF;
    IF v_g_free THEN EXECUTE format('DROP TABLE %s', v_g); END IF;      -- relispartition = false checked above, same transaction
    IF v_o_free THEN EXECUTE format('DROP TABLE %s', v_o); END IF;      -- guard table passed or is already gone
    RETURN CASE WHEN v_g_free OR v_o_free THEN 'dropped' ELSE 'skipped' END;
END
$fn$;
```

- **Names.** Tables are named `<table>_pYYYYMMDDHHMMSS` from the UTC lower bound. The longest name is `outbox_message_records_p20261109000000_bounds`, 45 characters.
- **The bounds CHECK** makes ATTACH and re-ATTACH scanless. DETACH CONCURRENTLY then finds an implying constraint and adds none of its own; the spike confirms this.

### 4.4 Partitioned DDL (what EnableSql produces)

The column lists come from the migrated tables via LIKE, so REVISION 2/3/5 columns and CHECKs carry over. The PK and index names are EF's, so later EF migrations still find them; a test pins them.

**SingleTable:**
```sql
CREATE TABLE outbox.outbox_messages (LIKE outbox.outbox_messages_plain
    INCLUDING DEFAULTS INCLUDING CONSTRAINTS INCLUDING STORAGE INCLUDING COMPRESSION) PARTITION BY RANGE (id);
ALTER TABLE outbox.outbox_messages ADD CONSTRAINT "PK_outbox_messages" PRIMARY KEY (id);   -- contains the key: globally unique
CREATE INDEX "IX_outbox_messages_fresh" ON outbox.outbox_messages (id)
    WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL;
CREATE INDEX "IX_outbox_messages_due" ON outbox.outbox_messages (next_retry_at, id)
    WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NOT NULL;
CREATE INDEX "IX_outbox_messages_processed" ON outbox.outbox_messages (processed_on_utc) WHERE processed_on_utc IS NOT NULL;
CREATE INDEX "IX_outbox_messages_dead_letters" ON outbox.outbox_messages (failed_permanently_on_utc, id)
    WHERE failed_permanently_on_utc IS NOT NULL;
```

**Split:**
- `outbox_message_records` gets `PARTITION BY RANGE (id)` and `PK_outbox_message_records`.
- `outbox_message_state` gets `PARTITION BY RANGE (id)`, `PK_outbox_message_state` and the four `IX_outbox_message_state_*` indexes exactly as REVISION 1 (fresh `(id)`, due `(next_retry_at, id)`, processed, dead_letters).
- Identical bounds hold by construction. Every ensure calls `create_partitions` for records, then state, with the same arguments, in one transaction.

**Both layouts:**
- No FK.
- No DEFAULT partition.
- No storage parameters. Partitions take server defaults; users run `ALTER TABLE outbox.<partition> SET (...)` (documented).
- ATTACH clones the PK and the partial indexes into each partition.

### 4.5 Maintenance

**Where it runs.** Inside `NpgsqlOutboxStore.PurgeAsync` when the store is in partitioned mode (4.6), on one connection.
- `OutboxCleanupService` runs `CleanupAsync` once at start, then on its timer (unchanged period).
- It logs `PartitionsCreated` and `PartitionsDropped`.
- The advisory key is `const long PartitionLockKey = 0x4F7574626F785054;` ("OutboxPT"), the only key.

**The maintenance transaction prologue.** It is the deadlock fix, and every transactional step uses it:
```sql
BEGIN;
SET LOCAL lock_timeout = '2s';
SELECT pg_try_advisory_xact_lock($1);          -- false: ROLLBACK, skip this step this cycle
LOCK TABLE outbox.outbox_messages IN SHARE UPDATE EXCLUSIVE MODE;
--   Split: LOCK TABLE outbox.outbox_message_records, outbox.outbox_message_state IN SHARE UPDATE EXCLUSIVE MODE (always this order)
```
- The prologue takes SHARE UPDATE EXCLUSIVE on the parents before LIKE's ACCESS SHARE. A DETACH CONCURRENTLY that is waiting between its two transactions holds a session SHARE UPDATE EXCLUSIVE on its parent. So this LOCK waits for at most 2 s and fails with 55P03, instead of holding ACCESS SHARE while the DETACH waits for this transaction.
- 40P01 is still tolerated, as a backstop.

**Ensure** (one transaction): the prologue, then
```sql
SELECT outbox.create_partitions('outbox.outbox_messages', $1, $2, $3);      -- $1 Interval, $2 TimeProvider now, $3 Ahead
--   Split: the same call for 'outbox.outbox_message_records', then 'outbox.outbox_message_state'
COMMIT;
```
Then, outside the transaction, the headroom query (it runs even when the try-lock failed):
```sql
SELECT outbox.message_time(t.hi) FROM outbox.partition_tables('outbox.outbox_messages') t
WHERE t.attached AND NOT t.detach_pending ORDER BY t.hi DESC LIMIT 1;   -- Split: state (records is identical)
```
- Headroom = result − TimeProvider now. It feeds the gauge (4.8).
- If headroom is below one Interval, log Error with the instant at which inserts start failing.
- If the attached count exceeds `MaxPartitions`, log Error naming the attached partitions older than processedBefore. These are the ones a pending row or a dead letter keeps alive.

**DETACH CONCURRENTLY.** Autocommit, one statement on its own (never in a transaction, NpgsqlBatch or prepared command). `CommandTimeout = DetachTimeout`; there is no SET (it would leak through PgBouncer).
```sql
ALTER TABLE outbox.outbox_message_state DETACH PARTITION outbox.outbox_message_state_p20261101000000 CONCURRENTLY
```
1. Transaction 1 takes SHARE UPDATE EXCLUSIVE on the parent and on the partition, marks the partition pending and commits. New snapshots stop seeing the partition.
2. It then waits for every transaction that uses the parent: claims held up to `PublishBatchTimeout`, producer transactions.
3. Transaction 2 takes SHARE UPDATE EXCLUSIVE on the parent and ACCESS EXCLUSIVE on the partition.

It never blocks DML. A timeout or cancel (57014) leaves the partition pending, and the next cycle finalizes it. At most one partition per parent can be pending.

**FINALIZE.** The spike decides which form ships:
- (a) If PG17 accepts it in a transaction block: the prologue, then `ALTER TABLE <parent> DETACH PARTITION <p> FINALIZE`, then COMMIT. 55P03 is tolerated.
- (b) Otherwise, autocommit with `CommandTimeout = DetachTimeout`. First, skip the partition when another backend is detaching it:
```sql
SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_locks WHERE locktype = 'relation' AND relation = $1::regclass
               AND mode = 'ShareUpdateExclusiveLock' AND granted AND pid <> pg_backend_pid())
```

**Finish** (one transaction): the prologue, then `SELECT outbox.finish_partition($guard_parent, $other_parent, $suffix, $processedBefore, $failedBefore); COMMIT;`

**Locks:**

| Step | Parent | Partition / other | Conflicts with runtime DML? |
|---|---|---|---|
| Prologue `LOCK ... SHARE UPDATE EXCLUSIVE` | SHARE UPDATE EXCLUSIVE | none | No. Claims, outcomes, inserts, COPY and purge take ACCESS SHARE, ROW SHARE or ROW EXCLUSIVE. It conflicts only with other maintenance, a waiting DETACH CONCURRENTLY, manual VACUUM/ANALYZE of the parent, and DDL |
| `CREATE TABLE ... (LIKE parent)` | ACCESS SHARE (already covered) | new table: owner | No |
| `ATTACH` (new or re-attach) | SHARE UPDATE EXCLUSIVE | ACCESS EXCLUSIVE on the attached table (empty, or standalone and unused); no scan thanks to the bounds CHECK | No. It invalidates the parent's cached plans, so each statement replans once |
| DETACH CONCURRENTLY, txn 1 / txn 2 | SHARE UPDATE EXCLUSIVE / SHARE UPDATE EXCLUSIVE | SHARE UPDATE EXCLUSIVE / ACCESS EXCLUSIVE | No; it waits, it never blocks |
| FINALIZE | SHARE UPDATE EXCLUSIVE (spike confirms) | ACCESS EXCLUSIVE | No |
| `DROP TABLE` of a standalone table | none | ACCESS EXCLUSIVE on that table only; nothing on `outbox_message_types` (no FK) | No |
| Row purge (4.6) | ROW EXCLUSIVE | row locks, SKIP LOCKED | Unchanged |

**Never used at run time:**
- `CREATE TABLE ... PARTITION OF`: ACCESS EXCLUSIVE on the parent.
- Plain `DETACH`: ACCESS EXCLUSIVE on the parent, plus SHARE on referencing tables.
- `DROP` of any table with `relispartition = true`.

**Tolerated SqlStates** (matched by code only). The store skips the step or suffix and continues:

| Code | Meaning |
|---|---|
| 55P03 | lock_not_available |
| 55000 | already pending detach, or another detach in progress on the parent |
| 42P01 | not a partition, or already gone |
| 57014 | canceled or timed out |
| 40P01 | deadlock |

The spike confirms the exact codes. Anything else propagates to `OutboxCleanupService`'s catch: logged, retried next cycle.

**Instances racing:**
- Transactional steps are serialised by the try-lock.
- Concurrent DETACHes lose with 55000 or 42P01.
- `finish_partition` decides from catalog state and the frozen contents of standalone tables, so every step resumes from the catalog alone after a crash at any point.

**Privileges.** The application role must own the outbox tables (or be a member of the owner role) and have CREATE on schema `outbox`. Documented.

### 4.6 Retention: `PurgeAsync` in partitioned mode

Steps, in order:

1. **Detect the mode** (once, cached in an int field). `SELECT bool_and(relkind = 'p'), bool_or(relkind = 'p') FROM pg_class WHERE oid = ANY(ARRAY[to_regclass(...)])` over the layout's tables. Mismatch handling:
   - Split with one table partitioned and the other not: `InvalidOperationException`.
   - `Partitioning` set and the schema plain: `InvalidOperationException` ("run OutboxPartitioning.EnableSql on a new database").
   - Schema partitioned and `Partitioning` null: log Warning once, then maintain with `OutboxPartitioning.Default`. Producers keep working.
   - Plain schema with `Partitioning` null: today's path, unchanged.
2. **Ensure** (4.5).
3. **List suffixes**, oldest first, with no per-cycle cap. These are the suffixes of tables from `partition_tables(guard parent)`, plus `partition_tables(records)` in Split, where `NOT attached OR detach_pending OR message_time(hi) <= processedBefore`.
4. **For each suffix X.** S is the guard table (`outbox_messages_pX` or `outbox_message_state_pX`); R is the records twin (Split only).
   1. If S or R is pending: FINALIZE it. On a tolerated error, go to the next X.
   2. If S is attached: run the guard (`SELECT outbox.partition_guard(S, $processedBefore, $failedBefore)`, autocommit). If false, keep X: its stragglers go to the row purge. Go to the next X. If true, DETACH CONCURRENTLY S. On a tolerated error, go to the next X.
   3. Split: if R is attached and S is now standalone or missing, DETACH CONCURRENTLY R. On a tolerated error, still go to step iv.
   4. Run Finish (4.5). `'dropped'` counts toward `PartitionsDropped`.

   S is detached before R, so a dead-letter listing never sees a state row without its record. A records leftover whose state twin is attached is re-attached, never dropped. A records leftover whose state twin is gone is dropped.
5. **Bounded row purge** (DELETE fallback). `$3` is the highest `hi` among the suffixes listed in step 3 that are still attached. With none, `$3` is the lowest `lo` of the attached partitions, so nothing is deleted. In plain mode `$3 = 'ffffffff-ffff-ffff-ffff-ffffffffffff'`. The statements are in 4.7. They are not prepared, so they get custom plans and `id < $3` prunes at plan time. Without the bound, the row purge would DELETE a partition's processed rows just before the whole partition qualifies for a drop.
6. **Inbox purge**, unchanged.

**Semantics** (documented):
- Pending rows are never removed: GUIDANCE §4 item 6 and C7 hold.
- Processed rows live from ProcessedRetention up to ProcessedRetention + Interval + CleanupPeriod.
- A dead letter keeps its partition until it expires. Meanwhile that partition's processed rows go by row purge, and the nearly empty partition drops later.
- Dead letters in partitions younger than processedBefore wait for candidacy. This matters only if FailedRetention < ProcessedRetention.
- Partition candidacy follows processedBefore even with DeleteOnComplete.
- **Replay** re-pends the row in place, and the guard keeps its partition.
- **Inside a detach window,** rows of a guard-passing partition are invisible to new statements. A replay of an *expired* dead letter there returns false ("not found"), as when the DELETE path has already removed it.

**WAL.** A DROP writes a few catalog records and unlinks heap, TOAST and indexes. There are no per-row delete records, no purge FPIs, and no prune, freeze or vacuum of those pages.

### 4.7 Statement changes (everything else is byte-identical)

| Statement | Change | Why |
|---|---|---|
| Save batch (`NpgsqlOutboxSaveCommand`), partitioned mode only (`Partitioning != null`) | A leading batch command `SET LOCAL plan_cache_mode = force_custom_plan`, giving `SET LOCAL ...;\n{complete};\n{retry};\nCOMMIT`. The constructor becomes `(OutboxLayoutSql sql, bool deleteOnComplete, bool customPlans)`. It is built once per pooled command, with no per-batch allocation | partprune cannot prune `id = ANY($1)` when the array is a Param. A generic plan would lock and probe every partition. A custom plan prunes at plan time and locks only the touched partitions. E12 `-gen` decides whether it stays (4.12 rule 4) |
| Retry, both layouts, both modes | Adds `AND m.id = ANY(@retry_ids::uuid[])` to the WHERE | The unnest join gives no plan-time pruning; the redundant qual does |
| Split DeleteComplete | The records delete adds `AND r.id = ANY(@completed::uuid[])` | Prunes the records side |
| PurgeProcessed / PurgeFailed, both layouts | `AND id < $3` in the `picked` CTE; Split's records delete adds `AND r.id < $3` | Bounded row purge (4.6) |
| Write-path id validation | Lower bound `max(2020-01-01, now - MaxIdAge)` | Old ids fail at enqueue with `ArgumentException`, not with 23514 inside the business transaction |
| Split FreshRead/DueRead | Changed only if the spike's plan guard at limit 1000 fails. Then, in both modes, the join becomes `FROM c CROSS JOIN LATERAL (SELECT r.type_id, ... FROM outbox.outbox_message_records r WHERE r.id = c.id LIMIT 1) r` | LIMIT 1 blocks pull-up and forces a parameterized nested loop with run-time pruning on the records Append, never a Merge Join over every records PK |

**Unchanged:** Complete, DeleteComplete (SingleTable), Replay, DeadLetters, OldestPending, Insert, InsertUnnest, both COPY targets, and both claims (unless the fallback fires). Inserts and COPY route rows per partition and lock only their targets.

**Expected plans** (pinned by tests and E12):

| Statement | Plan |
|---|---|
| Fresh claim | `Limit -> LockRows -> Append` (ordered, oldest partition first, no Merge Append) over each partition's fresh index. In Split this is inside the MATERIALIZED CTE, then a nested loop on the records PK with run-time pruning |
| Due claim | Merge Append over the due indexes |
| Complete, Retry, DeleteComplete (custom plans) | Only the partitions holding the ids |
| Replay | One partition |

**Lock fan-out.** Each claim locks every partition and its indexes, about (1 + 5) × partitions. That is beyond PG17's 16 fast-path slots, so `MaxPartitions` bounds it and E12 prices it.

### 4.8 Startup check, logs, gauge

**`OutboxSchemaCheck : IHostedService`** (StartAsync only, registered by both registration paths). It runs detection once. A connection failure logs Warning and returns. Then:
- Split with one table partitioned and the other not, a DEFAULT partition on any outbox table (`pg_partitioned_table.partdefid <> 0`), or the marker present on a plain schema: **throw `InvalidOperationException`** and fail startup.
- Partitioned, no `CleanupMarker` and no `PartitioningMarker` in this process: **log Critical once**. The message reads "outbox tables are partitioned but this process neither maintains partitions nor declares that another process does (AddOutboxPartitioning(runCleanupService: false)); inserts fail with 23514 at {newest bound}".
- Partitioned and headroom below one Interval: **log Critical once**, whatever the registration.

**`OutboxLogger` events:** `PartitioningDefaultsUsed` (Warning), `PartitionHeadroomLow` (Error), `PartitionCountHigh` (Error, names partitions), `PartitionStepSkipped` (Debug, SqlState), `PartitionsNotMaintained` (Critical).

**Gauge:** `outbox.partition.headroom` (s, ObservableGauge on `OutboxInstrumentation.Meter`), set from the last ensure. Processes that do not maintain partitions report nothing. Alert when it falls below one Interval.

### 4.9 Migrations and scripts

- **There are no new migration sets.** EF cannot express `PARTITION BY`, and the model does not change. `has-pending-model-changes` stays empty, and EnsureCreated still makes plain tables.
- **There is no existing database** (REVISION 5). Partitioning is chosen when the database is created, like the layout.

**`EnableSql(layout, interval, ahead)`** = `FunctionsSql` + one DO block. Interval is rendered as `interval 'N seconds'` and ahead as an integer. **SingleTable:**
```sql
DO $enable$
BEGIN
    IF (SELECT relkind FROM pg_catalog.pg_class WHERE oid = 'outbox.outbox_messages'::regclass) = 'p' THEN RETURN; END IF;
    LOCK TABLE outbox.outbox_messages IN ACCESS EXCLUSIVE MODE;
    IF EXISTS (SELECT 1 FROM outbox.outbox_messages) THEN
        RAISE EXCEPTION 'outbox: partitioning is enabled only on a new, empty database' USING ERRCODE = '55000';
    END IF;
    ALTER TABLE outbox.outbox_messages RENAME TO outbox_messages_plain;
    CREATE TABLE outbox.outbox_messages (LIKE outbox.outbox_messages_plain
        INCLUDING DEFAULTS INCLUDING CONSTRAINTS INCLUDING STORAGE INCLUDING COMPRESSION) PARTITION BY RANGE (id);
    DROP TABLE outbox.outbox_messages_plain;          -- takes its PK, indexes and type FK with it
    -- 4.4: PK_outbox_messages + the four IX_outbox_messages_* indexes
    PERFORM outbox.create_partitions('outbox.outbox_messages', interval '86400 seconds', now(), 7);
END
$enable$;
```
**Split:** the same block over both tables:
1. Lock records and state.
2. Check both are empty.
3. Rename both to `*_plain`.
4. Create both parents LIKE their `*_plain`.
5. Drop `outbox_message_state_plain`, then `outbox_message_records_plain` (state holds the FK).
6. Add the 4.4 PKs and indexes.
7. Call `create_partitions` for records, then state.

**How each path runs it:**
- **Shipped contexts:** `await db.Database.MigrateAsync(); await db.Database.ExecuteSqlRawAsync(OutboxPartitioning.EnableSql(layout, interval, ahead));`
- **BYO EF:** append `migrationBuilder.Sql(<pasted EnableSql text>)` to the end of the migration that creates the outbox tables (pasting keeps it frozen). That migration's `Down` adds `DROP FUNCTION IF EXISTS` for the 4.3 functions; dropping the parents drops their partitions.
- **Npgsql-only:** run `outbox.sql` / `outbox-split.sql`, then execute the `EnableSql` text with one `NpgsqlCommand`.
- **Tests:** EnsureCreated, then `EnableSql`.

**Later migrations against a partitioned schema** (release notes):
- ADD/DROP/ALTER COLUMN on the parent recurses to the partitions.
- `CREATE INDEX` on the parent recurses, but CONCURRENTLY is not allowed there. Use `CREATE INDEX ON ONLY parent`, then CONCURRENTLY per partition, then `ALTER INDEX ... ATTACH PARTITION`.
- Anything touching the absent FKs must use `IF EXISTS` raw SQL.
- CI applies every shipped migration after EnableSql.

**Not built:** DisableSql. A partitioned database stays partitioned; recreate it to leave.

### 4.10 Spike (postgres:17, `pg_locks` + EXPLAIN; gates everything below)

1. **Blocking.** ByteAether `Ulid -> Guid` keeps the time in the first 12 hex digits of the PostgreSQL uuid (REVISION 3's round trip). `time_bound(t) <= id < time_bound(t + 1 ms)` holds for a ULID and a UUIDv7 made at t.
2. **FINALIZE in a transaction block:** accepted, or 25001? This picks form (a) or (b) in 4.5. Also its lock levels, and whether it adds the bound CHECK.
3. **READ COMMITTED invisibility.** In a transaction begun before DETACH's transaction 1, a statement run after transaction 1 commits does not see the pending partition. The outcome statement then raises 22012. This confirms risk 3 below.
4. **Exact SqlStates** for: a concurrent DETACH on the same parent, DETACH of an already-pending partition, "not a partition", FINALIZE of a partition that is not pending, and the 40P01 path. Reproduce the prologue-less deadlock and show that the prologue turns it into 55P03.
5. **The lock DROP takes on `outbox_message_types`** when a detached table still has the type FK. If it takes no conflicting lock, keep the type FK.
6. **`= ANY($1)` with a generic plan vs `force_custom_plan`:** partitions in the plan and `pg_locks` count after 6+ executions. The Retry and Split DeleteComplete additions prune.
7. **Split claim plan at limit 1000** over 15 records partitions with production-like row counts. A nested loop is expected; otherwise the 4.7 fallback applies.
8. **The bounds CHECK** makes ATTACH and re-ATTACH scanless, and DETACH CONCURRENTLY adds no second constraint.
9. **DETACH CONCURRENTLY through Npgsql** as a single unprepared command, and through PgBouncer transaction mode.

### 4.11 Tests

**Prerequisites** (REVISION 3): spike item 1 as a permanent test, and C#/`outbox.message_time` agreement.

**No database:**
- Every validator rule, at its boundary.
- `MaxIdAge` is PostConfigured to 1 day only when null.
- The name parse `_pYYYYMMDDHHMMSS` (UTC).
- `EnableSql` contains no `{` or `}`.
- The save SQL with `customPlans` starts with the SET LOCAL batch command and is unchanged otherwise.
- Retry contains `m.id = ANY(@retry_ids`.
- Both purge strings contain `id < $3`.
- `OutboxPurged` defaults.

**Fixture.** `LayoutDatabases` gains `single_partitioned` and `split_partitioned` (EnsureCreated + `EnableSql(layout, 1 day, 3)`).
- Tier 1 runs `OutboxStoreContractTests`, `RetentionTests`, the writer contract suites and the new tests on all four databases.
- Tier 2: a CI job with `OUTBOX_TEST_PARTITIONED=1` reruns every suite on the partitioned databases.
- Time-based tests start a `FakeTimeProvider` at real UtcNow, build ids at fake instants, and advance it. Ensure uses `p_now`, so partitions follow the fake clock.

**Schema:**
- `relkind = 'p'` everywhere.
- Partitions are contiguous from one Interval before now through now + Ahead.
- Split's records and state bounds are identical.
- Every partition has `<name>_bounds`.
- PK and index names and predicates equal the migration's (pinned).
- There is no FK and no DEFAULT.
- A second EnableSql is a no-op.
- EnableSql on a table with one row raises 55000 and changes nothing.
- `has-pending-model-changes` is false.

**Routing:**
- Every writer mode puts rows in the partition matching their id time (`tableoid::regclass`).
- A duplicate id raises 23505.
- An id older than `MaxIdAge` raises `ArgumentException` on every write path; one at `now - MaxIdAge + 1 ms` is accepted.
- An id below the oldest partition, inserted through raw SQL, raises 23514 and leaves zero rows in both Split tables.

**Plans:**
- Fresh claim: `Limit -> LockRows -> Append`, not Merge Append, at limits 1 and 1000.
- Split: a nested loop with run-time pruning on records at limit 1000 over 15 seeded partitions.
- Due claim: Merge Append.
- After 6 executions of the save in partitioned mode, `pg_locks` in the save transaction holds only the touched partitions. Without the SET it holds all of them (documents the `-gen` arm).

**Ensure:**
- Creates partitions to now + Ahead; a second call creates none.
- After the newest partitions are dropped by hand, the next PurgeAsync recreates them contiguously.
- Changing Interval from 1 day to 6 h: the next ensure realigns (the first new partition ends at the next 6 h boundary), with no 42P17.
- Two concurrent ensures: one creates, no error, no duplicates.
- An ATTACH while a claim transaction is open finishes in under 1 s.
- **Deadlock regression:**
  1. A blocker transaction holds a claim.
  2. DETACH CONCURRENTLY is started on another connection and is waiting.
  3. Ensure runs: it returns within about 2 s having skipped (55P03), with no 40P01.
  4. The blocker commits: the DETACH completes.

**Retention** (both layouts, UPDATE and DeleteOnComplete):

| Candidate partition holds | Expected |
|---|---|
| Only processed rows past the cutoff | Dropped (both twins in Split); `PartitionsDropped = 1`; `n_tup_del` on the parent stays 0 |
| A pending row (fresh, due or waiting retry) | Kept, row untouched, never detached (no pending-detach state observed) |
| An unexpired dead letter | Kept; its processed rows are row-purged; dropped once the dead letter expires |
| An expired dead letter | Dropped |
| (any partition newer than processedBefore) | Never detached; its processed rows are never row-deleted |

Inbox purge is unchanged.

**Races and recovery:**
- **Replay race.** A replay transaction on a candidate's expired dead letter commits while DETACH waits. `finish_partition` re-attaches, and the message is claimed and published.
- **Spike item 3 as a test.** A claim of that replayed row before DETACH's transaction 1 makes the save fail with 22012, and the batch is re-read and published once more. Asserted as the documented duplicate.
- **Cancelled DETACH** (`pg_cancel_backend`): the partition is pending; the next PurgeAsync finalizes and drops it.
- **Two adjacent standalone partitions with pending rows** (critique A1): both are re-attached with their own bounds and drained, with no 42P17.
- **R pending, S standalone and passing:** S is dropped, R stays. During this, `pg_locks` never shows an ACCESS EXCLUSIVE request on either parent. The next cycle finalizes and drops R.
- **Leftovers:** a records leftover with an attached state twin is re-attached; one with no state twin is dropped; an empty standalone table is dropped.
- **Two stores purging at once:** dropped = eligible, no exception, nothing left pending.
- **FINALIZE while another backend's DETACH is in progress:** skipped (form b) or 55P03 (form a), with the cycle not blocked.

**Startup and mismatch:**
- The marker on a plain schema throws.
- Half-partitioned Split throws.
- A DEFAULT partition throws.
- Partitioned with no cleanup and no marker logs Critical.
- `AddOutboxPartitioning(runCleanupService: false)` logs nothing.
- Partitioned with `Partitioning` null: PurgeAsync maintains with defaults and logs Warning.
- Headroom: with ensure suppressed (try-lock held elsewhere) and the fake clock past the lookahead, Error and Critical are logged and an insert beyond the last partition raises 23514.

**Registration:**
- `AddOutboxPartitioning` sets `Partitioning` on the stores of both paths.
- It registers the cleanup service once, even when called twice.
- `DetachTimeout` follows `PublishBatchTimeout`.

**Allocation:** the steady-state `ReadBatchAsync`/`SaveAsync` loop allocates the same per batch partitioned and plain (±1%).

### 4.12 E12 arms (same harness, real registration, same metrics)

**Common settings.** The harness calls `PurgeAsync` every 10 s and registers `AddOutboxPartitioning(interval, ahead, runCleanupService: false)`. Option values, all of which pass the production validator with no override:
- `MaxIdClockSkew` 5 s, `MaxIdAge` 30 s.
- `ProcessedRetention` 60 s.
- `FailedRetention` 60 s (300 s in the DL arms), `InboxRetention` 300 s.
- `OutboxProcessorFrequencySeconds = 1`, so CleanupPeriod = 60 s and rule 2 needs Interval × Ahead ≥ 125 s.

| Arm | Setup | Estimated partitions | Baseline | Cells |
|---|---|---|---|---|
| L1-U-P | SingleTable, Interval 15 s, Ahead 9 (135 s) | ceil(60/15) + 9 + 1 = 14 | L1-U-noTypeFK (P has no FKs) and the better of L1-U / L1-UF | all |
| S-U-P | Split, same | 14 | S-U-noFK with the type FK also dropped | all |
| L1-D-P / S-D-P | -P + DeleteOnComplete | 14 | L1-D / S-D | 1 KiB, profile M (S-D-P also 64 KiB) |
| L1-U-P25 / S-U-P25 | Interval 8 s, Ahead 16 (128 s) | 25 | matching -P | 1 KiB, profile M |
| L1-U-P38 / S-U-P38 | Interval 5 s, Ahead 25 (125 s) | 38 | matching -P | 1 KiB, profile M |
| L1-U-P-gen / S-U-P-gen | -P without the SET LOCAL prefix (internal test switch) | 14 | matching -P | 1 KiB, profile M |
| L1-U-P-DL / S-U-P-DL | -P, 5% and 20% injected failures, RetryIntervals [1 s], MaxRetries 2, FailedRetention 300 s | about 34 live | the non-P arm at the same rates | 1 KiB, profile M |

**Extra probes:**
- `pg_stat_activity` every 5 ms (`LWLock:LockManager`, `Lock:relation`).
- `pg_locks` count and fast-path share per claim and save backend.
- Insert and claim latency split by "DETACH, ATTACH or FINALIZE in flight" (from maintenance log timestamps).
- Partitions dropped against kept, by guard reason.
- Row-purge rows and WAL against drops.
- WAL split into catalog/DROP records and the rest (`pg_walinspect`).
- Sizes summed over `pg_partition_tree`.
- `n_dead_tup` and autovacuum time over partitions.
- 22012 count per arm.

**Decision rule** (fixed before running; partitioning is never the default, the rule decides docs and defaults):
1. **Disqualification.** Loss, a partition dropped while holding a pending row (id ledger), or any duplicate or 22012 above the arm's non-P baseline disqualifies. E12 has no replays, so the replay race cannot explain one.
2. **Recommend partitioning for a layout** (docs/storage-layouts.md) only if its -P arm, against its baseline, on profile M, U mode, `wal_level=replica`, meets all of:
   - total WAL per message at least 20% lower with non-overlapping ranges over the 3 repetitions, OR end-of-run heap + TOAST + index size plus autovacuum time at least 30% lower;
   - drain throughput at least 0.95×;
   - claim p99 at most 1.2×;
   - insert p99 during maintenance at most 1.2×, with no maintenance-attributable stall above 50 ms at p99.

   Otherwise the docs say "no measurable gain; do not enable".
3. **Partition cap.** The default `MaxPartitions` becomes the largest tested count (14, 25 or 38) whose arm passes both of:
   - claim p99 at most 1.3× the -P arm;
   - `LockManager` waits under 5% of claim time.

   If even P25 fails, the docs recommend Interval ≥ ProcessedRetention / 8, and a claim pruning qual is designed as a follow-up.
4. **plan_cache_mode.** Keep the SET LOCAL prefix unless `-gen` has save p99 at most 0.9× of -P with LockManager share no higher. In that case remove it, along with its test.
5. **Dead letters.** Report the fraction of eligible partitions dropped against those that fell back to the row purge. If under 50% are dropped at 5% failures:
   - the docs say partitioning pays only when dead letters are rare or FailedRetention ≤ ProcessedRetention + Interval;
   - a follow-up designs a tail partition with the no-rewrite re-attach (detach the tail, re-attach the same table with a wider upper bound, insert only the expired partition's survivors through the parent).
6. **DeleteOnComplete.** Recommend D-P only if it beats D by the rule 2 WAL or size margin.
7. **Allocations.** Bytes per message are within ±1% of the non-P arm. Any difference is a bug to fix before deciding.

### 4.13 Risks

1. **Id byte order (blocking).** See spike item 1.
2. **Running out of partitions** is the main new failure mode. If nobody runs cleanup for Interval × Ahead, inserts fail with 23514. Mitigations:
   - the startup Critical check;
   - the headroom gauge and its Error log;
   - maintenance at service start;
   - a 7-interval default lookahead against 1 min of skew.
3. **Replay racing a detach.** A replay committed between the guard and DETACH's transaction 1, and claimed before it, makes the save see fewer rows. The 22012 rolls the batch back and the batch is published again. This is at-least-once, explained and rare (it needs a replay of an *expired* dead letter); the re-guard re-attaches the row. It is unverified until spike item 3.
4. **Lock fan-out.** Claims lock every partition. It is bounded by `MaxPartitions` and priced by E12. Outcome statements prune only with custom plans (4.7).
5. **Pinned partitions.** Dead letters keep partitions for FailedRetention. Rows whose type this process cannot dispatch stay pending and pin theirs forever. The Error log names them, and the fallback is the row purge.
6. **Long transactions delay DETACH.** It waits up to DetachTimeout and stays pending until FINALIZE. A long REPEATABLE READ (for example pg_dump) postpones retention but never blocks DML.
7. **No FKs.** Split relies on its explicit two-table statements. A bogus `type_id` written by hand is no longer rejected; it is caught at dispatch as an unknown type. Future migrations touching these FKs need `IF EXISTS`.
8. **Runtime DDL needs ownership** of the outbox tables. DML-only roles cannot use this mode.
9. **Npgsql and PgBouncer.** DETACH CONCURRENTLY (and FINALIZE in form b) must be a lone, unprepared autocommit command, with a client-side CommandTimeout.
10. **Operations.** Monitoring sums over `pg_partition_tree`. Autovacuum never analyzes the parent, which is harmless for these index-driven statements. CDC needs `publish_via_partition_root = true`. CONCURRENTLY index builds go per partition.
11. **Retention granularity.** Processed rows can outlive ProcessedRetention by up to one Interval plus one cleanup period.

**Not built** (each has an E12 or user trigger):
- DEFAULT or overflow partitions;
- a tail partition (rule 5);
- DisableSql;
- pg_partman;
- a partitioned inbox;
- a claim pruning qual (rule 3);
- a separate maintenance service;
- metrics beyond the headroom gauge;
- golden `.sql` files.

### 4.14 File plan (paths relative to the repo)

1. ADD `Princz.Outbox/Outbox/Storage/OutboxPartitioning.cs`: the record, `FunctionsSql`, `EnableSql`, `PartitionLockKey`, and the partitioned PurgeAsync helpers (detection, ensure, suffix loop, finish) as internal statics taking an `NpgsqlConnection`.
2. CHANGE `Outbox/Storage/NpgsqlOutboxStore.cs`: the `Partitioning` property, the cached mode field, partitioned PurgeAsync, `$3` on the purges, and `NewSave()` passing `customPlans: Partitioning is not null`.
3. CHANGE `Outbox/Storage/NpgsqlOutboxCommands.cs`: the save constructor's `customPlans` adds the SET LOCAL batch command.
4. CHANGE `Outbox/Storage/OutboxStorageLayout.cs` (`OutboxLayoutSql`): the Retry `ANY` qual, the Split DeleteComplete records qual, purge `$3` (and the contract comment: `$3` upper id bound), and, only if the spike demands it, the Split claim LATERAL form.
5. CHANGE `Outbox/Options/OutboxOptions.cs`: `MaxIdAge`. ADD `OutboxPartitioningValidator`. CHANGE `OutboxMessageIds` validation: the lower bound.
6. CHANGE `Outbox/BackgroundService/ServiceCollectionExtensions.cs`: `AddOutboxPartitioning`, `PartitioningMarker`, `CleanupMarker`, `Partitioning(sp)` on both paths, and the `OutboxSchemaCheck` registration. ADD `Outbox/Storage/OutboxSchemaCheck.cs`.
7. CHANGE `Outbox/Cleanup/OutboxCleanupService.cs`: a run at start, and the partition counts in `LogCleanupCompleted`.
8. CHANGE `Logging/OutboxLogger` (the five events) and `Telemetry/OutboxInstrumentation.cs` (headroom gauge).
9. Tests (4.11). E12 arms (4.12). Docs: `docs/storage-layouts.md` (a partitioning section and the E12 verdict), `docs/monitoring.md` (per-partition queries, headroom alert), release notes (MaxIdAge, `OutboxPurged`, the Retry/purge SQL, no FKs in partitioned mode).

## REVISION 3 (owner decision, 2026-11-09): ids carry the time; occurred_on_utc is dropped. Breaking

**Rule.** Every outbox message id must be time-ordered: a ULID (the default, `OutboxMessageIds.New()`) or a UUIDv7. Both put the Unix time in milliseconds in the first 48 bits, big-endian in PostgreSQL's uuid byte order (verify for the ULID-to-Guid conversion with a test that round-trips a known time through PostgreSQL).

**Validation at enqueue** (every write path: Npgsql batch, array, COPY, EF interceptor/unit of work): decode the 48-bit time from the id and reject the message with an `ArgumentException` naming the id unless `2020-01-01T00:00:00Z <= time <= now + OutboxOptions.MaxIdClockSkew` (new option, default 5 min, `now` from the injected `TimeProvider`). A random v4 id fails this with probability > 99%; an explicitly empty id is still rejected as today. Put the decode in one helper (`OutboxMessageIds.GetTimestamp(Guid)` returning `DateTimeOffset`), allocation-free, used by validation, tests and anything else that needs the time. Update the `IOutboxEvent.OutboxMessageId` docs: ids must be ULID or UUIDv7; business/deterministic dedup keys belong in the inbox key, not the message id.

**Schema.** Drop `occurred_on_utc` from `outbox_messages` (SingleTable) and from `outbox_message_records` (Split). Both layouts' fresh index becomes `(id)` with the same partial predicate, the due index `(next_retry_at, id)`, and both fresh claims `ORDER BY id`, due claims `ORDER BY next_retry_at, id`. The SQL time of an id is:
```sql
-- outbox.message_time(id): immutable, parallel safe; create it in both migrations
CREATE FUNCTION outbox.message_time(id uuid) RETURNS timestamptz LANGUAGE sql IMMUTABLE PARALLEL SAFE
RETURN to_timestamp(('x' || substr(replace(id::text, '-', ''), 1, 12))::bit(48)::bigint / 1000.0);
```
(Check it returns the same instant as the C# helper for ULID and UUIDv7 ids; prefer a cheaper body, e.g. via `uuid_send`, if one returns the same values.) Oldest pending becomes `outbox.message_time` of the first id of each lane index (no join, no column). Dead-letter listings and monitoring docs that showed `occurred_on_utc` show `outbox.message_time(id)`. Remove `OccurredOnUtc` from `OutboxMessageEntity`, `OutboxContentMetadata` (keep what the writers still need), the insert/COPY column lists, `CopyColumns.OccurredOn`, and the conversion SQL. Regenerate the squashed migrations (both sets) and the .sql scripts.

**Tests.** Ids outside the window are rejected on every write path (v4 random, far future, before 2020); ULID and UUIDv7 pass; the C# helper and `outbox.message_time` agree; the fresh lane claims in id order in both layouts; the oldest-pending gauge equals the time of the oldest pending id. Update tests that set `OccurredOnUtc` or relied on a fake `TimeProvider` for message times (generate ids at the fake time instead, e.g. a test helper that builds a ULID for a given instant).

**Why.** Saves 8 bytes per row and one index key column, makes both layouts order the same way, and makes the id range a valid partition key (REVISION 4, being designed separately: optional id-range partitioning with partition-drop retention).

## REVISION 2 (owner decision, 2026-11-09): per-row content format and encoding. Breaking changes allowed

Every outbox row records how its `content` was produced, so publishing, deserializing and monitoring never sniff bytes.

**Columns** (both layouts; immutable, so on `outbox_messages` in SingleTable and on `outbox_message_records` in Split, right after `type_id`):
```sql
content_format   smallint NOT NULL DEFAULT 0,   -- OutboxContentFormat
content_encoding smallint NOT NULL DEFAULT 0    -- OutboxContentEncoding
```
No length column: the claim reads `octet_length(content)`, which PostgreSQL takes from the datum header without decompressing. An uncompressed-length column is added only together with a library-level codec whose frames do not carry it (none exists; MessagePack's Lz4BlockArray carries its own lengths).

**Types** (Princz.Outbox, public):
```csharp
/// <summary>Serializer that produced a row's content. Values are stored; never renumber. 0 = written before the column existed
/// (or by an unknown producer): readers fall back to sniffing.</summary>
public enum OutboxContentFormat : short { Unknown = 0, Json = 1, MessagePack = 2, MemoryPack = 3, Raw = 4 }
/// <summary>Transformation applied on top of the format. Values are stored; never renumber.</summary>
public enum OutboxContentEncoding : short { None = 0, MessagePackLz4BlockArray = 1 }
```
Custom serializers may use format values >= 1000 (document it); the publisher then needs `IOutboxSerializer.GetContentType(format)`.

**Serializer contract (breaking).** `IOutboxSerializer` gains `OutboxContentFormat Format { get; }`. Serializing into a writer returns the encoding it applied (`OutboxContentEncoding Serialize<T>(T message, IBufferWriter<byte> writer)`; the `byte[]` overloads return `(byte[] Content, OutboxContentEncoding Encoding)` or an equivalent struct, choose the least-allocating shape). Deserialization takes the stored pair: `Deserialize(ReadOnlySpan<byte> data, Type type, OutboxContentFormat format, OutboxContentEncoding encoding)` (and the memory overload). `GetContentType(ReadOnlySpan<byte>)` is replaced by a mapping from `(format, encoding)` to AMQP `content-type` and `content-encoding` (`application/json`, `application/x-msgpack`, `application/x-memorypack`, `application/octet-stream`; encoding 1 -> `content-encoding: x-msgpack-lz4blockarray`). Format `Unknown` keeps today's sniffing so old rows still publish and deserialize correctly. Update STJ, MemoryPack and the MessagePack integration.

**MessagePack in-body prefix (breaking).** New rows are written without the 10-byte `PBOXMPK` header: format and LZ4 now live in the columns, and the body is plain MessagePack (or an Lz4BlockArray extension) that any MessagePack reader understands. Rows with `content_format = Unknown` that start with the magic are still read (legacy). Keep the existing per-payload LZ4 threshold.

**Write paths.** Every writer stores both columns: Npgsql batch INSERT, array/unnest INSERT, binary COPY (both COPY targets in Split: the columns go to records; add `CopyColumns.Format | Encoding`), CommitWithInsert, and EF (`OutboxMessageEntity.ContentFormat`, `ContentEncoding`, set by the save interceptor and EFCoreOutboxUnitOfWork). The format is constant per serializer, the encoding per message. `OutboxContentMetadata` carries the encoding. No new per-message allocation.

**Read path.** Both claims also return `content_format, content_encoding` (append them after the existing five columns so the read loop changes minimally; update the contract comment in `OutboxLayoutSql`). `OutboxStoredMessage` gains `Format` and `Encoding` (it is a record struct; no allocation). The RabbitMQ publisher sets `ContentType` and, when non-zero, `ContentEncoding` from them; an explicitly configured `RabbitMqOutboxPublisherOptions.ContentType` still wins. The MassTransit publisher deserializes with them.

**Schema.** Regenerate the squashed `OutboxInitialSchema` migration (the owner prefers one squashed migration over an additive one; delete and re-add it with `dotnet ef`, then regenerate `outbox.sql`), and the Split set likewise. Update `OutboxLayoutSwitch` conversion SQL to carry both columns.

**Tests.** Per writer mode and layout: the stored pair matches the serializer and the LZ4 threshold; the publisher sets `content-type`/`content-encoding` from the row, not by sniffing; a legacy row (both columns 0, JSON or prefixed MessagePack body) still publishes and deserializes; a new MessagePack row has no prefix and a plain MessagePack reader decodes it; mixed formats in one batch publish with per-row headers. Update the existing MessagePack/RabbitMq publisher tests that assumed the prefix.

## REVISION 1 (owner decision, 2026-11-09): split by mutability, not by payload. Supersedes section 3 and every Split detail elsewhere

The split layout separates **columns that never change after insert** from **columns that change together during dispatch**. It is not a "payload table". Wherever sections 1-8 say `outbox_message_payloads`, read `outbox_message_records` with the columns below; wherever they put `occurred_on_utc` or `type_id` on state, they move to records. Anything in code already written from the old section 3 (Split SQL in `OutboxLayoutSql`, the EF split mapping) must be rewritten to this revision.

| Table | Columns | Written |
|---|---|---|
| `outbox.outbox_message_records` (immutable) | `id uuid PK` (CHECK not empty), `occurred_on_utc timestamptz NOT NULL`, `type_id integer NOT NULL` (FK to `outbox_message_types`, RESTRICT), `content bytea NOT NULL` | Once, at insert. Never updated. Deleted only by retention or DeleteOnComplete |
| `outbox.outbox_message_state` (mutable) | `id uuid PK` (FK to records.id ON DELETE CASCADE), `retry_count integer NOT NULL DEFAULT 0`, `next_retry_at timestamptz NULL`, `processed_on_utc timestamptz NULL`, `failed_permanently_on_utc timestamptz NULL`, `error text NULL` | Inserted with defaults (only `id`), then every claim outcome, retry, dead-letter and replay updates only this row |

Column order inside state: `id`, the three timestamps, `retry_count`, `error`. In records: `id`, `occurred_on_utc`, `type_id`, `content`.

**Claim ordering.** `occurred_on_utc` is not on state, so the fresh lane orders by `id`. Ids are ULIDs (`OutboxMessageIds`), which sort by creation time across milliseconds; delivery is unordered anyway. This is a documented behaviour difference from SingleTable (which orders by `occurred_on_utc, id`).

**Indexes (all on state, all partial):**
```sql
CREATE INDEX "IX_outbox_message_state_fresh" ON outbox.outbox_message_state (id)
    WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL;
CREATE INDEX "IX_outbox_message_state_due" ON outbox.outbox_message_state (next_retry_at, id)
    WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NOT NULL;
CREATE INDEX "IX_outbox_message_state_processed" ON outbox.outbox_message_state (processed_on_utc)
    WHERE processed_on_utc IS NOT NULL;
CREATE INDEX "IX_outbox_message_state_dead_letters" ON outbox.outbox_message_state (failed_permanently_on_utc, id)
    WHERE failed_permanently_on_utc IS NOT NULL;
```
Use whatever indexes the SingleTable layout has for processed rows and dead letters as the template (if SingleTable has no processed/dead-letter index, mirror that instead and say so). No index on records besides its PK (and no `type_id` index, as today).

**EF mapping.** Entity splitting with records as the main fragment (id, occurred_on_utc, type_id, content, the CHECK, the type FK) and state as the split fragment (the mutable columns, the indexes, the `retry_count` default). The linking FK is state -> records ON DELETE CASCADE.

**Statements:**
```sql
-- FreshRead ($1 = limit); output columns unchanged: id, type_id, retry_count, octet_length(content), content
WITH c AS MATERIALIZED (
    SELECT id, retry_count FROM outbox.outbox_message_state
    WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL
    ORDER BY id LIMIT $1
    FOR NO KEY UPDATE SKIP LOCKED)
SELECT c.id, r.type_id, c.retry_count, octet_length(r.content), r.content
FROM c JOIN outbox.outbox_message_records r ON r.id = c.id

-- DueRead
WITH c AS MATERIALIZED (
    SELECT id, retry_count FROM outbox.outbox_message_state
    WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
      AND next_retry_at IS NOT NULL AND next_retry_at <= statement_timestamp()
    ORDER BY next_retry_at, id LIMIT $1
    FOR NO KEY UPDATE SKIP LOCKED)
SELECT c.id, r.type_id, c.retry_count, octet_length(r.content), r.content
FROM c JOIN outbox.outbox_message_records r ON r.id = c.id

-- Complete, Retry, Replay: the section 3.4 / 3.6 / 3.7 statements unchanged (they touch only state).

-- DeleteComplete
WITH deleted AS (
    DELETE FROM outbox.outbox_message_state
    WHERE id = ANY(@completed::uuid[]) AND processed_on_utc IS NULL
    RETURNING id
), records AS (
    DELETE FROM outbox.outbox_message_records r USING deleted WHERE r.id = deleted.id)
SELECT 1 / CASE WHEN count(*) = cardinality(@completed::uuid[]) THEN 1 ELSE 0 END FROM deleted

-- DeadLetters ($1 = limit)
SELECT s.id, r.type_id, s.retry_count, s.error, s.failed_permanently_on_utc
FROM outbox.outbox_message_state s JOIN outbox.outbox_message_records r ON r.id = s.id
WHERE s.failed_permanently_on_utc IS NOT NULL
ORDER BY s.failed_permanently_on_utc, s.id LIMIT $1

-- OldestPending: first entry of each lane index, then its occurred_on_utc. The fresh half is the lowest id (ULID time),
-- not min(occurred_on_utc) over all fresh rows; same approximation the due half already makes.
SELECT LEAST(
    (SELECT r.occurred_on_utc FROM outbox.outbox_message_records r WHERE r.id = (
        SELECT id FROM outbox.outbox_message_state
        WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL
        ORDER BY id LIMIT 1)),
    (SELECT r.occurred_on_utc FROM outbox.outbox_message_records r WHERE r.id = (
        SELECT id FROM outbox.outbox_message_state
        WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
          AND next_retry_at IS NOT NULL AND next_retry_at <= statement_timestamp()
        ORDER BY next_retry_at, id LIMIT 1)))

-- PurgeProcessed ($1 cutoff, $2 limit); PurgeFailed the same on failed_permanently_on_utc
WITH picked AS MATERIALIZED (
    SELECT id FROM outbox.outbox_message_state
    WHERE processed_on_utc IS NOT NULL AND processed_on_utc < $1 LIMIT $2 FOR UPDATE SKIP LOCKED
), gone AS (
    DELETE FROM outbox.outbox_message_state m USING picked WHERE m.id = picked.id RETURNING m.id)
DELETE FROM outbox.outbox_message_records r USING gone WHERE r.id = gone.id

-- Insert (one batch command per message, $1 id, $2 occurred, $3 type_id, $4 content)
WITH r AS (INSERT INTO outbox.outbox_message_records (id, occurred_on_utc, type_id, content) VALUES ($1, $2, $3, $4))
INSERT INTO outbox.outbox_message_state (id) VALUES ($1)

-- InsertUnnest
WITH r AS (
    INSERT INTO outbox.outbox_message_records (id, occurred_on_utc, type_id, content)
    SELECT * FROM unnest(@ids::uuid[], @occurred::timestamptz[], @types::integer[], @contents::bytea[]))
INSERT INTO outbox.outbox_message_state (id) SELECT * FROM unnest(@ids::uuid[])
```
**Copy targets, in order:** `COPY outbox.outbox_message_records (id, occurred_on_utc, type_id, content) FROM STDIN (FORMAT BINARY)` with `Id|OccurredOn|TypeId|Content`, then `COPY outbox.outbox_message_state (id) FROM STDIN (FORMAT BINARY)` with `Id`.

`Tables = ["outbox_message_records", "outbox_message_state"]`. `OutboxLayoutSql.LayoutOf(model)` checks for the table name `outbox_message_records`.

**Conversion SQL** (`OutboxLayoutSwitch`) moves `id, occurred_on_utc, type_id, content` into records and `id, retry_count, next_retry_at, processed_on_utc, failed_permanently_on_utc, error` into state; the reverse joins them back. Same locking and index-after-load rules as section 3.10.

**Tests (section 6).** Test 2 becomes "records never rewritten": under Split, after insert, claim, complete, retry, exhaustion and replay, `pg_stat_get_xact_tuples_updated('outbox.outbox_message_records'::regclass) = 0` and each record row's `xmin`/`ctid` is unchanged. Add: the fresh lane under Split claims in id order.

**E12.** Unchanged, except the hypothesis: completion and retry now rewrite only a ~60-byte state tuple instead of the full row (or the payload-less row of the old plan). The state table is small enough to stay in shared buffers; record its size and buffer residency (pg_buffercache) per arm.

## 0. Decisions

**Base.** The base is the "minimal" winner, unchanged in these respects:
- one internal SQL object, `OutboxLayoutSql`;
- one public `OutboxStorageLayout` enum;
- one marker registration, `AddOutboxStorageLayout`;
- `Layout { get; init; }` on the store, so the pinned constructor signatures stay valid.

**Fixes for the flaws the judges found:**

| Flaw | Fix |
|---|---|
| Switching is enum-only, with no cleanup or third-party seam | A new public **`IOutboxRetention`** sits next to `IOutboxStore` and `IOutboxUnitOfWorkProvider`. Cleanup becomes non-generic over it, so every storage implementation is three interfaces with `TryAdd` and no EF dependency. This also closes the existing gap that the Npgsql-only registration path has no cleanup. |
| Cleanup is EF-only | Retention moves onto `NpgsqlOutboxStore`, which already opens connections in both modes (`OpenAsync`). |
| The env-var matrix cannot run both layouts in one process | Two tiers: the contract suites run **both layouts in every run** (two context types, two databases per container); the env var only re-runs the long tail of suites. |
| `type_id` on payloads forces a join for dead letters | `type_id` moves to **state** (performance design). The payload table is a pure `(id, content)` blob. |
| The switch hand-inserts `__EFMigrationsHistory` rows | `OutboxLayoutSwitch.Script(DbContext, target)` builds the history row through EF's own `IHistoryRepository`. BYO contexts paste a public constant. |
| `CopyFirst`/`CopyState` is a two-slot special case | Replaced by `CopyTarget[]` with `[Flags] CopyColumns` (performance and provider designs). |
| `[EntityTypeConfiguration]` leaks the single-table CHECK into the split model | The attribute is removed, as in the minimal design. |
| LEFT JOIN / COALESCE missing-payload livelock | Not adopted. An inner join is enough because the FK runs **state → payloads**. |
| Eager payload delete hides processed rows from EF | Not shipped. It is priced only in a harness arm, through SQL triggers, so no `InternalsVisibleTo` is needed. |
| Hand-edited EF migration | Not used. The split migration set is purely generated. |

**Kept from the minimal design:**
- **FK direction state → payloads.** The FK insert check's `FOR KEY SHARE` lands on the immutable payload row, so a pending state row cannot exist without its payload.
- **MATERIALIZED claim CTE.** It locks and limits on the state table alone, so the plan is guarded by construction.
- **Explicit deletes of both tables.** The SQL stays correct without the FK.

**SingleTable stays the default.** E12 decides whether that changes.

## 1. The seam

### 1.1 Public surface (new types: 1 enum, 1 interface, 1 record struct, 1 static class, 1 DbContext)

`Princz.Outbox/Outbox/Storage/OutboxStorageLayout.cs`:
```csharp
namespace Princz.Outbox.Outbox.Storage;

/// <summary>Physical table layout of the PostgreSQL outbox. Must match the schema (outbox.sql or outbox-split.sql).</summary>
public enum OutboxStorageLayout
{
    /// <summary>outbox.outbox_messages: state and payload in one row. Default.</summary>
    SingleTable = 0,
    /// <summary>outbox.outbox_message_state (narrow, updated) + outbox.outbox_message_payloads (write-once).</summary>
    Split = 1,
}
```

`Princz.Outbox/Outbox/Storage/IOutboxRetention.cs`:
```csharp
/// <summary>Retention for one storage implementation. Outbox and inbox history older than the cutoffs is deleted in
/// LIMIT-bounded batches until a batch comes back short. Safe to run on several instances (SKIP LOCKED).</summary>
public interface IOutboxRetention
{
    ValueTask<OutboxPurged> PurgeAsync(DateTime processedBefore, DateTime failedBefore, DateTime inboxBefore,
        int batchSize, CancellationToken ct = default);
}
public readonly record struct OutboxPurged(int Processed, int Failed, int Inbox);
```

`NpgsqlOutboxStore`, in addition to the existing members:
```csharp
public abstract class NpgsqlOutboxStore : IOutboxStore, IOutboxRetention, IDisposable, IAsyncDisposable
{
    public bool DeleteOnComplete { get; init; }                         // existing
    /// <summary>The table layout this store reads and purges. Set once, when the store is built. Default SingleTable.</summary>
    public OutboxStorageLayout Layout { get; init; }
    private protected OutboxLayoutSql Sql => OutboxLayoutSql.For(Layout);   // static instance, no allocation
    private protected NpgsqlOutboxSaveCommand NewSave() => new(Sql, DeleteOnComplete);
    public ValueTask<OutboxPurged> PurgeAsync(DateTime processedBefore, DateTime failedBefore, DateTime inboxBefore,
        int batchSize, CancellationToken ct = default);   // OpenAsync(ct); loop Sql.PurgeProcessed, Sql.PurgeFailed, InboxPurgeSql
}
```
- The constructors of `NpgsqlPooledOutboxStore` and `NpgsqlLaneOutboxStore` do not change. `OutboxRegistrationCompatibilityTests:28` keeps passing.
- `Layout` follows the `DeleteOnComplete` pattern. The pools build their commands lazily, after the object initializer has run, so the existing `DeleteOnComplete` comment covers `Layout` too.

Writer: a trailing optional parameter.
```csharp
public sealed class NpgsqlOutboxUnitOfWorkProvider(NpgsqlDataSource dataSource, IOutboxSerializer outboxSerializer,
    TimeProvider timeProvider, IOutboxNotifier? notifier = null, bool useArrayInsert = false, bool useBinaryCopy = false,
    OutboxWriterMode writerMode = OutboxWriterMode.Compatibility, bool commitWithInsert = false,
    OutboxStorageLayout layout = OutboxStorageLayout.SingleTable) : IOutboxUnitOfWorkProvider
```

EF:
```csharp
public static ModelBuilder AddOutboxEntities(this ModelBuilder modelBuilder, OutboxStorageLayout layout = OutboxStorageLayout.SingleTable);
public sealed class OutboxMessageConfiguration(OutboxStorageLayout layout = OutboxStorageLayout.SingleTable) : IEntityTypeConfiguration<OutboxMessageEntity>;

public class OutboxDbContext : DbContext, IOutboxDbContext
{
    /// <summary>EF caches one model per context type, so this must be a per-type constant.</summary>
    protected virtual OutboxStorageLayout StorageLayout => OutboxStorageLayout.SingleTable;
    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.AddOutboxEntities(StorageLayout);
}
/// <summary>Ready-made split context. It owns the Migrations/Split set.</summary>
public class OutboxSplitDbContext : OutboxDbContext
{
    public OutboxSplitDbContext(DbContextOptions<OutboxSplitDbContext> options) : base(options) { }
    protected OutboxSplitDbContext(DbContextOptions options) : base(options) { }
    protected override OutboxStorageLayout StorageLayout => OutboxStorageLayout.Split;
}
```

Conversion helper, `Outbox/Storage/OutboxLayoutSwitch.cs`:
```csharp
public static class OutboxLayoutSwitch
{
    /// <summary>Statement bodies only (no BEGIN/COMMIT, no migration history). BYO EF users put these in their own migration.</summary>
    public const string SingleToSplitSql = /* §3.10 */;
    public const string SplitToSingleSql = /* §3.10 */;
    /// <summary>The full script for the shipped contexts: BEGIN; body; the target set's initial history row (and removal of
    /// the other set's row), rendered by context.GetService&lt;IHistoryRepository&gt;(); COMMIT.</summary>
    public static string Script(DbContext context, OutboxStorageLayout target);
}
```

### 1.2 Internal: `OutboxLayoutSql`, same file as the enum

```csharp
/// <summary>Every statement whose text depends on the layout. Contract every instance keeps:
///  FreshRead/DueRead: $1 = limit; columns (id uuid, type_id int, retry_count int, octet_length int, content bytea), never NULL;
///    only state rows are locked, FOR NO KEY UPDATE SKIP LOCKED.
///  Complete/DeleteComplete/Retry: parameter names completed, retry_ids, retry_counts, retry_errors, retry_delays, max_retries
///    (max_retries last); one row out; 1/CASE count guard -> SQLSTATE 22012 on mismatch.
///  Insert: $1 id, $2 occurred, $3 type_id, $4 content (one batch command per message). InsertUnnest: @ids @occurred @types @contents.
///  PurgeProcessed/PurgeFailed: $1 cutoff timestamptz, $2 limit int; rows affected == rows picked.
///  Locking rule: a payload row is deleted only by a statement that first deleted or holds its state row; multi-table
///    statements touch state, then payloads.</summary>
internal sealed class OutboxLayoutSql
{
    internal required OutboxStorageLayout Layout { get; init; }
    internal required string FreshRead { get; init; }
    internal required string DueRead { get; init; }
    internal required string Complete { get; init; }
    internal required string DeleteComplete { get; init; }
    internal required string Retry { get; init; }
    internal required string DeadLetters { get; init; }
    internal required string Replay { get; init; }
    internal required string OldestPending { get; init; }
    internal required string Insert { get; init; }
    internal required string InsertUnnest { get; init; }
    internal required CopyTarget[] Copy { get; init; }          // executed in order inside the unit's transaction
    internal required string PurgeProcessed { get; init; }
    internal required string PurgeFailed { get; init; }
    internal required string[] Tables { get; init; }            // outbox-owned tables in insert order (tests, harness, TRUNCATE)

    internal const string InboxPurgeSql = /* today's DeleteInboxSql with $1/$2 */;
    internal static readonly OutboxLayoutSql Single = new() { /* today's strings moved verbatim; cleanup {0}/{1} -> $1/$2 */ };
    internal static readonly OutboxLayoutSql Split  = new() { /* §3 */ };

    internal static OutboxLayoutSql For(OutboxStorageLayout layout) => layout switch
    {
        OutboxStorageLayout.SingleTable => Single,
        OutboxStorageLayout.Split => Split,
        _ => ThrowHelper.ThrowArgumentOutOfRangeException<OutboxLayoutSql>(nameof(layout)),
    };
    internal string ReadSql(OutboxReadLane lane) => lane == OutboxReadLane.Due ? DueRead : FreshRead;

    /// <summary>Which layout an EF model maps: the main table of OutboxMessageEntity.</summary>
    internal static OutboxStorageLayout LayoutOf(IModel model) =>
        model.FindEntityType(typeof(OutboxMessageEntity))?.GetTableName() == "outbox_message_payloads"
            ? OutboxStorageLayout.Split : OutboxStorageLayout.SingleTable;
}
[Flags] internal enum CopyColumns : byte { Id = 1, OccurredOn = 2, TypeId = 4, Content = 8 }
internal readonly record struct CopyTarget(string Sql, CopyColumns Columns);
```

**Wiring, with no new allocation on the hot path:**
- **Read command.** `NpgsqlOutboxReadCommand.Bind(connection, transaction, OutboxLayoutSql sql, lane, batchSize)` does `_lanes[(int)lane] ??= new NpgsqlCommand(sql.ReadSql(lane)) {...}`. A read command belongs to one store, so `sql` is constant per instance.
- **Save command.** `NpgsqlOutboxSaveCommand(OutboxLayoutSql sql, bool deleteOnComplete)`: `_completeSql = deleteOnComplete ? sql.DeleteComplete : sql.Complete; _retrySql = sql.Retry`. The four shapes `{complete};\n{retry};\nCOMMIT` and the probe are unchanged.
- **Reader.** `ReadMessagesAsync`, the slab, `GetStream(4)`, `NpgsqlOutboxReadBatch` and its 22012 handling do not change.
- **Admin calls.** `GetDeadLettersAsync`, `ReplayAsync` and `GetOldestPendingAsync` set `CommandText = Sql.*`.
- **Writers:**
  - `NpgsqlOutboxUnitOfWork` gets `internal OutboxLayoutSql Sql { get; init; } = OutboxLayoutSql.Single;`.
  - `WriteCopyAsync(connection, OutboxLayoutSql sql, rows, content, ct)` loops over `sql.Copy`, running one `BeginBinaryImportAsync` per target. Each column is written only if `(t.Columns & CopyColumns.X) != 0`, an inline test with no allocation.
  - `NpgsqlArrayWriteBuffer(OutboxLayoutSql sql)` takes `_insertSql = sql.InsertUnnest`, and keeps `$"{_insertSql};\nCOMMIT"` built once.
  - The provider holds `_sql = OutboxLayoutSql.For(layout)` and captures it in the pool lambda.

### 1.3 Registration and selection: one choice

In `ServiceCollectionExtensions`, using the `DeleteOnCompleteMarker` pattern:
```csharp
/// <summary>Selects the table layout for the store, writer and retention that the outbox registrations build. Call before
/// or after them. On the EF path the layout comes from the DbContext model; a different value here throws at first resolve.</summary>
public static void AddOutboxStorageLayout(this IServiceCollection services, OutboxStorageLayout layout) =>
    services.TryAddSingleton(new LayoutMarker(layout));
private sealed record LayoutMarker(OutboxStorageLayout Layout);
private static OutboxStorageLayout Layout(IServiceProvider sp) => sp.GetService<LayoutMarker>()?.Layout ?? OutboxStorageLayout.SingleTable;
private static OutboxStorageLayout ModelLayout<T>(IServiceProvider sp, IDbContextFactory<T> factory) where T : DbContext
{
    using var context = factory.CreateDbContext();          // the connection is never opened
    var layout = OutboxLayoutSql.LayoutOf(context.Model);
    if (sp.GetService<LayoutMarker>() is { } m && m.Layout != layout)
        ThrowHelper.ThrowInvalidOperationException($"AddOutboxStorageLayout({m.Layout}) does not match {typeof(T).Name}'s model ({layout}).");
    return layout;
}

/// <summary>Cleanup over whatever IOutboxRetention is registered (the built-in stores implement it).</summary>
public static void AddOutboxCleanupService(this IServiceCollection services);              // new, non-generic
public static void AddOutboxCleanupService<T>(this IServiceCollection services) where T : DbContext, IOutboxDbContext
    => services.AddOutboxCleanupService();                                                  // kept as a forwarder
```

**Both registration paths:**
- `AddOutboxServices<T>`: stores get `{ DeleteOnComplete = DeletesOnComplete(sp), Layout = ModelLayout(sp, factory) }`.
- `AddNpgsqlOutboxServices` (both overloads): stores get `{ ..., Layout = Layout(sp) }`, and the provider gets `layout: Layout(sp)`.
- Both paths also add `services.TryAddSingleton<IOutboxRetention>(sp => sp.GetRequiredService<IOutboxStore>() as IOutboxRetention ?? ThrowHelper.ThrowInvalidOperationException<IOutboxRetention>("The registered IOutboxStore does not implement IOutboxRetention; register one."))`.

**Switching:**
- **Npgsql path:** `services.AddOutboxStorageLayout(OutboxStorageLayout.Split)`.
- **EF path:** use `OutboxSplitDbContext` (or derive from it), override `StorageLayout`, or call `AddOutboxEntities(Split)` in a BYO model. Store, retention and cleanup all follow the model.
- **Hand-built stores:** `new NpgsqlPooledOutboxStore(ds) { Layout = OutboxStorageLayout.Split }`.
- **A different implementation altogether** (another database, partitioned payloads): register singletons `IOutboxStore`, `IOutboxRetention` and `IOutboxUnitOfWorkProvider` *before* the library registrations. Everything uses `TryAdd` (verified at ServiceCollectionExtensions.cs:49, 94 and 97), so yours win. Then call `AddOutboxDispatcher()` and `AddOutboxCleanupService()`. Dispatch, retry, telemetry and publishers depend only on these interfaces.

**OutboxCleanupService**
- Signature: `OutboxCleanupService(IOutboxRetention retention, IOptions<OutboxOptions>, TimeProvider, ILogger<OutboxCleanupService>)`.
- `CleanupAsync` computes the three cutoffs, then `await retention.PurgeAsync(p, f, i, DeleteBatchSize, ct)`, then `LogCleanupCompleted`.
- The `BatchDeleteAsync` loop (`== batchSize`) moves into `NpgsqlOutboxStore.PurgeAsync` and runs on pooled `NpgsqlCommand`s.

## 2. Single-table layout (default, unchanged)

All current strings move verbatim into `OutboxLayoutSql.Single`:
- `FreshReadSql`, `DueReadSql`, `CompleteSql`, `DeleteCompleteSql`, `RetrySql`;
- the inline dead-letter, replay and oldest-pending SQL;
- `_insertSql` and `NpgsqlArrayWriteBuffer.InsertSql`.

Two values are new or reshaped:
- `Copy = [ new("COPY outbox.outbox_messages (id, occurred_on_utc, type_id, content) FROM STDIN (FORMAT BINARY)", Id|OccurredOn|TypeId|Content) ]`, keeping today's column order;
- `Tables = ["outbox_messages"]`.

Cleanup changes only its placeholders, from `{0}/{1}` to `$1/$2`, in today's text.

## 3. Split layout: DDL and every statement

The DDL is what EF entity splitting generates when **payloads is the main fragment** and **state is the split fragment**. EF creates the linking FK `state.id → payloads.id ON DELETE CASCADE`. `outbox_message_types` and `inbox_messages` are unchanged and shared.

### 3.1 DDL (Migrations/Split, outbox-split.sql)
```sql
CREATE TABLE outbox.outbox_message_payloads (
    id      uuid  NOT NULL,
    content bytea NOT NULL,
    CONSTRAINT "PK_outbox_message_payloads" PRIMARY KEY (id),
    CONSTRAINT "CK_outbox_message_payloads_id_not_empty" CHECK (id <> '00000000-0000-0000-0000-000000000000')
);
CREATE TABLE outbox.outbox_message_state (
    id                        uuid        NOT NULL,
    occurred_on_utc           timestamptz NOT NULL,
    processed_on_utc          timestamptz NULL,
    next_retry_at             timestamptz NULL,
    failed_permanently_on_utc timestamptz NULL,
    type_id                   integer     NOT NULL,
    retry_count               integer     NOT NULL DEFAULT 0,
    error                     text        NULL,
    CONSTRAINT "PK_outbox_message_state" PRIMARY KEY (id),
    CONSTRAINT "FK_outbox_message_state_outbox_message_payloads_id"
        FOREIGN KEY (id) REFERENCES outbox.outbox_message_payloads (id) ON DELETE CASCADE,
    CONSTRAINT "FK_outbox_message_state_outbox_message_types_type_id"
        FOREIGN KEY (type_id) REFERENCES outbox.outbox_message_types (id) ON DELETE RESTRICT
);
CREATE INDEX "IX_outbox_message_state_fresh" ON outbox.outbox_message_state (occurred_on_utc, id)
    WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL;
CREATE INDEX "IX_outbox_message_state_due" ON outbox.outbox_message_state (next_retry_at, occurred_on_utc, id)
    WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NOT NULL;
CREATE INDEX "IX_outbox_message_state_processed" ON outbox.outbox_message_state (processed_on_utc)
    WHERE processed_on_utc IS NOT NULL;
CREATE INDEX "IX_outbox_message_state_dead_letters" ON outbox.outbox_message_state (failed_permanently_on_utc, id)
    WHERE failed_permanently_on_utc IS NOT NULL;
```

**Schema notes:**
- **Indexes.** There is no `type_id` index; `OutboxModelConventions` suppresses it, as it does on the single table. Fillfactor is 100 on both tables. HOT is impossible on state anyway, because the updated columns are in the index predicates.
- **Column order.** uuid, then three 8-byte timestamps, then two ints that pack into 8 bytes, then the varlena.
- **CHECK constraint.** State has no CHECK of its own: the FK forces its id to equal a payload id, and that id is already checked.
- **No storage tuning in the schema.** It is left out so E12 compares the layouts like for like. `docs/storage-layouts.md` documents it instead:
  - `ALTER TABLE outbox.outbox_message_state SET (autovacuum_vacuum_scale_factor = 0, autovacuum_vacuum_threshold = 2000, autovacuum_vacuum_cost_delay = 0);`
  - for raw JSON or XML: `ALTER TABLE outbox.outbox_message_payloads ALTER COLUMN content SET COMPRESSION lz4;`
  - for bytes the app already compressed: `ALTER TABLE outbox.outbox_message_payloads ALTER COLUMN content SET STORAGE EXTERNAL;`

**Locks and integrity.** This replaces the comment at NpgsqlOutboxStore.cs:64-68.
- **Claim.** The claim locks only state rows (`FOR NO KEY UPDATE` inside a MATERIALIZED CTE). Payloads are immutable and read unlocked.
- **The FK's lock lands on the payload row.** A state insert's FK check takes `FOR KEY SHARE` on the *payload* row. Nothing references state, so neither the claim nor DeleteOnComplete's upgrade to `FOR UPDATE` conflicts with anything.
- **No orphans, so an inner join is enough.** The FK makes a payload-less state row impossible. Deleting a payload by hand cascades to its state row, so manual damage cannot create one either. Hence the inner join: no NULLs, no reader change, no stuck lane.
- **Lock order.** Payload rows are deleted only after their state row in the same statement (cleanup, DeleteOnComplete). Every multi-table statement goes state, then payloads, so there is no new deadlock edge.

### 3.2 Claim, fresh lane (FreshRead)
```sql
WITH c AS MATERIALIZED (
    SELECT id, type_id, retry_count FROM outbox.outbox_message_state
    WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL
    ORDER BY occurred_on_utc, id LIMIT $1
    FOR NO KEY UPDATE SKIP LOCKED)
SELECT c.id, c.type_id, c.retry_count, octet_length(p.content), p.content
FROM c JOIN outbox.outbox_message_payloads p ON p.id = c.id
```

### 3.3 Claim, due lane (DueRead)
```sql
WITH c AS MATERIALIZED (
    SELECT id, type_id, retry_count FROM outbox.outbox_message_state
    WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
      AND next_retry_at IS NOT NULL AND next_retry_at <= statement_timestamp()
    ORDER BY next_retry_at, occurred_on_utc, id LIMIT $1
    FOR NO KEY UPDATE SKIP LOCKED)
SELECT c.id, c.type_id, c.retry_count, octet_length(p.content), p.content
FROM c JOIN outbox.outbox_message_payloads p ON p.id = c.id
```
- MATERIALIZED makes the LIMIT and the lock run exactly once over the lane index.
- The join is expected to be a nested loop over `PK_outbox_message_payloads`. Even a hash join cannot widen the lock set.
- Output order after the join is not guaranteed, which the unordered contract allows.

### 3.4 Save, complete in UPDATE mode (Complete). Only the narrow state row is touched.
```sql
WITH updated AS (
    UPDATE outbox.outbox_message_state SET processed_on_utc = clock_timestamp()
    WHERE id = ANY(@completed::uuid[]) AND processed_on_utc IS NULL
    RETURNING id)
SELECT 1 / CASE WHEN count(*) = cardinality(@completed::uuid[]) THEN 1 ELSE 0 END FROM updated
```

### 3.5 Save, delete on complete (DeleteComplete)
```sql
WITH deleted AS (
    DELETE FROM outbox.outbox_message_state
    WHERE id = ANY(@completed::uuid[]) AND processed_on_utc IS NULL
    RETURNING id
), payloads AS (
    DELETE FROM outbox.outbox_message_payloads p USING deleted WHERE p.id = deleted.id)
SELECT 1 / CASE WHEN count(*) = cardinality(@completed::uuid[]) THEN 1 ELSE 0 END FROM deleted
```
- The explicit payload delete keeps the statement correct without the FK.
- With the FK, the cascade's RI trigger fires at the end of the statement and finds nothing left to delete. Its per-row cost is priced in E12 (`pg_stat_statements.track = all`).

### 3.6 Save, retry (Retry). The payload is untouched, and on exhaustion it stays for replay.
```sql
WITH updated AS (
    UPDATE outbox.outbox_message_state m
    SET retry_count = r.count + 1, error = r.error,
        next_retry_at = CASE WHEN r.count + 1 >= @max_retries THEN NULL ELSE clock_timestamp() + r.delay END,
        failed_permanently_on_utc = CASE WHEN r.count + 1 >= @max_retries THEN clock_timestamp() ELSE NULL END
    FROM unnest(@retry_ids::uuid[], @retry_counts::integer[], @retry_errors::text[], @retry_delays::interval[]) AS r(id, count, error, delay)
    WHERE m.id = r.id AND m.processed_on_utc IS NULL
    RETURNING m.id)
SELECT 1 / CASE WHEN count(*) = cardinality(@retry_ids::uuid[]) THEN 1 ELSE 0 END FROM updated
```

### 3.7 Admin
**Replay** (inside the existing `SET LOCAL synchronous_commit = on` transaction):
```sql
UPDATE outbox.outbox_message_state SET retry_count = 0, error = NULL, next_retry_at = NULL, failed_permanently_on_utc = NULL
WHERE id = $1 AND failed_permanently_on_utc IS NOT NULL AND processed_on_utc IS NULL
```
**Dead letters** (no join, because `type_id` is on state):
```sql
SELECT id, type_id, retry_count, error, failed_permanently_on_utc
FROM outbox.outbox_message_state WHERE failed_permanently_on_utc IS NOT NULL
ORDER BY failed_permanently_on_utc, id LIMIT $1
```
**Oldest pending:**
```sql
SELECT LEAST(
    (SELECT min(occurred_on_utc) FROM outbox.outbox_message_state
     WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL),
    (SELECT occurred_on_utc FROM outbox.outbox_message_state
     WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL
       AND next_retry_at IS NOT NULL AND next_retry_at <= statement_timestamp()
     ORDER BY next_retry_at, occurred_on_utc, id LIMIT 1))
```

### 3.8 Retention (`$1` = cutoff, `$2` = limit)
The outer DELETE's row count is the payload count, which equals the number of rows picked, so the `== batchSize` loop still works.

**PurgeProcessed:**
```sql
WITH picked AS MATERIALIZED (
    SELECT id FROM outbox.outbox_message_state
    WHERE processed_on_utc IS NOT NULL AND processed_on_utc < $1 LIMIT $2 FOR UPDATE SKIP LOCKED
), gone AS (
    DELETE FROM outbox.outbox_message_state m USING picked WHERE m.id = picked.id RETURNING m.id)
DELETE FROM outbox.outbox_message_payloads p USING gone WHERE p.id = gone.id
```
**PurgeFailed:** the same statement, with `failed_permanently_on_utc IS NOT NULL AND failed_permanently_on_utc < $1`.

**InboxPurgeSql (shared by both layouts):**
```sql
WITH picked AS MATERIALIZED (SELECT ctid FROM outbox.inbox_messages
    WHERE processed_on_utc < $1 LIMIT $2 FOR UPDATE SKIP LOCKED)
DELETE FROM outbox.inbox_messages i USING picked WHERE i.ctid = picked.ctid
```

There is no orphan sweep while the FK exists. If E12 rule 6 drops the FK, the follow-up adds:
```sql
DELETE FROM outbox.outbox_message_payloads WHERE id IN (
    SELECT p.id FROM outbox.outbox_message_payloads p
    WHERE NOT EXISTS (SELECT 1 FROM outbox.outbox_message_state s WHERE s.id = p.id) LIMIT $1)
```

### 3.9 Writes
Payloads go first, because the state FK checks for the payload. RI checks are AFTER triggers that fire at the end of the statement, so they see the sibling CTE's rows.

**Insert** (one batch command per message, the same 4 positional parameters; the CommitWithInsert batch shape is unchanged):
```sql
WITH p AS (INSERT INTO outbox.outbox_message_payloads (id, content) VALUES ($1, $4))
INSERT INTO outbox.outbox_message_state (id, occurred_on_utc, type_id) VALUES ($1, $2, $3)
```
**InsertUnnest** (one statement, so `{sql};\nCOMMIT` is kept):
```sql
WITH p AS (
    INSERT INTO outbox.outbox_message_payloads (id, content)
    SELECT * FROM unnest(@ids::uuid[], @contents::bytea[]))
INSERT INTO outbox.outbox_message_state (id, occurred_on_utc, type_id)
SELECT * FROM unnest(@ids::uuid[], @occurred::timestamptz[], @types::integer[])
```
**Copy** targets, in this order inside the unit's transaction. COPY with CommitWithInsert stays rejected.
```sql
COPY outbox.outbox_message_payloads (id, content) FROM STDIN (FORMAT BINARY)                     -- Id | Content
COPY outbox.outbox_message_state (id, occurred_on_utc, type_id) FROM STDIN (FORMAT BINARY)       -- Id | OccurredOn | TypeId
```
**EF.** Entity splitting makes `SaveChanges` insert the main fragment (payloads), then state, per entity, ordered by the linking FK. The interceptor, `EFCoreOutboxUnitOfWork`, `OutboxMessageEntity` and `IOutboxDbContext` do not change.

`Tables = ["outbox_message_payloads", "outbox_message_state"]`.

### 3.10 Conversion SQL (`OutboxLayoutSwitch`)
The conversion copies rows rather than using `DROP COLUMN`, which would leave payload bytes in every state tuple. It creates the indexes after the bulk load.

**SingleToSplitSql:**
```sql
LOCK TABLE outbox.outbox_messages IN ACCESS EXCLUSIVE MODE;
CREATE TABLE outbox.outbox_message_payloads (...);   -- §3.1, constraints included
CREATE TABLE outbox.outbox_message_state (...);      -- §3.1, constraints included
INSERT INTO outbox.outbox_message_payloads (id, content) SELECT id, content FROM outbox.outbox_messages;
INSERT INTO outbox.outbox_message_state (id, occurred_on_utc, processed_on_utc, next_retry_at, failed_permanently_on_utc, type_id, retry_count, error)
    SELECT id, occurred_on_utc, processed_on_utc, next_retry_at, failed_permanently_on_utc, type_id, retry_count, error FROM outbox.outbox_messages;
DROP TABLE outbox.outbox_messages;
CREATE INDEX "IX_outbox_message_state_fresh" ...;   -- the four §3.1 indexes
```

**SplitToSingleSql:**
```sql
LOCK TABLE outbox.outbox_message_state, outbox.outbox_message_payloads IN ACCESS EXCLUSIVE MODE;
CREATE TABLE outbox.outbox_messages (...);   -- outbox.sql DDL: PK, CK_outbox_messages_id_not_empty, FK type RESTRICT, column order 0-8
INSERT INTO outbox.outbox_messages (id, occurred_on_utc, processed_on_utc, next_retry_at, failed_permanently_on_utc, type_id, retry_count, error, content)
    SELECT s.id, s.occurred_on_utc, s.processed_on_utc, s.next_retry_at, s.failed_permanently_on_utc, s.type_id, s.retry_count, s.error, p.content
    FROM outbox.outbox_message_state s JOIN outbox.outbox_message_payloads p ON p.id = s.id;
DROP TABLE outbox.outbox_message_state;      -- state first: it references payloads
DROP TABLE outbox.outbox_message_payloads;
CREATE INDEX "IX_outbox_messages_fresh" ...; -- today's four IX_outbox_messages_* indexes
```

Docs mention an option: adding `WHERE processed_on_utc IS NULL` to the INSERTs drops processed history and shortens the lock window.

**Run `ANALYZE` on the new tables after the commit.**

## 4. Migrations and switching

**SingleTable (unchanged).**
- Keeps `Migrations/20261109095113_OutboxInitialSchema`, its snapshot, `DesignTimeOutboxDbContextFactory` and `outbox.sql`.
- Gate: removing `[EntityTypeConfiguration]` and adding `OnModelCreating` must give `dotnet ef migrations has-pending-model-changes --context OutboxDbContext`, reporting no changes.

**Split (generated, never hand-edited):**
- `dotnet ef migrations add OutboxSplitInitialSchema --context OutboxSplitDbContext --output-dir Migrations/Split --namespace Princz.Outbox.Migrations.Split`.
- Plus `Migrations/Split/DesignTimeOutboxSplitDbContextFactory.cs`.
- `[DbContext]` and the snapshot are per context type, so the two sets never mix.
- It creates the types and inbox tables too, so a new database needs exactly one set.
- `dotnet ef migrations script --idempotent --context OutboxSplitDbContext -o Princz.Outbox/outbox-split.sql`.

**Tests and EnsureCreated** are model-driven. A Split context creates the split schema with no SQL.

**Switching (stop-the-world; rolling deploys across layouts are unsupported):**
1. Stop every producer and dispatcher. Stragglers would block on the ACCESS EXCLUSIVE lock, then fail with 42P01.
2. Apply the conversion:
   - **Shipped contexts:** run `OutboxLayoutSwitch.Script(context, Split)`, or `Script(context, SingleTable)` to go back. It produces BEGIN, the body, the history-row insert and delete rendered by EF's `IHistoryRepository` (respecting the user's history table and schema), then COMMIT. Then run ANALYZE.
   - **BYO EF:** change the model to `AddOutboxEntities(Split)`, run `dotnet ef migrations add OutboxSplit`, keep the snapshot, and replace the bodies: `Up => migrationBuilder.Sql(OutboxLayoutSwitch.SingleToSplitSql)`, `Down => migrationBuilder.Sql(OutboxLayoutSwitch.SplitToSingleSql)`. A test pins that the constraint and index names match EF's, so the next `migrations add` is empty.
   - **Npgsql-only:** BEGIN, then `SingleToSplitSql`, then COMMIT, run as a script, or run `outbox-split.sql` on a new database.
3. Deploy with the new layout: `AddOutboxStorageLayout(Split)` on the Npgsql path, or the split context or model on the EF path.

**A mismatch fails fast.** The wrong layout's tables do not exist, so the first claim, write or purge raises 42P01. On the EF path, `ModelLayout<T>` throws at resolve on a marker/model disagreement.

## 5. Ordered file plan

Paths are relative to `C:\Users\tamas\source\repos\Outbox-alloc`.

**0. Spike (gates step 6).** On Npgsql EF 10, confirm:
- the filtered indexes land on the state fragment;
- `HasCheckConstraint` works on the main fragment;
- `HasDefaultValue` and `HasColumnOrder` work per fragment;
- the `type_id` FK (`HasOne(Type)`) lands on the state fragment;
- the linking FK name and its `ON DELETE CASCADE`;
- the inner-join query shape;
- `OutboxModelConventions` still suppresses the `type_id` index.

**1. Remove stale code (confirm with the user first).**
- Delete `integrations/Princz.Outbox.CommandPool/`.
- Delete `benchmarks/Outbox.DispatchComparison/NativePrepareStore.cs` and its arm at `Program.cs:259`.
- Remove the CommandPool `InternalsVisibleTo` from `Princz.Outbox/Global.cs`.

**2. ADD the seam types.**
- `Princz.Outbox/Outbox/Storage/OutboxStorageLayout.cs`: the enum, `OutboxLayoutSql`, `CopyTarget`, `CopyColumns`. `Single` is moved verbatim; `Split` is §3.
- `Princz.Outbox/Outbox/Storage/IOutboxRetention.cs`.

**3. CHANGE `Outbox/Storage/NpgsqlOutboxStore.cs`.**
- Delete `FreshReadSql`/`DueReadSql`.
- Add `Layout`, `Sql`, `NewSave(Sql, …)`, `read.Bind(…, Sql, …)` and `Sql.*` in the admin methods.
- Implement `IOutboxRetention.PurgeAsync` via `OpenAsync`.
- Rewrite the lock comment for both layouts.

**4. CHANGE `Outbox/Storage/NpgsqlOutboxCommands.cs`.**
- `Bind` takes `OutboxLayoutSql`; the save constructor becomes `(OutboxLayoutSql, bool)`.
- Delete `CompleteSql`, `DeleteCompleteSql` and `RetrySql`.
- No change to `NpgsqlPooledOutboxStore.cs`, `NpgsqlLaneOutboxStore.cs` or `NpgsqlOutboxReadBatch.cs`.

**5. CHANGE the writers.**
- `UnitOfWork/Npgsql/NpgsqlOutboxUnitOfWork.cs`: `Sql` init property, `Sql.Insert`, `WriteCopyAsync` over `Sql.Copy`.
- `Pooling/NpgsqlArrayWriteBuffer.cs`: constructor `(OutboxLayoutSql)`; delete the `InsertSql` const.
- `NpgsqlArrayOutboxUnitOfWork.cs`: pass-through.
- `NpgsqlOutboxUnitOfWorkProvider.cs`: trailing `layout`; the pool lambda captures `_sql`.

**6. CHANGE EF.**
- `Outbox/Database/OutboxMessageEntity.cs`: drop the attribute. `OutboxMessageConfiguration(layout)`: the SingleTable branch is today's body verbatim; the Split branch is `ToTable("outbox_message_payloads", …CK…)` plus `SplitToTable("outbox_message_state", …)`, with `IX_outbox_message_state_*` and the type FK on state.
- `ModelBuilderExtensions.cs`: the layout parameter.
- `OutboxDbContext.cs`: virtual `StorageLayout`, `OnModelCreating`, and `OutboxSplitDbContext` in the same file.

**7. CHANGE `Outbox/Cleanup/OutboxCleanupService.cs`.** Non-generic, over `IOutboxRetention`. Delete its SQL constants.

**8. CHANGE `Outbox/BackgroundService/ServiceCollectionExtensions.cs`.** `AddOutboxStorageLayout`, `LayoutMarker`, `Layout(sp)`, `ModelLayout<T>`, wired into both paths and the provider; the `IOutboxRetention` TryAdd; non-generic `AddOutboxCleanupService()`, with the generic one forwarding.

**9. ADD the migrations and conversion.**
- `Migrations/Split/*` (generated) and `Migrations/Split/DesignTimeOutboxSplitDbContextFactory.cs`.
- `Princz.Outbox/outbox-split.sql` (generated).
- `Outbox/Storage/OutboxLayoutSwitch.cs`.

**10. Tests (§6).**

**11. Harness references.**
- `benchmarks/Outbox.Tuning/Program.cs:145-152` and `TuningDatabase.cs`: `OutboxLayoutSql.For(layout)` behind a `--layout` flag.
- `Princz.Outbox.Benchmark/.../OutboxDatabaseBenchmarkBase.cs`.
- `benchmarks/Outbox.ProducerComparison/ArrayCommitPrototype.cs`: `new NpgsqlArrayWriteBuffer(OutboxLayoutSql.Single)`.
- The e1 and e9 `LibraryConst` reflection lookups: point them at the `OutboxLayoutSql.Single` properties. They fail at runtime, not compile time, if missed.
- e4, e5 and e8 keep their own SQL copies.

**12. ADD `benchmarks/Experiments/e12-split-layout/`.**
- `E12.SplitLayout.csproj`, `Program.cs`, `Arms.cs`, `Probes.cs`, `README.md`, `results/`.
- Built from e10's library-driven host and e9's payload generators.
- Extend `Shared/PgDiagnostics.cs` with:
  - per-record `pg_get_wal_stats`;
  - `pgstattuple` on `reltoastrelid`;
  - `pgstatindex` per index;
  - `pg_stat_io`, `pg_stat_slru` and `pg_buffercache` snapshots;
  - `pg_stat_activity` idle-in-transaction sampling.

**13. Docs.**
- ADD `docs/storage-layouts.md`: when to pick each layout (from E12), switching, per-table tuning, and the EF caveats (no `ExecuteUpdate`/`ExecuteDelete` on split entities; raw SQL against `outbox_messages` breaks).
- `README.md`: lines 47-51, 67-69, 78-86 and 191-192.
- `docs/monitoring.md`: per-layout queries; autovacuum tuning targets the state table.
- `docs/performance/options.md`.
- `docs/performance/release-notes.md`, breaking changes:
  - the attribute is removed, so BYO contexts must call `AddOutboxEntities`;
  - `OutboxCleanupService` is non-generic;
  - the constants moved.
- `docs/reviews/2026-11-09-postgres-tooling.md`: fix the stale `IX_outbox_messages_pending` at lines 85 and 157.

**14. After E12.** Add an E12 section to `docs/performance/experiments-2026-11-08.md` (or a dated successor) and apply §7's rule.

## 6. Test plan

### Tier 1: always runs, both layouts in one process
**Fixture.** A new `TestUtils/PostgreSql/LayoutDatabases`: one Testcontainers PostgreSQL with two databases, created by `EnsureCreatedAsync` on `TestDbContext : OutboxDbContext` and `SplitTestDbContext : OutboxSplitDbContext`. The existing `TestDataFactory` seeds types in both. `TestUtils/OutboxTestTables.cs`, derived from `OutboxLayoutSql.For(layout).Tables`, provides:
- `Truncate`: one `TRUNCATE` of all tables, which the FK requires;
- `State`, for UPDATEs, UPDATE and DELETE triggers, counts and dispatch `LOCK`;
- `FirstInsert` (payloads under Split), for INSERT triggers and the writer `LOCK TABLE`.

**Contract suites** become `abstract …(OutboxStorageLayout layout)` with sealed per-layout subclasses:
- `OutboxStoreContractTests`: Pooled, Lane and LaneFromDbContext, times 2 layouts, so 6 classes. `CreateStore` (315-331) adds `Layout = layout`.
- `OutboxDispatcherContractTests`, `OutboxDispatchContractTests`, `OutboxRowLockOwnershipTests`, `RetentionTests` (now through `IOutboxRetention` on both registration paths).
- `OutboxWriterPerformanceContractTests` and `OutboxWriteTests`: every writer mode (Compatibility batch, Array, Copy, CommitWithInsert, EF).
- `OutboxDispatchDataSourceTests`: its INSERT-or-UPDATE trigger becomes an INSERT trigger on `FirstInsert` plus an UPDATE trigger on `State`.

**New tests:**
1. **`OutboxLayoutSqlTests` (no database), for each instance:**
   - the read SQL yields the five-column contract;
   - every save string contains `1 / CASE WHEN count(*) = cardinality(` and exactly the save command's parameter names;
   - each `CopyTarget`'s flags match its column list, in order;
   - `Tables[0]` is the `Copy[0]` target.
2. **Payload never rewritten.** Under Split, insert, claim and complete, then assert `pg_stat_get_xact_tuples_updated('outbox.outbox_message_payloads'::regclass) = 0` in the saving transaction. The payload's `xmin`/`ctid` is unchanged after complete, retry, exhaustion and replay.
3. **DeleteOnComplete and purge remove both rows.** `PurgeAsync` returns counts equal to the message count, with the FK and with it dropped (`ALTER TABLE … DROP CONSTRAINT`).
4. **Dead letters and replay.** Dead letters return `type_id`; replay re-pends and the message republishes with its content.
5. **Writer atomicity, per writer mode.** An unknown `type_id` (FK violation) leaves zero rows in both tables, and the commit throws.
6. **Lock test.** While a claim holds state locks, a second session's `SELECT … FROM outbox.outbox_message_payloads … FOR KEY SHARE` and a concurrent `PurgeAsync` do not block the save, and purge skips the locked rows.
7. **Plan guard.** `EXPLAIN (FORMAT JSON)` of both split claims on a seeded table shows LockRows over an index scan of `IX_outbox_message_state_{fresh,due}` inside the CTE.
8. **Mismatch.** A `Layout = Split` store against a single-table database throws `PostgresException` 42P01 on its first `ReadBatchAsync`. `AddOutboxStorageLayout(Split)` with a SingleTable EF context throws `InvalidOperationException` at resolve.
9. **Registration (`OutboxRegistrationCompatibilityTests`):**
   - the Npgsql path with the marker gives the store, writer and retention `Layout == Split` (asserted via `Sql`);
   - `AddOutboxServices<SplitTestDbContext>` is Split with no marker;
   - `AddOutboxCleanupService()` works on the Npgsql-only path;
   - a custom `IOutboxStore`/`IOutboxRetention` registered first wins;
   - the pinned constructor at line 28 still compiles.
10. **Schema (`OutboxStorageRegressionTests`):**
    - the single-table assertions stay byte for byte;
    - the split variant checks column order, index names and predicates, the linking FK `confdeltype = 'c'`, the type FK on state, and no `type_id` index;
    - `MigrateAsync(OutboxSplitDbContext)` gives a catalog equal to EnsureCreated's;
    - `has-pending-model-changes` is false for both contexts.
11. **Conversion round trip:**
    - seed fresh, due, waiting-retry, dead and processed rows in a single-table database;
    - run `OutboxLayoutSwitch.Script(ctx, Split)`; the catalog dump equals the split migration's, every row and its content survive, the history row is present, and a Split dispatcher drains the fresh and due rows;
    - `Script(ctx, SingleTable)` restores the same state;
    - a BYO migration that calls `SingleToSplitSql` produces an empty follow-up diff.
12. **Allocation parity.** `OutboxDispatcherAllocationTests` is unchanged (in-memory). One container test per layout runs a steady-state `ReadBatchAsync`/`SaveAsync` loop and asserts that `GC.GetAllocatedBytesForCurrentThread` per batch is equal between the layouts.

### Tier 2: CI matrix
- A second `dotnet test` job sets `OUTBOX_TEST_LAYOUT=Split`.
- `TestUtils/TestLayout.Current` is read by the overrides `FirstMicroserviceDbContext`/`SecondMicroserviceDbContext.StorageLayout => TestLayout.Current`, and by the ~40 `new NpgsqlPooledOutboxStore(source)` sites (`{ Layout = TestLayout.Current }`) and the registration helpers.
- The ~80 `db.OutboxMessages` LINQ sites run unchanged under entity splitting. Payloads are never deleted early, so processed rows stay visible.
- The raw-SQL sites (TRUNCATE, state UPDATEs, counts, triggers, LOCK TABLE) switch to `OutboxTestTables.For(TestLayout.Current)`.

## 7. E12: split layout against single table

**Location.** `benchmarks/Experiments/e12-split-layout`.

**Driver.** Every arm runs through the real registration: `AddNpgsqlOutboxServices` + `AddOutboxStorageLayout(...)` + optional `AddOutboxDeleteOnComplete`, the real dispatcher (Lanes) and a fake in-process publisher with failure injection. No prototype SQL. Harness deltas are only `ALTER` or `CREATE TRIGGER` statements applied to the fresh cell.

### Environment
- **Timed runs.** `postgres:17-alpine`, pinned digest, with:
  - `shared_preload_libraries=pg_stat_statements`, `pg_stat_statements.track=all` (so RI cascade SPI statements show up), `track_io_timing=on`;
  - `checkpoint_timeout=30s` (every window crosses at least 6 checkpoints), `max_wal_size=4GB`;
  - `wal_compression=off`, `wal_level=replica`;
  - autovacuum on.
- **Fresh database per cell.** `CREATE DATABASE e12_cell TEMPLATE e12_<layout>_tpl`. The templates are built once by `MigrateAsync` on `OutboxDbContext` / `OutboxSplitDbContext`, plus the extensions `pg_walinspect`, `pg_stat_statements`, `pgstattuple` and `pg_buffercache`.
- **The same per-table autovacuum settings on each arm's churn table** (`outbox_messages` or `outbox_message_state`): `autovacuum_vacuum_scale_factor=0, autovacuum_vacuum_threshold=2000, autovacuum_vacuum_cost_delay=0`.
- **Ids.** uuidv7.
- **Recorded:** the PG version, every setting and the git commit.
- **Diagnostics image** (`Shared/pg-diagnostics`): pg_stat_monitor 2.4.0, HypoPG 1.4.5 and pg_hint_plan 1.7.2, with pg_stat_statements and pg_stat_monitor both preloaded and `track_io_timing=on`, plus `auto_explain` from contrib (`log_analyze, log_buffers, log_wal, log_min_duration=50ms`). Soak and plan work only; its numbers are never compared with timed runs.

### Arms
| Arm | Setup | Cells |
|---|---|---|
| L1-U | SingleTable, UPDATE completion plus retention | all |
| L1-UF | L1-U + `ALTER TABLE outbox.outbox_messages SET (fillfactor = 50)` (same-page WAL compression, the zero-code competitor) | all |
| L1-D | SingleTable + DeleteOnComplete | all |
| S-U | Split, UPDATE completion plus retention | all |
| S-D | Split + DeleteOnComplete | all |
| S-U-noFK | S-U + `ALTER TABLE outbox.outbox_message_state DROP CONSTRAINT "FK_outbox_message_state_outbox_message_payloads_id"` | 1 KiB, profile M |
| S-UE-noFK | S-U-noFK + a statement-level `AFTER UPDATE OF processed_on_utc ON outbox.outbox_message_state REFERENCING NEW TABLE AS n` trigger that runs `DELETE FROM outbox.outbox_message_payloads p USING n WHERE p.id = n.id AND n.processed_on_utc IS NOT NULL`. This prices eager payload deletion (retention then touches only narrow pages) without shipping it. | profile M, 64 KiB |
| L1-U-noTypeFK, S-U-noTypeFK | drop the `type_id` FK (prices the types-row FOR KEY SHARE and MultiXact cost) | 1 KiB |
| L1-T | L1-U + `ALTER TABLE outbox.outbox_messages SET (toast_tuple_target = 128); ALTER TABLE outbox.outbox_messages ALTER COLUMN content SET STORAGE EXTERNAL` | 4 KiB JSON |

Variant B (partitioned payloads) is phase 2, built only if rule 5 fires.

### Workload
- **Payloads:** 256 B, 1 KiB random, 4 KiB JSON, 16 KiB JSON, 64 KiB random, and profile M (80% 500 B, 18% 4 KB, 2% 64 KB). Optional: profile G, 256 KiB XML at 100/s.
- **Completion modes:**
  - U: the harness calls `IOutboxRetention.PurgeAsync` every 30 s with 60 s retention, so purge deletes pages older than a checkpoint, as 7-day retention does. The hosted service's minimum period is 60 s, so it is not used.
  - D: delete on complete.
- **Retries:** 0% everywhere, plus 5% and 20% injected publish failures at 1 KiB and on profile M, with `RetryIntervals = [1 s]`.
- **Writers:** Array UNNEST for the matrix. One cell each of Batch, Copy and EF at 1 KiB on L1-U and S-U, to price the two-table write paths.
- **Each cell:** 60 s warm-up, a 180 s fixed-rate window (2,000/s up to 4 KiB, 500/s at 16-64 KiB, 100/s for G), then a drain of a 50k backlog. Three repetitions, interleaved ABBA. The core matrix takes about 9 hours.
- **Soak (diagnostics image):** 60 min of profile M for L1-U, L1-D and the best split arm. Then 10 min of profile H, with a second session holding a snapshot via `BEGIN ISOLATION LEVEL REPEATABLE READ; SELECT 1; SELECT pg_sleep(600);`.

### Metrics and tools (CSV under `results/`: `runs.csv`, `wal_records.csv`, `statements.csv`, `relations.csv`, `timeseries.csv`, plus `results.md`)
| Tool | What it measures |
|---|---|
| **pg_walinspect (primary metric)** | `pg_get_wal_stats(start_lsn, end_lsn, per_record => true)` over the window, with LSNs from `pg_current_wal_lsn()`. Gives WAL bytes per message, split into Heap INSERT, UPDATE, HOT_UPDATE, DELETE and LOCK; Heap2 PRUNE, VACUUM and MULTI_INSERT; Btree; MultiXact; Transaction; and FPI bytes. Cross-checked against the `pg_stat_wal` delta. |
| pg_stat_statements (reset per cell) | Per statement: claim per lane, each save shape, the inserts, purge, the RI `DELETE FROM ONLY …` statements. Calls, rows, mean and stddev time, shared_blks hit/read/dirtied/written, wal_records, wal_fpi, wal_bytes. Total WAL minus the statement sum gives vacuum plus commit WAL. |
| `EXPLAIN (ANALYZE, BUFFERS, WAL, SETTINGS)` | One captured batch per statement per arm. The split claim must show LockRows over the lane index in the CTE, then a nested loop on `PK_outbox_message_payloads`. |
| pgstattuple, pgstatindex; pgstattuple_approx every 60 s | After the drain: heap and TOAST (`reltoastrelid`) `dead_tuple_len` and `free_percent`; index `avg_leaf_density` and `deleted_pages`. |
| pg_stat_user_tables, pg_statio_user_tables, pg_stat_io, pg_stat_progress_vacuum at 1 Hz, pg_stat_slru | `n_tup_upd` vs `n_tup_hot_upd` (expect HOT ≈ 0), autovacuum count and duration, heap/TOAST/index block I/O, checkpointer and bgwriter writes and fsyncs, MultiXact SLRU. |
| pg_buffercache every 10 s | Buffers and dirty buffers per relation, TOAST and index: the state working set against the payload working set. |
| pg_stat_activity every 5 ms | Time `idle in transaction` during publish; `age(backend_xmin)`. |
| HypoPG + pg_hint_plan (diagnostics image) | Force NestLoop vs HashJoin for the claim join; hide the payload PK; screen a merged fresh+due state index. Build any winner for real before trusting it. |
| pg_stat_monitor, 60 s buckets (soak only) | Drift of claim time and WAL per call as bloat builds; degradation under profile H. |
| auto_explain (soak only) | Plan outliers. |
| Application | Throughput, drain rate, claim p50 and p99, save/commit p99, end-to-end p99, allocated bytes per message (`GC.GetTotalAllocatedBytes(true)` delta / messages). Zero loss, checked by an id ledger; every duplicate must be explained. |

### Decision rule (fixed before running)
1. **Disqualification.** Any loss, or any duplicate that cannot be explained, disqualifies an arm.
2. **Default switch.** Split becomes the default only if S-U meets all of these against the better of L1-U and L1-UF, on profile M, in U mode, at `wal_level=replica`:
   - total WAL per message at least 25% lower, with ranges that do not overlap across the 3 repetitions;
   - drain throughput at least 0.95x;
   - claim p99 at most 1.2x;
   - end-of-run heap + TOAST + index size no larger;
   - WAL at 256 B no more than 10% worse.

   Otherwise SingleTable stays the default and Split ships as an option.
3. **Docs per size band and mode:**
   - recommend Split where it wins WAL by at least 25% with non-overlapping ranges;
   - recommend SingleTable or L1-D where Split loses or lands within ±10%;
   - say "either" in between.
4. **L1-UF.** If L1-UF lands within 10% of S-U, rerun that cell at `wal_level=logical`. If it still holds, document fillfactor as the one-table alternative.
5. **Variant B.** Build it only if, for S-D at 64 KiB or on profile G, payload heap and TOAST delete records plus payload and TOAST vacuum exceed 40% of total WAL, or the profile H soak shows payload dead tuples driving claim p99. B must then beat S-D by at least 25% WAL.
6. **Foreign keys:**
   - If S-U-noFK beats S-U by more than 10% WAL or 15% claim p99, or the linking FK shows LOCK or MultiXact growth: follow-up design to map two FK-less entities (an EF mapping change), drop the FK and add the orphan sweep (§3.8).
   - If S-UE-noFK also beats S-U-noFK by at least 15% WAL, cleanup FPIs included, with no claim regression, that follow-up ships eager payload deletion.
   - Apply the same 10% test to the `type_id` FK, on both layouts.
7. **Allocations.** Allocated bytes per message must be equal (±1%) between layouts for the same writer and connection mode. Any difference is a hot-path regression to fix before deciding.

## 8. Open risks

1. **EF entity splitting is unproven** (spike, step 0). It concerns indexes, the CHECK, column order and defaults per fragment, the type FK on the split fragment, and the linking FK name and cascade. If a fragment index is rejected, the fallback is `migrationBuilder.Sql` in the generated migration plus a post-EnsureCreated SQL step in the test fixture. That is worse but contained, and Tier-1 test 10 catches any divergence.
2. **The linking FK's cost**, which EF forces:
   - a payload PK probe plus a `FOR KEY SHARE` (heap LOCK WAL) per state insert;
   - a per-row RI trigger on every payload delete. For DeleteOnComplete that is about 100 inside the claim transaction, which lengthens lock hold time.

   Priced by S-U-noFK, decided by rule 6.
3. **Retention under Split still deletes wide payload rows.** It pays the FPIs on old payload pages, as L1 does. Split's win in U mode is completion and retry WAL plus narrow dead tuples. S-UE-noFK measures what eager deletion would add.
4. **Claim cost.** One extra PK descent and heap fetch per row (E9: about 2x buffers, +0.2-0.4 ms at p50). COPY grows to two round trips.
5. **Split + DeleteOnComplete** costs two heap deletes plus the RI trigger per message. It is expected to lose to L1-D at 0% retries, so do not recommend that pairing until E12 says otherwise.
6. **Switching is stop-the-world.** It takes ACCESS EXCLUSIVE for O(rows). Mixed-version deploys fail with 42P01, loudly. External consumers of `outbox.outbox_messages` break: CDC/Debezium, dashboards, monitoring.md queries. A compatibility view is out of scope.
7. **Model cache per context type.** A context cannot switch layout per instance, hence the second context type and the env-var Tier 2.
8. **EF limits on Split.** `ExecuteUpdate`/`ExecuteDelete` are unsupported on split entities. Document it. The library and tests do not use them.
9. **Breaking changes** (allowed; list them in the release notes):
   - the attribute is removed, so DbSet-discovery-only BYO contexts must call `AddOutboxEntities`;
   - `OutboxCleanupService<T>` becomes non-generic, with a forwarder kept;
   - cleanup now needs `IOutboxRetention`, so a custom `IOutboxStore` must register one or cleanup fails at resolve;
   - the internal constants moved.
10. **`OutboxLayoutSwitch.Script` uses EF's `IHistoryRepository` and the EF product version.** Confirm the public API surface in the spike; the fallback is the shipped migration's `ProductVersion` attribute.
11. **Benchmark validity depends on settings.** Same-page WAL compression depends on `wal_level`, and FPI volume on `checkpoint_timeout`. Both are pinned and recorded. The diagnostics image preloads pg_stat_statements and pg_stat_monitor together, so it is never used for timed numbers.
12. **Harnesses.** The reflection-based ones (e1, e9) fail at runtime, not compile time, unless step 11 updates them.

## REVISION 4 spike results (2026-11-09; answers 4.10 and decides its forks)

**Setup.**
- **Containers:** a throwaway `postgres:17-alpine` (PostgreSQL 17.11) and a throwaway `edoburu/pgbouncer` (PgBouncer 1.26.1, `pool_mode=transaction`), on their own network. Both were removed afterwards.
- **Schema:** each database started from the shipped `outbox.sql` or `outbox-split.sql` (the pre-REVISION 6 schema, so FKs and the Split fresh key `(id, retry_count)` were present), then got the 4.3 functions copied verbatim from this document, then EnableSql blocks written from 4.4 and 4.9 (one for SingleTable, one for Split).
- **Plan-check data:** two more databases (one per layout) with 16 daily partitions, 15 of them filled. Each filled partition holds 60,000 rows, 889,647 rows in total, with 256-byte bodies. Everything older than 36 h is processed; 88k rows are fresh, 2,000 are due and 500 are dead letters. VACUUM ANALYZE ran after seeding.
- **Concurrency:** one psql session drove the other connections asynchronously through `dblink`, so the timings below are exact rather than paced by the shell.
- **Clients:** Npgsql 10.0.3 drove items 1 and 9.
- **Scripts:** in the session scratchpad `rev4\` folder: `functions.sql`, `enable-*.sql`, `pre.sql`, `x40.sql`, `pc-*.sql`, `plans-*.sql` and `npg/Program.cs`. No library code changed.

**All 4.3 functions compile and work as written.**
- **EnableSql** created contiguous partitions from one Interval before now to now + Ahead: 9 partitions for 1 day × 7. Split records and state have identical bounds, and every partition carries `<name>_bounds`.
- **End to end on the 15-partition databases:**
  - `partition_guard` returned true for an expired partition, false with an unexpired dead letter, and false with pending rows.
  - DETACH CONCURRENTLY, then the prologue, then `finish_partition` returned `dropped`, in both layouts.
  - `n_tup_del` on the parent stayed 0.
- **Realignment:** changing Interval from 1 day to 6 h realigned the new partitions (`11-18 00..11-19 00, 11-19 00..11-19 06, ...`) with no 42P17.

### Decisions (the forks 4.x left to the spike)

| Fork | Decision | Evidence |
|---|---|---|
| FINALIZE form (4.5) | **Form (a): FINALIZE inside the prologue transaction.** Form (b) and its `pg_locks` pre-check are dropped | Item 2. The pre-check cannot see a waiting DETACH, because a waiting DETACH holds no lock (item 4). Observed: pre-check false while the DETACH waited |
| Prologue `LOCK TABLE` | **Keep it, but as `LOCK TABLE ONLY <parents> IN SHARE UPDATE EXCLUSIVE MODE`** | Without ONLY the lock recurses: the maintenance backend held SHARE UPDATE EXCLUSIVE on every partition, so each cycle would conflict with autovacuum and manual VACUUM on every partition. With ONLY there is one lock, on the parent |
| Type FK (4.1) | **Stays out.** REVISION 6 item 2 has since removed every FK anyway; this is the independent reason for partitioned mode | Item 5: DROP of a detached table that still has the FK takes ACCESS EXCLUSIVE on `outbox_message_types` |
| `SET LOCAL plan_cache_mode = force_custom_plan` (4.7) | **Keep.** E12 `-gen` can still remove it | Item 6: a generic plan never prunes `= ANY($1)` |
| Retry `AND m.id = ANY(...)` and Split DeleteComplete `AND r.id = ANY(...)` | **Required** | Item 6: without them even a custom plan touches every partition |
| Split claim LATERAL fallback (4.7) | **It fires. Ship the LATERAL form for FreshRead and DueRead, in both modes** | Item 7: the join form is a Hash Join over a Seq Scan of all 889,647 records rows (123 ms), against 2.8 ms for LATERAL. On a plain Split table LATERAL is no slower |
| Split fresh index in EnableSql (4.4) | **`(id)`, per REVISION 6 item 1.** The spike ran with the then-current `(id, retry_count)`; the fresh lane's plan shape (ordered Append, index scan per partition) does not depend on the extra column | REVISION 6 wins on conflicts. The schema pin compares against the REVISION 6 migration |
| Timeout handling | **Tolerate Npgsql's client timeout by type** (`NpgsqlException` with an inner `TimeoutException`), not by SqlState 57014 | Item 9 |

### Item 1: ids and `time_bound` (blocking): passes
- **Ids tested:** 20,004 instants, each as `OutboxMessageIds.New(t)` (ByteAether ULID to Guid) and as `Guid.CreateVersion7(t)`, so 40,008 ids sent as Npgsql `uuid` parameters. The instants were:
  - 2020-01-01T00:00:00.000 and 2099-12-31T23:59:59.999;
  - one ms either side of a partition bound;
  - 20,000 random instants between 2020 and 2099.
- **Checks:** `time_bound(t) <= id < time_bound(t + 1 ms)`, `outbox.message_time(id) = t`, and `id::text = Guid.ToString()`. **0 failures.**
- **Routing:** for both id kinds, ids at `2026-11-09T23:59:59.999Z` landed in `outbox_messages_p20261109000000`, and ids at `2026-11-10T00:00:00.000Z` in `_p20261110000000`.
- `outbox.time_bound` is REVISION 6's `outbox.id_upper_bound` except in rounding. `time_bound` floors a sub-millisecond instant; "the smallest uuid whose time prefix is >= the cutoff" needs the ceiling. Both are correct for their use, because partition bounds are whole-step instants. Ship one function with the ceiling, or keep both, documenting the rounding difference.

### Item 2: FINALIZE in a transaction block: accepted
- **Accepted:** `BEGIN; SET LOCAL lock_timeout='2s'; ALTER TABLE ... DETACH PARTITION ... FINALIZE; COMMIT;` succeeds.
- **Locks held inside the transaction:** **ShareUpdateExclusiveLock** on the parent, **AccessExclusiveLock** on the partition (and on its PK index). The 4.5 lock-table row is right.
- **No constraint is added.** After a cancelled-then-finalized DETACH CONCURRENTLY, and after a completed one, the standalone table has exactly `CK_..._id_not_empty`, `CK_..._traceparent` and `<name>_bounds`.
- **New fact: FINALIZE waits for every older snapshot in the database** (`WaitForOlderSnapshots`), not only for transactions using the parent, and it holds the locks above while it waits.
  - A REPEATABLE READ transaction that had read only `outbox.inbox_messages` made the in-transaction FINALIZE fail with **55P03 after 2.0 s**.
  - In autocommit, the same FINALIZE waited 3.24 s, until that transaction ended.
  - Under form (a), `lock_timeout` bounds the wait. A FINALIZE that keeps meeting a long transaction is retried every cycle (document it with risk 6).
  - This is why (a) is preferred: (b) would hold SHARE UPDATE EXCLUSIVE on the parent for up to DetachTimeout.

### Item 3: READ COMMITTED invisibility: confirmed, so risk 3 is real
1. Connection A claimed row X in `_p20261115` (FOR NO KEY UPDATE).
2. Connection B started DETACH CONCURRENTLY of that partition, and its transaction 1 committed.
3. A's next statement saw `count(*) WHERE id = X` = **0**, and the Complete statement raised **22012** (`division by zero`, `int4div`).
4. B finished 1.16 s later, when A rolled back. The partition, still holding X, was standalone.

The 4.6 re-guard path is therefore needed exactly as designed.

### Item 4: SqlStates, and the deadlock
| Situation | Result |
|---|---|
| DETACH CONCURRENTLY on a parent that already has a pending partition (any of its partitions, including the same one) | **55000** at once: `partition "..." already pending detach in partitioned table`, with a HINT to FINALIZE. It does not wait |
| DETACH CONCURRENTLY or FINALIZE of a standalone table | **42P01** `relation ... is not a partition of relation ...` |
| FINALIZE of an attached partition that is not pending | **55000** `cannot complete detaching partition ...`, DETAIL `There's no pending concurrent detach` |
| A waiting DETACH CONCURRENTLY whose partition another backend finalized | **42P01** when it wakes |
| FINALIZE in the prologue transaction while an older snapshot or a lock holder exists | **55P03** after `lock_timeout` |
| FINALIZE against a REPEATABLE READ reader whose snapshot predates the pending mark | **40P01** for the FINALIZE (details below the table) |
| DETACH CONCURRENTLY inside BEGIN | 25001 `cannot run inside a transaction block`. A programming error, not tolerated |
| DETACH CONCURRENTLY inside an NpgsqlBatch | 25001 `cannot be executed within a pipeline`. A programming error, not tolerated |
| Server `statement_timeout` or `pg_cancel_backend` during the wait | 57014. The partition is left pending |

The 40P01 case: FINALIZE holds ACCESS EXCLUSIVE on the partition and waits for the reader's snapshot. The reader, which still sees the partition, then requests ACCESS SHARE on it. The deadlock detector cancels the FINALIZE; the reader proceeds and the partition stays pending.

**The critique's deadlock does not reproduce on PostgreSQL 17.**
- **Why:** while DETACH CONCURRENTLY waits between its two transactions it holds **no relation lock at all**. `pg_locks` for that backend shows only its own virtualxid and the `ShareLock` it waits for on the blocker's virtualxid, and its `backend_xmin` is NULL.
- **What was observed:**
  - "LIKE's ACCESS SHARE, then ATTACH" against a waiting DETACH completed, with and without the prologue: `create_partitions` returned 1 after the scripted 1.5 s, and the DETACH finished when the blocker committed.
  - An ATTACH of a new partition succeeds while another partition of the same parent is pending.
  - Concurrent detaches on one parent are serialised by the pending flag (55000), not by a lock.
- **Consequences for the plan:**
  - The 4.5 rationale for the prologue and the first row of the critique table must be rewritten. The prologue still earns its place: DETACH's transactions 1 and 2 and FINALIZE all take SHARE UPDATE EXCLUSIVE on the parent, so the prologue serialises maintenance against them and turns those waits into a 2 s 55P03 skip.
  - The 4.5 lock-table row for DETACH CONCURRENTLY becomes:
    - transaction 1: SHARE UPDATE EXCLUSIVE on the parent and on the partition;
    - the wait: no relation lock;
    - transaction 2: SHARE UPDATE EXCLUSIVE on the parent, ACCESS EXCLUSIVE on the partition.
  - The tolerated codes stay 55P03, 55000, 42P01 and 40P01, plus the client timeout (item 9). 57014 stays tolerated for server-side cancels.

### Item 5: the type FK stays out
With the FK on a partitioned parent:
- **ATTACH** took `AccessShareLock`, `RowShareLock` and **`ShareRowExclusiveLock`** on `outbox_message_types`. The last one blocks type registration.
- **The detached partition** keeps its own copy of the FK.
- **`DROP TABLE` of that partition** took **`AccessExclusiveLock`** on `outbox_message_types`. That lock queues behind every producer's RI check (`FOR KEY SHARE`) and then blocks all of them.

Decision 4.1 and risk 7 stand, and REVISION 6 item 2 makes them moot.

### Item 6: `= ANY($1)` with generic and custom plans
Setup: 10 partitions, 10 ids all in one partition, measured on the 7th execution with `pg_locks` inside the save transaction.

| Statement | `force_generic_plan` | `auto` (what PostgreSQL picked) | `force_custom_plan` |
|---|---|---|---|
| SingleTable Complete | 10 partitions + 9 indexes, 4 locks off the fast path | custom (7 of 7): 1 partition + 5 indexes | 1 + 5 |
| SingleTable DeleteComplete | 10 + 9 | custom: 1 + 5 | 1 + 5 |
| SingleTable Retry (today) | 10 + 0 | **generic** (2 of 7): 10 partitions | **10 + 50 indexes, 50 off the fast path** |
| SingleTable Retry + `m.id = ANY` | 10 + 9 | custom: 1 + 5 | 1 + 5 |
| Split Complete | 9 + 9 | custom: 1 + 5 | 1 + 5 |
| Split DeleteComplete (today) | 18 + 9 | custom: 10 + 14, 16 off the fast path | 10 + 14 |
| Split DeleteComplete + `r.id = ANY` | 18 + 18 | custom: 2 + 6 | 2 + 6 |
| Split Retry + `m.id = ANY` | 9 + 9 | custom: 1 + 5 | 1 + 5 |

- **Generic plan:** EXPLAIN of the generic Complete lists `Update on` all 10 partitions, each with `Index Cond: (id = ANY ($1))`, and no "Subplans Removed".
- **Custom plan:** it lists one partition, with the array as a constant.
- **Conclusion:** the 4.7 additions prune, and the SET is what guarantees custom plans. `auto` happened to choose custom for the qualified statements here, because the generic estimate is about N times the custom one. But that is a cost decision: it already went generic for the unqualified Retry, and it is not guaranteed for batches that span partitions.
- **REVISION 6 DeleteState:** its Complete (`DELETE ... state WHERE id = ANY(...)`) has the same shape as the Split Complete row, so it needs the same SET and no extra qual.

### Item 7: Split claim at limit 1000 over 15 records partitions: the fallback fires
| Claim | Plan | Time |
|---|---|---|
| Split FreshRead (JOIN), LIMIT 1000, custom and generic | **Hash Join**: an `Append` of 16 `Seq Scan on outbox_message_records_p*` (889,647 rows, 35,586 buffers read), hashed against the 1,000-row CTE | 123 ms |
| Split FreshRead (JOIN), LIMIT 100 and LIMIT 10 | Nested Loop, but over an Append of all 16 records PK scans | not timed |
| Split FreshRead, **LATERAL ... LIMIT 1**, LIMIT 1000, custom / generic | Nested Loop. The records `Append` prunes at run time: only `outbox_message_records_p20261108000000_pkey` executed (`loops=1000`, 3 buffers per probe); the other 15 show `never executed` | **2.8 ms / 3.7 ms** |
| The same, LIMIT 1 | Same shape | 1.4 ms |
| Plain (unpartitioned) Split, 900k rows, LIMIT 1000: JOIN vs LATERAL | Nested Loop in both | 1.4 ms vs 1.1 ms |
| SingleTable fresh, generic, LIMIT 1000 and LIMIT 1 | `Limit -> LockRows -> Append`, ordered oldest first, with later partitions `never executed`. No Merge Append | 1.1 ms / 0.3 ms |
| SingleTable due, generic, LIMIT 1000 | `Merge Append` over the 16 due indexes | 1.7 ms |

So the last row of the 4.7 table becomes a real change, for both lanes and both modes:
```sql
FROM c CROSS JOIN LATERAL (
    SELECT r.type_id, r.content, r.content_format, r.content_encoding, r.traceparent, r.correlation_id
    FROM outbox.outbox_message_records r WHERE r.id = c.id LIMIT 1) r
```
The plan-guard test pins "Nested Loop, with the other records subplans never executed" at limit 1000. REVISION 6 removes the state-to-records FK, so the inner-join semantics the LATERAL form keeps (a state row without a record is dropped from the claim) are now guaranteed only by the writers, as REVISION 6 item 2 says.

**Lock fan-out** (one claim transaction, 16 partitions):

| Claim | Relation locks | Of which | Off the fast path |
|---|---|---|---|
| SingleTable, generic plan | 33 | the parent, 16 partitions, 16 fresh indexes | 17 |
| SingleTable, custom plan | 102 | 17 tables, 85 indexes (planning opens every index) | 86 |
| Split LATERAL, custom plan | 136 | 34 tables, 102 indexes | 120 |

The (1 + 5) × partitions estimate in 4.7 is right for custom plans. Prepared (generic) claims lock about a third of that. E12's LockManager probe should record which kind of plan the dispatcher actually runs. REVISION 6 drops the processed index, so custom-plan counts fall by one index per partition.

### Item 8: the bounds CHECK: confirmed
- **ATTACH is scanless.** For a new partition (`create_partitions`) and for a re-ATTACH of a detached table (`attach_standalone`), the server logs `DEBUG: partition constraint for table "outbox_messages_p20261118000000" is implied by existing constraints`. The control, the same LIKE table without the CHECK, logs `DEBUG: verifying table "ctl"`.
- **DETACH CONCURRENTLY** (cancelled or completed) and FINALIZE add no second constraint (item 2).
- **A note for the 4.4 name pin:** ATTACH clones indexes under generated, truncated names, for example `outbox_messages_p2026111800000_failed_permanently_on_utc_id_idx` (63 bytes). Pin only the parent PK and index names.

### Item 9: Npgsql and PgBouncer: works
| Path | Result |
|---|---|
| Direct: one unprepared `NpgsqlCommand`, autocommit | Detached in 14 ms |
| PgBouncer transaction mode, same command | Detached in 13 ms |
| Direct and through PgBouncer, with a blocker holding the parent and `CommandTimeout = 2` | Detailed below |
| `NpgsqlBatch` (`SELECT 1; DETACH ... CONCURRENTLY`) | 25001 `cannot be executed within a pipeline` |
| Prepared command (`PrepareAsync`) | Works: a single Parse/Bind/Execute/Sync is not a transaction block. Keep it unprepared anyway |

The timeout case, the same on both paths:
- After 2.03 s the command fails with **`NpgsqlException` "Exception while reading from stream", inner `TimeoutException`**. It is not a `PostgresException` and carries no SqlState.
- Npgsql's cancel reached the server through PgBouncer too.
- The partition is left pending.
- The same connection then ran `SELECT 1`, so it stays usable.

### Not covered by this spike (raised by REVISION 6, which arrived during it)
- **`partition_guard` without the processed index.** Its third EXISTS (`processed_on_utc >= $1`) used `IX_*_processed`. Without that index it scans the candidate partition, once per candidate per cycle. Candidates are old, mostly processed partitions, so the guard reads the whole heap of each one. Either accept that cost or bound it with an id range, and price it in E12.
- **REVISION 6 storage parameters per partition.** `LIKE ... INCLUDING STORAGE` copies column storage, not reloptions, so `create_partitions` must set them on each new partition explicitly. Whether a partitioned parent accepts the autovacuum reloptions at all was not tested.
- **REVISION 6 DeleteState in partitioned mode.** The guard, "no pending or dead-letter rows in the state partition", maps to the first, second and fourth EXISTS of `partition_guard`, plus "the state partition has no row at all except dead letters". It was not exercised.

### Plan text to change before implementation (the deviations this spike forces)
1. **4.5 prologue:** use `LOCK TABLE ONLY` and replace the rationale with item 4's. Rewrite the critique table's deadlock row: "not reproducible on PG17, because a waiting DETACH CONCURRENTLY holds no lock; the real 40P01 is FINALIZE against a REPEATABLE READ reader, which is tolerated".
2. **4.5 FINALIZE:** form (a) only; delete form (b) and its pre-check. Note that FINALIZE waits for all older snapshots, bounded by `lock_timeout`.
3. **4.5 DETACH:**
   - "At most one pending per parent" is enforced by an immediate 55000, so concurrent DETACHes on one parent never queue.
   - Tolerate the client timeout by exception type.
4. **4.7:** the Split claims become the LATERAL form, in both modes. The SET LOCAL, the Retry qual and the Split DeleteComplete qual stay.
5. **4.3:** reconcile `time_bound` with REVISION 6's `id_upper_bound`. They differ only in how they round a sub-millisecond instant (item 1).
6. **4.4:** pin parent names only. The Split fresh index is `(id)` (REVISION 6).
7. **4.11:**
   - The deadlock regression test becomes "a FINALIZE racing an old REPEATABLE READ reader gets 40P01 or 55P03, and the next cycle finalizes".
   - The "FINALIZE while another backend's DETACH is in progress" test expects 55P03 (form a). The waiting DETACH then either completes or ends with 42P01.