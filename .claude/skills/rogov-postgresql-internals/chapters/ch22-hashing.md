# Chapter 22: Hashing
*PostgreSQL 14 Internals, pages 367–386*

## Core Idea
A hash join builds a hash table on the inner set and probes it with the outer set; it is linear and ideal for large equi-joins when the table fits in `work_mem` x `hash_mem_multiplier`, and degrades to batches written to temporary files when it does not. Hash aggregation uses the same structure for GROUP BY, DISTINCT and UNION.

## Mechanisms

### One-pass hash join
- **Stage 1 (build)**: `Hash Join` calls `Hash`, which pulls the whole inner set and inserts each row into a hash table. Join-condition columns (`Hash Cond`) are the key; the table stores all queried columns of the inner set. The table is dynamically extendible with chaining; bucket count is a power of two, chosen so each bucket holds about one row when full, rounded up to the next power of two.
- **Stage 2 (probe)**: `Hash Join` reads the outer set, hashes its join columns and looks up matches, returning them upward.
- No row is returned until the hash table is fully built.
- Inner and outer can be swapped; the smaller set is usually the inner one (smaller table).
- Memory limit: `work_mem` x `hash_mem_multiplier`. If the estimated table (from average row width) exceeds it, two-pass hashing is planned.
- Wider rows mean a bigger table: selecting all columns in the example took 145986kB; selecting one column took 113172kB.
- **Cost**: the `Hash` node's cost is a dummy equal to its child's total; all real cost sits on `Hash Join`.
  - Startup = inner total cost + `cpu_operator_cost` per inner row per key column (hashing) + `cpu_tuple_cost` per inserted row + outer startup cost.
  - Total = startup + outer total + `cpu_operator_cost` per outer row (hashing) + `cpu_operator_cost` x outer rows x inner rows x bucket fraction (rechecks for collisions; 0.150112 in the example, from `estimate_hash_bucket_stats`) + `cpu_tuple_cost` per result row.
  - Example: startup 38.13, total 278507.26 vs plan 278507.28.

### Two-pass hash join (batches)
- If the table will not fit, the inner set is split into batches; the batch count is a power of two, chosen by bits of the hash code, so matching rows always land in the same batch. Batches hold equal numbers of hash keys; sizes are equal only for uniform data.
- Build: rows of batch 1 go into the in-memory table; others go to one temporary file per batch.
- Probe: outer rows of batch 1 are matched immediately; others are written to per-batch temporary files. N batches use up to 2(N - 1) files.
- Then for each remaining batch: load its inner file into the hash table, read its outer file, match, delete the files.
- `temp_file_limit` caps a session's total temporary file volume (temporary tables excluded); hitting it aborts the query.
- **Cost**: startup adds writing all inner pages once (at `seq_page_cost`, even though batch 1 is not actually written, so the estimate does not depend on batch count). Total adds reading the inner pages back plus writing and reading the outer pages, all at `seq_page_cost`. Example: inner 7 pages, outer 2309 pages: startup 38.13 + 7 = 45.13; total 278507.28 + 2 x (7 + 2309) = 283139.28.

### Dynamic adjustments
- Inaccurate statistics and skew make batches larger than planned.
- **Skew optimization**: if the outer set is a table joined on a single column with regular (non-multivariate) MCV statistics, rows whose hash matches an MCV are placed in the first batch, avoiding their disk round trip.
- If the hash table grows too big during execution, the batch count doubles on the fly: each batch splits, half the rows stay, half go to a new file. This can happen even when one pass was planned; one- and two-pass joins are the same code.
- Batch count never decreases if the planner overestimated.
- If all rows share one key value, splitting cannot help; the hash table keeps growing past the limit. Multi-pass joins are not supported.

### Hash joins in parallel plans (v. 9.6)
- Plain hash join under Gather: every process builds its own identical hash table, then probes its share of the outer set. The memory limit applies per process, so total memory is (processes) x shown `Memory Usage`.

### Parallel one-pass hash join (v. 11)
- `Parallel Hash` builds one shared hash table in dynamically allocated shared memory, using the combined budget `work_mem` x `hash_mem_multiplier` x number of processes, with all processes reading the inner set in parallel. A barrier waits until all finish building; then `Parallel Hash Join` probes in parallel.
- Larger combined budget raises the chance of one pass: at `work_mem = 64MB` the shared table (115392kB) still fit in one batch, while the non-parallel variant needed 128MB per process.
- Controlled by `enable_parallel_hash`.

### Parallel two-pass hash join (v. 11)
- When even the combined memory is insufficient (at planning or discovered at run time, then the table is rebuilt), each process gets its own smaller hash table in shared memory and handles batches independently.
- Build: processes scan the inner set in parallel and write all batches, including the first, to shared temporary files.
- Probe: processes scan the outer set in parallel and partition it into per-batch files without inserting into a hash table, so the batch count cannot rise in this phase. Result: 2N files.
- Each process then takes an unprocessed batch, loads its inner rows, probes with its outer rows, and moves on; when none remain, it helps with a batch another process is working on. Cheaper synchronization than one big shared table.

### Join-type modifications
- Hash join supports inner, left, right, full, semi and anti joins, but only equality conditions.
- Physical inner/outer are chosen by cost, so a logical LEFT JOIN may run as `Hash Right Join` (smaller table hashed) and vice versa.
- Parallel hash joins do not support right and full joins in PG14; the planner then keeps the larger table as the outer set.

### Hash aggregation (HashAggregate)
- Used for `GROUP BY`, `DISTINCT`, and `UNION` (Append feeds it to remove duplicates). The hash table keeps one entry per distinct value; memory limit `work_mem` x `hash_mem_multiplier`.
- Since v. 13, when the table fills, further values are spilled to temporary files partitioned by hash bits. The partition count is a power of two sized so each partition fits memory, multiplied by 1.5 to hedge against bad statistics. After the scan, results for in-memory groups are returned; then each partition is processed the same way, re-partitioning if it still overflows.
- No MCV trick: frequent values usually arrive early and stay in memory.

## Key Concepts
- **Inner set / build side**: the set loaded into the hash table, usually the smaller one.
- **Hash Cond**: the equality condition whose columns form the hash key.
- **Bucket**: hash table slot; count is a power of two, about one row per bucket.
- **Batch**: subset of rows by hash bits processed in one pass; batches beyond the first go to temporary files.
- **Skew optimization**: outer-set MCV rows kept in the first batch.
- **Parallel Hash**: shared hash table built cooperatively by all processes.
- **HashAggregate partitions**: spilled groups processed after the in-memory groups.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `work_mem` | 4MB | Base memory for a hash table |
| `hash_mem_multiplier` | 1.0 | Multiplier on `work_mem` for hash joins, hash aggregation, Memoize |
| `temp_file_limit` | -1 | Max temp file volume per session; exceeding aborts the query |
| `log_temp_files` | -1 | Set to 0 to log every temp file and its size at deletion |
| `enable_parallel_hash` | on | Allow the shared-table parallel hash join |
| `enable_hashjoin` | (not stated in this chapter) | Allow hash joins |
| `cpu_operator_cost` | 0.0025 | Per hash computation and per recheck |
| `cpu_tuple_cost` | 0.01 | Per inserted inner row and per result row |

## Diagnostics
- `EXPLAIN (analyze, buffers, costs off, timing off, summary off)` on a hash join:
  - Hash node: `Buckets: N (originally M)`, `Batches: N (originally M)`, `Memory Usage`. `Batches: 1` = one pass. "originally" values that differ mean the planner underestimated and the executor doubled at run time.
  - `Buffers: ... temp read=X written=Y`: on Hash, temp written = inner batches spilled; on Hash Join, temp read/written = outer batches and re-reads.
- HashAggregate: `Batches`, `Memory Usage`, `Disk Usage`. `Batches > 1` means spilled partitions.
- In parallel plans with a non-parallel Hash, multiply `Memory Usage` by the number of processes.
- `SET log_temp_files = 0` to list temp files in the server log.
- Compare `pg_class.reltuples` with real counts when the original batch count is far off.

## Worked Example
`bookings JOIN tickets ON book_ref`, all columns. With `work_mem = '256MB'`: `Buckets: 4194304 Batches: 1 Memory Usage: 145986kB`, one pass. With the default 4MB and BUFFERS: `Buckets: 65536 Batches: 64 Memory Usage: 2277kB`, Hash shows `temp written=10858`, Hash Join shows `temp read=55126 written=55126`. Then a copy of bookings whose `reltuples` is stale by 10x yields `Batches: 32 (originally 8)`: the executor discovered the table did not fit and doubled the batch count twice.

## Anti-patterns
- **SELECT * into a hash join**: every queried inner column is stored in the hash table, raising memory and the chance of batching.
- **Letting the larger set become the build side**: usually from bad cardinality estimates; the planner must hash the smaller set.
- **Joins on a heavily skewed or constant key with low memory**: batching cannot split one value; the hash table grows past the limit.
- **Hash join where first-row latency matters**: nothing is returned until the hash table is built.
- **Stale statistics**: underestimates force run-time batch doubling, which cannot be undone.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- Claim queries that hit a large backlog with stale `reltuples` can get a hash join planned for a few rows; check "originally" values in EXPLAIN ANALYZE and keep autovacuum/ANALYZE current on queue tables.
- `DISTINCT` or `GROUP BY` over a large outbox (for example per-destination counts in monitoring) uses HashAggregate; `Disk Usage` there shows when `work_mem` is too low.
- Set `log_temp_files = 0` on a test system to see whether dispatch or retention queries spill.
- Small claim batches should not need hash joins at all; a Hash node in a claim plan is a sign of a misestimate.

## Key Takeaways
1. Read `Batches` on the Hash node; anything above 1 means temp files and extra I/O.
2. Raise `work_mem` or `hash_mem_multiplier` for big joins, and select only needed columns.
3. "(originally N)" on Buckets or Batches marks a cardinality misestimate.
4. Parallel Hash pools memory across processes; plain parallel hash joins multiply memory use.
5. Use `temp_file_limit` to cap runaway spills and `log_temp_files` to see them.
6. HashAggregate spills since v. 13; check `Disk Usage`.

## Connects To
- **Ch 21**: join types, cardinality estimation, Memoize uses the same memory budget.
- **Ch 23**: sort-based alternatives (merge join, GroupAggregate) and the join comparison.
- **Ch 17**: MCV statistics used by skew optimization; `reltuples` accuracy.
- **Ch 18**: parallel execution, Gather, worker processes.
