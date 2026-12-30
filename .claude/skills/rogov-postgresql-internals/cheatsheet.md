# Cheatsheet: PostgreSQL 14 Internals

Decision rules and defaults from the book. Chapter numbers point to the reasoning.

## When you see this, do that

| Symptom or situation | Action | Why | Ch |
|---|---|---|---|
| VACUUM VERBOSE reports dead rows that "cannot be removed yet" | Find the oldest `backend_xmin` in `pg_stat_activity` and end that session | The horizon blocks cleanup for the whole database | 4, 6 |
| `index_vacuum_count` above 1 in `pg_stat_progress_vacuum` | Raise `maintenance_work_mem` or `autovacuum_work_mem`, or vacuum more often | Each fill of the tid array costs a full scan of every index | 6 |
| Autovacuum falls behind | Raise `autovacuum_vacuum_cost_limit` together with `autovacuum_max_workers` | The cost limit is shared by all workers | 6 |
| Large table accumulates dead tuples | Lower `autovacuum_vacuum_scale_factor` for that table | 20 % of a large table is a lot of dead tuples | 6 |
| Frequent updates of columns that are in no index | Lower `fillfactor` | HOT needs room in the same page | 5 |
| A frequently updated column is indexed | Remove it from indexes if you can | Every update then writes to all indexes | 5 |
| `age(relfrozenxid)` approaches 200 million | Expect a forced aggressive autovacuum | `autovacuum_freeze_max_age` | 7 |
| Live table is bloated | Use pg_repack, not `VACUUM FULL` | `VACUUM FULL` blocks reads and writes for its whole run | 8 |
| `buffers_backend` close to `buffers_checkpoint + buffers_clean` | Tune the background writer | Backends are writing their own dirty victims | 10 |
| `checkpoints_req` high against `checkpoints_timed` | Raise `max_wal_size` from the measured WAL rate | Checkpoints fire on size, not on time | 10 |
| Full page images dominate `pg_waldump --stats` | Enable `wal_compression` or space checkpoints out | The first change to a page after a checkpoint logs the page | 11 |
| Some transactions can afford to lose their last commits | `SET synchronous_commit = off` for those only | The setting is per transaction | 11 |
| DDL on a busy table | Set `lock_timeout` and retry | A waiting strong lock blocks every later query | 12, 13 |
| Several rows modified in one transaction | Lock them in a consistent order | Rows are locked one by one in plan order | 13 |
| Parallel workers take work from one table | `SELECT ... FOR UPDATE SKIP LOCKED` | Locked rows are skipped, not waited for | 13 |
| Must fail instead of wait | `SELECT ... FOR UPDATE NOWAIT` first | UPDATE and DELETE have no NOWAIT | 13 |
| Row estimate far from actual | Recompute it by hand from `pg_class` and `pg_stats` | Shows which statistic misleads | 17 |
| Filters on correlated columns | `CREATE STATISTICS` with `dependencies` or `mcv` | AND predicates are multiplied as independent | 17 |
| Prepared statement with skewed parameters plans badly | `plan_cache_mode = force_custom_plan` | The generic plan ignores parameter values | 16 |
| Index-only scan shows many `Heap Fetches` | Vacuum the table | The visibility map is stale | 20 |
| `Heap Blocks: lossy` in a bitmap scan | Raise `work_mem` | Lossy pages are rechecked in full | 20 |
| Hash node shows `Batches` above 1 | Raise `work_mem` or `hash_mem_multiplier`, or select fewer columns | Extra batches go through temporary files | 22 |
| `Sort Method: external merge` | More `work_mem`, or take the order from an index | External merge writes and reads all data per pass | 23 |

## Choosing between options

| Choice | Pick the first when | Pick the second when | Ch |
|---|---|---|---|
| Index scan or bitmap scan | Few rows, or high correlation | Medium selectivity with low correlation | 20 |
| Nested loop or hash join | Small outer set, indexed inner side, or first row needed fast | Large sets joined by equality | 21, 22 |
| Hash join or merge join | Input is unsorted | Input is already sorted, or sorted output is needed | 23 |
| B-tree or BRIN | Anything needing uniqueness, order or updates | Huge append-only table with correlation near ±1 | 25, 29 |
| Read Committed or Repeatable Read | Logic fits in single statements | Multi-query read-only reports; writers must retry | 2 |

## Defaults worth knowing (PostgreSQL 14)

| Parameter | Default | Ch |
|---|---|---|
| `fillfactor` (heap) | 100 | 5 |
| `autovacuum_vacuum_threshold`, `_scale_factor` | 50, 0.2 | 6 |
| `autovacuum_vacuum_insert_threshold`, `_scale_factor` | 1000, 0.2 | 6 |
| `autovacuum_naptime`, `autovacuum_max_workers` | 1min, 3 | 6 |
| `autovacuum_vacuum_cost_delay`, `vacuum_cost_limit` | 2ms, 200 | 6 |
| `maintenance_work_mem` | 64MB | 6 |
| `vacuum_freeze_min_age`, `vacuum_freeze_table_age` | 50 million, 150 million | 7 |
| `autovacuum_freeze_max_age`, `vacuum_failsafe_age` | 200 million, 1.6 billion | 7 |
| `shared_buffers`, `wal_buffers` | 128MB, 1/32 of the cache | 9, 10 |
| `checkpoint_timeout`, `checkpoint_completion_target` | 5min, 0.9 | 10 |
| `max_wal_size`, `min_wal_size` | 1GB, 80MB | 10 |
| `wal_writer_delay`, `commit_delay` | 200ms, 0 | 11 |
| `deadlock_timeout` | 1s | 13 |
| `max_locks_per_transaction` | 64 | 12 |
| `work_mem`, `hash_mem_multiplier` | 4MB, 1.0 | 16, 22 |
| `default_statistics_target` | 100 | 17 |
| `seq_page_cost`, `random_page_cost` | 1, 4 | 18 |
| `max_parallel_workers_per_gather` | 2 | 18 |
| `gin_pending_list_limit` | 4MB | 28 |
| `pages_per_range` (BRIN) | 128 | 29 |

## Never

- Never set `fsync = off` or `full_page_writes = off`: a crash can corrupt the cluster (Ch 11).
- Never set `checkpoint_completion_target = 1`: the next checkpoint can be due before the last one ends (Ch 10).
- Never mix Serializable with other levels for interrelated transactions: it then behaves as Repeatable Read (Ch 2).
