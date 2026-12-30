# Chapter 6: Vacuum and Autovacuum
*PostgreSQL 14 Internals, pages 102–122*

## Core Idea
Routine vacuum removes outdated heap tuples and all index entries that point to them, across the whole table, without blocking reads or writes; autovacuum starts it per table from dead-tuple, insert and modification counters. How much it can remove is bounded by the database horizon, and how fast it runs is bounded by memory for the tid array and by cost-based throttling.

## Mechanisms

### Routine vacuum (VACUUM)
- Processes the whole table plus every index, unlike pruning. Runs concurrently with reads and writes; only commands such as `CREATE INDEX` and `ALTER TABLE` cannot run at the same time.
- Skips pages tracked in the visibility map (they contain only current tuples).
- After cleaning, adds pages whose remaining tuples are all beyond the horizon to the visibility map, sets the page header all-visible flag, and updates the free space map.
- Removed tuples' pointers become `unused` (not `dead` as with pruning), because no index entries reference them anymore; unused pointers are reused by new versions.

### Database horizon and vacuum
- Vacuum removes only tuples beyond the database horizon. An unfinished transaction (almost any, except a virtual one at Read Committed) holds the horizon, and dead versions newer than it stay.
- `VACUUM VERBOSE` reports this as "N dead row versions cannot be removed yet, oldest xmin: X". The holder is visible as `pg_stat_activity.backend_xmin`.
- Once the holder ends, the next vacuum removes the versions.

### Vacuum phases (`heap_vacuum_rel`)
1. **Heap scan** (`lazy_scan_heap`). Skip visibility-map pages. Record the ID of every tuple beyond the horizon in the **tid array**. The tuples stay because indexes may reference them. The array lives in the process's local memory, sized by `maintenance_work_mem`, allocated all at once but never more than the worst case for the table. Each tid takes 6 bytes.
2. **Index vacuuming** (`lazy_vacuum_all_indexes`). Starts when the heap scan ends or the tid array is full. Each index is scanned **in full** to find entries referencing tids in the array (there is no fast lookup from tid to index entry), and those entries are removed. Indexes larger than `min_parallel_index_scan_size` can be vacuumed by parallel background workers (v. 13), one worker per index unless `PARALLEL N` is given; one index is never split across workers. This phase updates the FSM and collects vacuum statistics. It is skipped when the table has no dead tuples (insert-only); then indexes are scanned once at the end in a separate **index cleanup** phase.
3. **Heap vacuuming** (`lazy_vacuum_heap`). Scan the heap again, remove the tuples in the tid array, free their pointers. Update FSM and visibility map. If the heap scan stopped early because memory was full, clear the array and resume the heap scan where it stopped: every extra round repeats a full scan of every index.
4. **Heap truncation** (`lazy_truncate_heap`). If empty pages accumulate at the end of the file, cut them off and return the space to the OS. Needs a short exclusive lock; lock attempts give up after five seconds. Done only if the empty tail is at least 1/16 of the table or reaches 1,000 pages (hardcoded). Disable with the `vacuum_truncate` / `toast.vacuum_truncate` storage parameters (v. 12).

Between phases 2 and 3 indexes hold no references to dead tuples while the tuples are still in the heap; this is safe because sequential scans filter them by visibility.

### Analysis
- `ANALYZE` collects planner statistics: `pg_class.reltuples`, `pg_class.relpages`, column distributions. `VACUUM ANALYZE` runs the two sequentially, so it saves nothing.
- `reltuples = -1` (v. 14) means "never analyzed", distinct from an analyzed empty table; formulas treat it as 0.

### Autovacuum mechanism
- With `autovacuum = on` and `track_counts = on` (both required), the **autovacuum launcher** keeps a list of active databases.
- Every `autovacuum_naptime` it starts a worker per active database (spawned by postmaster), capped by `autovacuum_max_workers`. Autovacuum workers do not use `max_worker_processes` slots.
- A worker builds two lists: tables, materialized views and TOAST tables to vacuum; tables and materialized views to analyze (TOAST is never analyzed). It processes them one by one and exits.
- If a worker does not finish within `autovacuum_naptime`, the launcher starts another worker in the same database; it builds its own lists. Parallelism is across tables only, never within one table.
- Differences from manual VACUUM: memory per worker comes from `autovacuum_work_mem` (−1 falls back to `maintenance_work_mem`, and every worker allocates it at once); parallel index vacuuming is not used.
- Per-table switch: storage parameters `autovacuum_enabled`, `toast.autovacuum_enabled`.

### Trigger formulas
Vacuum on dead tuples:
```
pg_stat_all_tables.n_dead_tup >
    autovacuum_vacuum_threshold + autovacuum_vacuum_scale_factor × pg_class.reltuples
```
Vacuum on inserts (v. 13), for freezing and visibility-map maintenance of insert-only tables:
```
pg_stat_all_tables.n_ins_since_vacuum >
    autovacuum_vacuum_insert_threshold + autovacuum_vacuum_insert_scale_factor × pg_class.reltuples
```
Analyze:
```
pg_stat_all_tables.n_mod_since_analyze >
    autovacuum_analyze_threshold + autovacuum_analyze_scale_factor × pg_class.reltuples
```
The scale factor dominates for large tables, and large tables cause most problems; the 20 % default for vacuum "seems too big and may have to be significantly reduced". Set sane global values, then override per table with storage parameters of the same names (vacuum and insert parameters also have `toast.` variants; analyze parameters do not).

### Throttling
- **VACUUM**: after `vacuum_cost_limit` units of work, sleep `vacuum_cost_delay`. Default delay 0, so manual vacuum never sleeps. Page cost: `vacuum_cost_page_hit` 1 (in buffer cache), `vacuum_cost_page_miss` 2, plus `vacuum_cost_page_dirty` 20 if vacuum dirties a clean page. With limit 200, one cycle covers 200 cached clean pages at best and 9 pages read from disk and dirtied at worst.
- **Autovacuum** (`autovac_balance_cost`): `autovacuum_vacuum_cost_limit` (−1 = use `vacuum_cost_limit`) and `autovacuum_vacuum_cost_delay` (2ms; was 20 ms before v. 12, which performed poorly on modern hardware). The limit is **shared among all workers**, so total impact stays about the same regardless of worker count. To speed autovacuum up, raise `autovacuum_max_workers` and `autovacuum_vacuum_cost_limit` proportionally. Per-table overrides: `autovacuum_vacuum_cost_delay`, `autovacuum_vacuum_cost_limit` and `toast.` variants.

## Key Concepts
- **Routine vacuum**: whole-table removal of tuples beyond the horizon and their index entries, non-blocking.
- **tid array**: in-memory list of dead tuple IDs (6 bytes each), sized by `maintenance_work_mem` / `autovacuum_work_mem`.
- **Index vacuum cycle**: one full scan of every index per tid-array fill; `index_vacuum_count` counts them.
- **Heap truncation**: final phase returning an empty file tail to the OS under a short exclusive lock.
- **Visibility map**: per-page bit "all tuples visible in all snapshots"; vacuum skips such pages and sets the bit.
- **Free space map**: records free space in pages; vacuum updates it so inserts can reuse space.
- **Autovacuum launcher / worker**: scheduler process / per-database process that vacuums and analyzes listed tables.
- **oldest xmin**: the horizon vacuum respected, shown by `VACUUM VERBOSE`.
- **reltuples = −1**: table never analyzed (v. 14); counted as 0 in trigger formulas.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `maintenance_work_mem` | 64MB | tid array size for manual VACUUM |
| `autovacuum_work_mem` | −1 | tid array per autovacuum worker; −1 = `maintenance_work_mem` |
| `min_parallel_index_scan_size` | 512kB | Minimum index size for parallel index vacuuming (v. 13) |
| `autovacuum` | on | Runs the launcher |
| `track_counts` | on | Collects the counters autovacuum needs |
| `autovacuum_naptime` | 1min | Launcher interval per database |
| `autovacuum_max_workers` | 3 | Concurrent autovacuum workers |
| `autovacuum_vacuum_threshold` | 50 | Absolute dead-tuple term |
| `autovacuum_vacuum_scale_factor` | 0.2 | Dead-tuple fraction of `reltuples` |
| `autovacuum_vacuum_insert_threshold` | 1000 | Absolute inserted-rows term (v. 13) |
| `autovacuum_vacuum_insert_scale_factor` | 0.2 | Inserted-rows fraction (v. 13) |
| `autovacuum_analyze_threshold` | 50 | Absolute modified-rows term |
| `autovacuum_analyze_scale_factor` | 0.1 | Modified-rows fraction |
| `vacuum_cost_limit` | 200 | Work units between sleeps |
| `vacuum_cost_delay` | 0 | Sleep for manual VACUUM (0 = never) |
| `vacuum_cost_page_hit` | 1 | Cost of a cached page |
| `vacuum_cost_page_miss` | 2 | Cost of a page read from disk |
| `vacuum_cost_page_dirty` | 20 | Extra cost when vacuum dirties a page |
| `autovacuum_vacuum_cost_limit` | −1 | Shared limit for all workers; −1 = `vacuum_cost_limit` |
| `autovacuum_vacuum_cost_delay` | 2ms | Autovacuum sleep (20 ms before v. 12) |
| `log_autovacuum_min_duration` | −1 | Log autovacuum runs longer than this; 0 logs all |
| `vacuum_truncate` (storage) | — | Disable heap truncation per table (v. 12) |

## Diagnostics
- Who holds the horizon: `SELECT pid, backend_xmin FROM pg_stat_activity;` compare with "oldest xmin" in `VACUUM VERBOSE`.
- `VACUUM VERBOSE t;` read "found N removable, M nonremovable", "K dead row versions cannot be removed yet, oldest xmin", the number of "scanned index ... to remove" lines (index cycles), and "Skipped N pages due to buffer pins, N frozen pages".
- Progress (v. 9.6): `SELECT phase, heap_blks_total, heap_blks_scanned, heap_blks_vacuumed, index_vacuum_count, max_dead_tuples, num_dead_tuples FROM pg_stat_progress_vacuum;` `index_vacuum_count > 1` means the tid array was too small. Progress by `heap_blks_vacuumed / heap_blks_total` jumps because of index scans. `pg_stat_progress_analyze` exists since v. 13.
- Visibility map: `SELECT all_visible FROM pg_visibility_map('t', 0);` (pg_visibility); page header flag: `SELECT flags & 4 > 0 FROM page_header(get_raw_page('t',0));`
- Autovacuum log: `ALTER SYSTEM SET log_autovacuum_min_duration = 0;` The entry shows index scans, pages removed/remaining/skipped, tuples removed/remaining/dead-but-not-removable with oldest xmin, per-index page counts, read/write rates, buffer usage (hits/misses/dirtied), WAL records and full page images.
- Trigger views: build `need_vacuum` and `need_analyze` from `pg_stat_all_tables` joined to `pg_class`, using `coalesce(reloption, current_setting(param))` and `greatest(reltuples, 0)`; columns `dead_tup` vs `max_dead_tup`, `ins_tup` vs `max_ins_tup`, `mod_tup` vs `max_mod_tup`, plus `last_autovacuum` / `last_autoanalyze`. A growing list of tables over threshold means autovacuum is not keeping up.

## Worked Example
Table `vac(id integer, s char(100))`, index on `s`, autovacuum off, `maintenance_work_mem = 1MB`, 500,000 rows all updated (17,242 heap pages). `VACUUM VERBOSE` shows three index cycles: 174,522 + 174,522 + 150,956 tids. 1 MB / 6 bytes ≈ 174,762, and `max_dead_tuples` reports 174,761; the used count stays slightly below so that all dead pointers of the next page always fit. `pg_stat_progress_vacuum` mid-run showed `phase = vacuuming indexes`, `index_vacuum_count = 2`. Conclusion: three full index scans for one table pass; fix by more memory or more frequent vacuum.

Trigger arithmetic from the same table: after inserting 1,000 rows without analyze, `reltuples = -1`, so the dead-tuple threshold is 50 and the analyze threshold 50 (mod_tup 1006 already exceeds it). After analyze, `max_mod_tup` = 50 + 0.1×1000 = 150, `max_dead_tup` = 50 + 0.2×1000 = 250, `max_ins_tup` = 1000 + 0.2×1000 = 1200. Updating 251 rows triggers autovacuum.

## Anti-patterns
- **Switching off `autovacuum` or `track_counts`**: autovacuum stops working.
- **Keeping the 20 % scale factor on large tables**: dead tuples pile up; the table grows and vacuum needs several index passes.
- **Vacuuming too rarely on update-heavy tables**: tid array overflows, every index is scanned several times; heavy I/O even though queries are not blocked.
- **Raising `autovacuum_max_workers` alone**: the cost limit is shared, so workers just run slower each; raise `autovacuum_vacuum_cost_limit` with it.
- **High `autovacuum_max_workers` with default `autovacuum_work_mem`**: each worker grabs `maintenance_work_mem` at once.
- **Long or forgotten transactions during intensive updates**: vacuum reports nonremovable dead versions and cannot clean.
- **Disabling autovacuum per table**: hard to justify; only for controlled experiments.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- A queue table stays small in rows while churning large numbers of dead tuples, so the absolute threshold matters more than the scale factor; set per-table `autovacuum_vacuum_scale_factor` low and `autovacuum_vacuum_threshold` to a batch-sized value.
- Every vacuum scans all indexes in full, so keep the index count on the outbox table minimal.
- Watch "dead row versions cannot be removed yet" and `backend_xmin`: a single long reader stalls cleanup of every delete-after-publish.
- An insert-only partition or archive (no deletes) is vacuumed by the insert trigger (v. 13), which is what freezes it and enables index-only scans.
- Heap truncation can return the space after a backlog drains, but takes a short exclusive lock; `vacuum_truncate = off` removes that if the lock interferes.

## Key Takeaways
1. Lower `autovacuum_vacuum_scale_factor` (globally or per table) for large or high-churn tables.
2. Size `maintenance_work_mem` / `autovacuum_work_mem` so `index_vacuum_count` stays at 1; at 6 bytes per tid, 64MB holds about 11 million dead tuples (computed here, not a figure from the book).
3. Speed up autovacuum by raising `autovacuum_vacuum_cost_limit` together with `autovacuum_max_workers`, or lowering `autovacuum_vacuum_cost_delay`.
4. Set `log_autovacuum_min_duration` to see what autovacuum actually does.
5. When vacuum cannot remove tuples, find the horizon holder via `backend_xmin` and end it.
6. Run `ANALYZE` after bulk loads; until then thresholds are computed with `reltuples = 0`.

## Connects To
- **Ch 4**: snapshots and the database horizon define what vacuum may remove.
- **Ch 5**: pruning is the cheap single-page cleanup; vacuum removes what it leaves.
- **Ch 7**: vacuum also freezes; insert-triggered vacuum exists for freezing.
- **Ch 8**: when vacuum cannot shrink files, rebuild.
- **Ch 3**: visibility map and free space map.
