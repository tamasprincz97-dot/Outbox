# Chapter 18: Table Access Methods
*PostgreSQL 14 Internals, pages 294–312*

## Core Idea
Heap is the only built-in table access method and its only access path is a sequential scan, costed as pages x `seq_page_cost` plus tuples x `cpu_tuple_cost`; parallel plans split that scan among workers, but launching them is expensive and many query types cannot use them at all.

## Mechanisms

**Pluggable storage engines** (v. 12). Table access methods are listed in `pg_am` with `amtype = 't'`; only `heap` (`heap_tableam_handler`) ships. Choose one with `CREATE TABLE ... USING`, else `default_table_access_method` applies. The `amhandler` function returns the interface structure. Shared core components: transaction manager (ACID, snapshot isolation), buffer manager, I/O, TOAST, optimizer and executor, index support. The engine defines tuple format, scan implementation and cost estimation, insert/delete/update/lock, visibility rules, vacuum and analysis. WAL is the unsolved part: generic WAL has too much overhead, and custom WAL record types would make crash recovery depend on external code. Engines in development: Zheap (in-place updates with a separate undo storage, against bloat) and Zedstore (columnar, a B-tree of tuple IDs plus one B-tree per column).

**Sequential scan.** Reads the main fork file(s) in full, checks visibility of every tuple in each page, filters out non-matching tuples. Goes through the buffer cache using a small buffer ring so large tables do not evict useful data. Other processes scanning the same table join the ring (synchronized scans), so a scan need not start at the beginning of the file. Most efficient when selectivity is low (reading most of the table); for high selectivity use an index.

**Seq Scan cost** (`cost_seqscan`):
- I/O = `relpages * seq_page_cost`. Sequential pages are cheaper than random ones (`random_page_cost`) because the OS reads ahead.
- CPU = `reltuples * cpu_tuple_cost`, plus filter evaluation costs if there is a Filter.
- Startup cost is 0 (no prerequisites).
- Bloat is paid in full: cost grows with the main fork's page count regardless of how many live tuples remain.
- Example: `flights` 2624 pages x 1 + 214867 x 0.01 = 2624 + 2148.67 = 4772.67.

**Aggregate cost** (`cost_agg`): startup = child total + input rows x `cpu_operator_cost`; total adds `cpu_tuple_cost` per returned row. `count(*)` over `seats` (1339 rows): 21.39 + 3.35 = 24.74 startup, 24.75 total.

**Parallel plans** (v. 9.6). The leader spawns workers via postmaster; they all run the same parallel part of the plan; results are merged in a Gather node. The leader also participates when not receiving data unless `parallel_leader_participation` is off (v. 11). Everything at and above Gather is sequential, run by the leader alone. Pipeline-style parallelism (one process per node) is not supported.

**Parallel Seq Scan.** Pages are read in sequential order but by several processes coordinated through shared memory so no page is read twice. Since v. 14 each process gets several consecutive pages at a time, because the OS sees random reads from many processes and prefetching becomes useless. A bare parallel scan gains little (read cost plus inter-process transfer); the win comes when workers post-process rows (aggregation).

**Parallel cost model** (`get_parallel_divisor`, `cost_gather`):
- Parallel Seq Scan `rows=` is the average per process. The leader handles a smaller share as workers grow; with 2 workers the divisor is 2.4.
- Cost = full I/O (`relpages * seq_page_cost`, whole table still read) + `reltuples / divisor * cpu_tuple_cost`.
- Partial Aggregate adds `reltuples / divisor * cpu_operator_cost`.
- Gather adds `parallel_setup_cost` to startup (regardless of worker count) and `parallel_tuple_cost` per transferred row. Gather's startup depends on the child's startup; its total on the child's total (it streams).
- Finalize Aggregate aggregates the partial rows (3 rows: leader + 2 workers) and starts from Gather's total.
- Example: `count(*)` on `bookings` (2,111,110 rows): Parallel Seq Scan 22243.29, Partial Aggregate 24442.36, Gather 25442.36..25442.57, Finalize 25442.58..25442.59.

**Worker limits.** Three-level hierarchy: `max_worker_processes` (all background workers, including logical replication and extensions) >= `max_parallel_workers` (for parallel queries) >= `max_parallel_workers_per_gather` (per leader). No parallel plan if the heap data to read is under `min_parallel_table_scan_size`. Workers per table, unless the `parallel_workers` storage parameter is set: `1 + floor(log3(table size / min_parallel_table_scan_size))`, i.e. one more worker each time the table triples: 8 MB -> 1, 24 -> 2, 72 -> 3, 216 -> 4, 648 -> 5, 1944 -> 6, capped by `max_parallel_workers_per_gather`. If fewer slots are free at execution, fewer workers launch ("Workers Planned: 3, Workers Launched: 2"). Good fit: free cores, large tables, queries that benefit (OLAP rather than OLTP).

**Non-parallelizable queries.**
- Queries that modify or lock data (UPDATE, DELETE, SELECT FOR UPDATE and similar). Exception: the query part of CREATE TABLE AS, SELECT INTO, CREATE MATERIALIZED VIEW (v. 11) and REFRESH MATERIALIZED VIEW (v. 14); insertion stays sequential.
- Queries that can be paused: cursors, including PL/pgSQL FOR loops.
- Queries calling PARALLEL UNSAFE functions (all user-defined functions by default, and a few standard ones; `proparallel = 'u'`).
- Queries inside functions called from a parallelized query.
- Serializable isolation no longer blocks it (v. 12). INSERT/COPY parallel insertion was still in development.
- A query also stays serial if configuration forbids it (size limit) or the parallel plan costs more.

**Parallel restricted operations** (only above Gather): CTE Scan of a MATERIALIZED CTE (a non-materialized CTE, v. 12, has no CTE Scan; the CTE body itself may run in parallel); the node that evaluates a SubPlan (run once per outer row); the parent of an InitPlan (run once; nodes consuming its result can be parallel); temporary tables (local buffer cache, single process); PARALLEL RESTRICTED functions (`proparallel = 'r'`).

## Key Concepts
- **Table access method**: pluggable engine defining tuple format, scans, DML, visibility and vacuum.
- **Buffer ring**: small set of buffers a large sequential scan cycles through.
- **Synchronized scan**: concurrent scans of one table sharing a buffer ring.
- **Gather**: node where the leader collects worker results; boundary between parallel and sequential parts.
- **Parallel divisor**: factor dividing rows per process, accounting for the leader's smaller share (2.4 for two workers).
- **Partial / Finalize Aggregate**: per-process aggregation and the leader's combination of partial results.
- **Parallel safety**: UNSAFE (no parallel plan), RESTRICTED (sequential part only), SAFE.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `default_table_access_method` | heap | Engine for CREATE TABLE without USING |
| `seq_page_cost` | 1 | Cost of a sequentially read page (reference unit) |
| `random_page_cost` | 4 | Cost of a randomly read page; reduce significantly on SSDs |
| `cpu_tuple_cost` | 0.01 | Cost of processing one tuple |
| `cpu_operator_cost` | 0.0025 | Cost of one operator/condition evaluation |
| `parallel_setup_cost` | 1000 | Cost of starting worker processes |
| `parallel_tuple_cost` | 0.1 | Cost of transferring one row between processes |
| `parallel_leader_participation` | on | Leader also runs the parallel part (v. 11) |
| `max_worker_processes` | 8 | All background workers |
| `max_parallel_workers` | 8 | Workers available to parallel queries |
| `max_parallel_workers_per_gather` | 2 | Workers per Gather |
| `min_parallel_table_scan_size` | 8MB | Below this heap volume, no parallel scan |
| `force_parallel_mode` | off | Build parallel plans whenever possible (testing) |
| `parallel_workers` (storage parameter) | — | Fixed worker count for a table |

## Diagnostics
- `SELECT amname, amhandler FROM pg_am WHERE amtype = 't';`
- Reproduce Seq Scan cost: `SELECT relpages * current_setting('seq_page_cost')::real + reltuples * current_setting('cpu_tuple_cost')::real FROM pg_class WHERE relname = 't';` A high `relpages` relative to live rows signals bloat.
- `EXPLAIN (analyze, timing off, summary off)` shows `actual rows` and `Rows Removed by Filter`.
- In parallel plans: `Workers Planned` vs `Workers Launched` reveals slot shortage; `loops=` on nodes under Gather counts processes.
- `SET force_parallel_mode = on;` then EXPLAIN: a `Gather ... Single Copy: true` means the query can be parallelized at all.
- `SELECT proname FROM pg_proc WHERE proparallel IN ('u','r');` lists unsafe/restricted functions.

## Worked Example
`count(*)` on 105 MB `bookings` plans 2 workers (capped by `max_parallel_workers_per_gather = 2`) although the size formula gives 3. Raising the cap to 4 yields 3 planned and launched workers, each Partial Aggregate loop seeing about 527,778 rows. With `max_parallel_workers = 5` and two such queries at once, one gets 3 workers and the other only 2 launched of 3 planned. A 19 MB `flights` gets just 1 worker.

## Anti-patterns
- **Letting tables bloat**: seq scan cost and work scale with pages, not live rows.
- **Expecting a bare parallel scan to be fast**: without post-processing, transfer overhead eats the gain.
- **Using MATERIALIZED CTEs, correlated SubPlans or temp tables in queries meant to run in parallel**: they force work into the leader.
- **Marking functions PARALLEL SAFE or RESTRICTED without understanding the restrictions**.
- **Leaving default page costs on SSD storage**: `random_page_cost` should be reduced, preferably per tablespace.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- The claim query (`SELECT ... FOR NO KEY UPDATE SKIP LOCKED`) locks rows, so it never gets a parallel plan; neither do the UPDATE/DELETE that record outcomes. Parallel settings matter only for reporting queries on the outbox.
- A queue table that is mostly dead tuples after publish-and-delete still costs a full page scan if the planner picks Seq Scan; keep vacuum ahead of it.
- On SSD, a lowered `random_page_cost` (per tablespace) makes index paths for small claim batches look cheaper relative to Seq Scan.
- Short OLTP claims gain nothing from parallelism; `parallel_setup_cost = 1000` already discourages it.

## Key Takeaways
1. Compute Seq Scan cost by hand from `relpages` and `reltuples` to see what the planner sees.
2. Set `random_page_cost` per tablespace to match the storage.
3. Compare Workers Planned and Launched; raise `max_parallel_workers` if slots run out.
4. Remember that the worker count grows only logarithmically with table size and is capped per Gather.
5. Use `force_parallel_mode` to test whether a query can be parallelized at all.
6. Expect no parallelism for DML, locking reads, cursors or unsafe functions.

## Connects To
- **Ch 16**: plan tree, startup vs total cost, cursor behavior.
- **Ch 17**: `reltuples`, `relpages` and selectivity feeding these costs.
- **Ch 19**: index scans as the alternative for selective predicates.
