# Chapter 8: Rebuilding Tables and Indexes
*PostgreSQL 14 Internals, pages 135–143*

## Core Idea
Vacuum frees space inside pages but rarely shrinks files; when data density falls too far, rebuild with `VACUUM FULL`, `CLUSTER`, `REINDEX` or an online tool, and prevent bloat by avoiding long transactions and huge single-transaction updates.

## Mechanisms

### Why routine vacuum is not enough
- Vacuum returns space to the OS only when empty pages appear at the end of the file (heap truncation), which is rare.
- A bloated file costs: longer full scans; more buffer cache for the same data (pages are cached whole); possibly an extra B-tree level, slowing index access; extra disk and backup space.

### VACUUM FULL
- Rebuilds the table, then each of its indexes, packing data as densely as `fillfactor` allows. Old and new files coexist until the end, so it needs free disk space for a full copy.
- Takes an exclusive lock that blocks reads and writes for the whole run. Not for regular use, nor for highly available systems.
- New relation files replace old ones (`pg_relation_filepath` changes).
- A B-tree built from scratch is denser than one grown by row-by-row inserts.
- Freezes all tuples during the rewrite, almost for free. But it does not set the visibility map, the freeze map or the page all-visible flag (unlike `COPY FREEZE`), so the next `VACUUM` has to visit and rewrite every page to set them.
- Progress: `pg_stat_progress_cluster` (v. 12); phases differ from routine vacuum.

### Other rebuilding commands
All take an exclusive lock and replace the data files.
- **CLUSTER**: same as `VACUUM FULL` plus physical reordering by an index; can help index scans, but the order is not maintained by later updates. `VACUUM FULL` is internally `CLUSTER` without reordering.
- **REINDEX**: rebuilds one or more indexes; `VACUUM FULL` and `CLUSTER` use it for their indexes.
- **TRUNCATE**: logically `DELETE` without `WHERE`, but creates a new empty file instead of marking tuples deleted that vacuum must later clean; usually faster.

### Reducing downtime
- **pg_repack** (extension): rebuilds with near-zero downtime. Exclusive lock only briefly at the start and the end; a trigger captures changes during the rebuild, they are applied to the new table, and the tables are swapped in the catalog.
- **pgcompacttable** (utility): repeated no-op row updates move current versions toward the start of the file; vacuum between series removes old versions and truncates the file bit by bit. Slower and costlier, but needs no extra space and avoids load spikes; short exclusive locks during truncation.

### Precautions against bloat
- **Long transactions holding the horizon during heavy updates** cause bloat. Read-only long transactions alone are harmless. Options: send OLAP to a replica; fix application or driver bugs that leave transactions open; as a last resort:
  - `old_snapshot_threshold` (v. 9.6): maximum snapshot lifetime; after it, outdated tuples may be removed and a transaction that still needs them fails with "snapshot too old".
  - `idle_in_transaction_session_timeout` (v. 9.6): aborts a transaction idle longer than this.
- **Mass updates in one transaction**: updating every row can double the tuple count before vacuum can step in; pruning only partly helps. Split the work into batches committed separately, so vacuum frees space within existing pages for later batches:
  ```sql
  SELECT id FROM table WHERE <not yet processed>
  LIMIT <batch size> FOR UPDATE SKIP LOCKED
  ```
  Locked rows are skipped and picked up by a later batch; the batch size is easy to change and the job is restartable.

## Key Concepts
- **Bloat**: file size much larger than the live data it holds.
- **Data density**: share of a file holding useful data; `tuple_percent` for tables, `avg_leaf_density` for B-tree leaves.
- **Full vacuuming**: `VACUUM FULL`, a full rewrite of a table and its indexes under an exclusive lock.
- **Clusterization**: physical ordering of a table by an index via `CLUSTER`; not maintained afterwards.
- **Online rebuild**: rebuild with brief locks only (pg_repack) or by gradual compaction (pgcompacttable).

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `old_snapshot_threshold` | not given in chapter | Maximum snapshot lifetime before outdated tuples may be removed (v. 9.6) |
| `idle_in_transaction_session_timeout` | not given in chapter | Abort transactions idle longer than this (v. 9.6) |
| `fillfactor` (storage) | 100 | Density target respected by rebuilds |

## Diagnostics
- Exact density (reads the whole object, pgstattuple):
  ```sql
  SELECT tuple_percent, dead_tuple_percent, free_percent FROM pgstattuple('vac');
  SELECT tree_level, leaf_pages, deleted_pages, avg_leaf_density, leaf_fragmentation
  FROM pgstatindex('vac_s');
  ```
  Low `tuple_percent` or `avg_leaf_density` after vacuum means bloat.
- Approximate: `pgstattuple_approx('vac')` skips visibility-map pages. Cheaper still and rougher: a catalog-based estimate (the PostgreSQL wiki "Show database bloat" query).
- Sizes: `pg_size_pretty(pg_table_size('vac'))`, `pg_size_pretty(pg_indexes_size('vac'))`.
- File identity: `pg_relation_filepath('vac')` changes after a rewrite.
- Rewrite progress (v. 12): `SELECT command, phase, heap_tuples_scanned, heap_tuples_written, heap_blks_total, heap_blks_scanned, index_rebuild_count FROM pg_stat_progress_cluster;`

## Worked Example
`vac` with 500,000 rows: 67 MB table, 109 MB index, `tuple_percent` 91.33, `avg_leaf_density` 53.88. Delete 90 % of rows and `VACUUM`: sizes unchanged (no empty tail), density drops to 9.13 % and 6.71 %. `VACUUM FULL`: new file paths, 6904 kB table and 6504 kB index, density 91.23 % and 91.08 % (index denser than originally). Tuples are frozen but `pg_visibility_map` shows all_visible = f, all_frozen = f until the next `VACUUM`.

Batching: adding a `processed` column and running `UPDATE vac SET processed = true` on all 50,000 rows grows the table from 6936 kB to 14 MB. After restoring with `VACUUM FULL`, updating 1,000-row batches via `FOR UPDATE SKIP LOCKED` with `VACUUM` between them keeps the size at about 7064–7072 kB.

## Anti-patterns
- **Running VACUUM FULL routinely or on HA systems**: blocks all access for the whole run and needs space for a full copy.
- **Relying on CLUSTER order persisting**: later updates destroy it.
- **`DELETE` of a whole table instead of `TRUNCATE`**: leaves all tuples for vacuum.
- **One huge UPDATE over all rows**: doubles the table before vacuum can reuse space.
- **Long transactions alongside intensive updates**: the main cause of bloat.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- The author's batch template, `LIMIT n FOR UPDATE SKIP LOCKED` with a commit per batch, is the claim pattern of an outbox dispatcher; small committed batches plus vacuum keep the table size flat.
- After a large backlog drains, check `pgstattuple`/`pgstatindex` density; use pg_repack rather than `VACUUM FULL` on a live queue table.
- A partition or table whose contents are all processed can be emptied with `TRUNCATE`, which avoids vacuum work entirely (it takes an exclusive lock).
- Set `idle_in_transaction_session_timeout` to protect the queue from clients that leave transactions open.

## Key Takeaways
1. Measure density with `pgstattuple` / `pgstatindex` (or `pgstattuple_approx`) before deciding to rebuild.
2. Prefer pg_repack or pgcompacttable over `VACUUM FULL` when downtime matters.
3. Run `VACUUM` after `VACUUM FULL`/`CLUSTER` to set visibility and freeze maps.
4. Batch large updates with `FOR UPDATE SKIP LOCKED` and separate commits.
5. Bound long and idle transactions with `idle_in_transaction_session_timeout` and, if needed, `old_snapshot_threshold`.

## Connects To
- **Ch 4**: the database horizon held by long transactions causes bloat.
- **Ch 5**: fillfactor and pruning.
- **Ch 6**: heap truncation and why routine vacuum seldom shrinks files.
- **Ch 7**: freezing during rewrites and `COPY FREEZE`.
