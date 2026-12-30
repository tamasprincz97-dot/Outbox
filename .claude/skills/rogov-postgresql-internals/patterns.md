# Patterns: PostgreSQL 14 Internals

Techniques the book describes or demonstrates. Each names its chapter.

## Queue claim with SKIP LOCKED
**When to use**: several workers take rows from one table.
**How**: `SELECT ... ORDER BY id LIMIT n FOR UPDATE SKIP LOCKED`, process, commit.
**Trade-offs**: skipped rows wait for a later round; claiming writes `xmax` to the heap page. (Ch 13)

## Batched updates with SKIP LOCKED
**When to use**: a mass update that must not bloat the table.
**How**: update `LIMIT n` rows selected `FOR UPDATE SKIP LOCKED`, commit each batch, let vacuum run between batches.
**Trade-offs**: more transactions; restartable. (Ch 8)

## HOT-friendly table
**When to use**: frequent updates of columns that no index contains.
**How**: keep the updated columns out of every index and set `fillfactor` below 100.
**Trade-offs**: a larger table; one indexed-column update defeats it. (Ch 5)

## Per-table autovacuum tuning
**When to use**: large or high-churn tables.
**How**: set `autovacuum_vacuum_scale_factor`, `autovacuum_vacuum_threshold` and the cost limit as storage parameters of the table.
**Trade-offs**: vacuum runs more often. (Ch 6)

## Autovacuum monitoring views
**When to use**: checking whether autovacuum keeps up.
**How**: build `need_vacuum` and `need_analyze` views over `pg_stat_all_tables` and the table's reloptions; set `log_autovacuum_min_duration = 0`.
**Trade-offs**: log volume. (Ch 6)

## Freeze at load
**When to use**: static or append-once data.
**How**: `COPY ... WITH FREEZE` in the transaction that created or truncated the table.
**Trade-offs**: breaks isolation for older Repeatable Read snapshots; does not apply to TOAST. (Ch 7)

## WAL volume probe
**When to use**: before deciding checkpoint or compression settings.
**How**: `CHECKPOINT`; note `pg_current_wal_insert_lsn()`; run a fixed workload; subtract the two LSNs; run `pg_waldump --stats` between them to split records from full page images.
**Trade-offs**: starting right after a checkpoint shows the worst-case share of full page images. (Ch 10, 11)

## Checkpoint sizing from the WAL rate
**When to use**: tuning checkpoints.
**How**: measure WAL per `checkpoint_timeout`; set `max_wal_size` to about that × (1 + `checkpoint_completion_target`); confirm with `checkpoints_timed` against `checkpoints_req` and `log_checkpoints`.
**Trade-offs**: longer intervals mean longer recovery. (Ch 10)

## Per-transaction asynchronous commit
**When to use**: non-critical transactions in a mixed workload.
**How**: set `synchronous_commit = off` for those transactions only; the parameter can be set per transaction.
**Trade-offs**: a crash can lose their last commits (about 3 × `wal_writer_delay`); consistency is kept. (Ch 11)

## Bounded DDL wait
**When to use**: schema changes on busy tables.
**How**: `SET lock_timeout`, run the DDL, retry on failure.
**Trade-offs**: may take several attempts. (Ch 12, 13)

## Ordered locking
**When to use**: several rows modified in one transaction.
**How**: lock rows in ascending key order in every code path.
**Trade-offs**: needs explicit ordering everywhere. (Ch 13)

## Single-statement decision
**When to use**: check-then-act logic at Read Committed.
**How**: a CTE with a data-modifying statement, `INSERT ... ON CONFLICT`, or a constraint.
**Trade-offs**: no retries needed; complex logic is harder to express. (Ch 2)

## Retry on serialization failure
**When to use**: writers at Repeatable Read or Serializable.
**How**: catch "could not serialize access" and rerun the whole transaction.
**Trade-offs**: wasted work; false positives at Serializable. (Ch 2)

## Wait event sampling
**When to use**: time is lost to lightweight locks or I/O that `pg_locks` does not show.
**How**: sample `pg_stat_activity.wait_event` with pg_wait_sampling over a long enough period.
**Trade-offs**: waits shorter than the sampling interval are rarely caught. (Ch 15)

## Hand-recomputed estimate
**When to use**: a row estimate is far from the actual count.
**How**: rebuild it from `reltuples`, `null_frac`, the MCV list and the histogram, and compare with `count(*)`.
**Trade-offs**: manual effort. (Ch 17)

## Extended statistics
**When to use**: correlated filters or multi-column GROUP BY.
**How**: `CREATE STATISTICS s (dependencies | ndistinct | mcv) ON a, b FROM t; ANALYZE t;`
**Trade-offs**: more ANALYZE work; created by hand. (Ch 17)

## Partial index
**When to use**: queries touch a subset of rows, such as pending ones.
**How**: `CREATE INDEX ... WHERE <immutable predicate>`.
**Trade-offs**: serves only queries that imply the predicate; smaller, and maintained only for matching rows. (Ch 19)

## Covering unique index
**When to use**: lookups by a unique key that also read a few other columns.
**How**: `CREATE UNIQUE INDEX ... (key) INCLUDE (cols)`.
**Trade-offs**: larger index; helps only while pages are all-visible; INCLUDE disables B-tree deduplication. (Ch 20, 25)

## Reading spills in EXPLAIN
**When to use**: a suspected memory shortfall.
**How**: `EXPLAIN (analyze, buffers)` and look for Hash `Batches`, HashAggregate `Disk Usage`, Sort `external merge`, Bitmap `lossy`, and `temp read/written`.
**Trade-offs**: timing adds overhead; `timing off` reduces it. (Ch 20, 22, 23)

## BRIN on an append-only time column
**When to use**: very large insert-only tables or read-only partitions.
**How**: `USING brin (ts)` with a tuned `pages_per_range`; minmax-multi for outliers.
**Trade-offs**: tiny index and lossy scans; updates and deletes ruin it. (Ch 29)
