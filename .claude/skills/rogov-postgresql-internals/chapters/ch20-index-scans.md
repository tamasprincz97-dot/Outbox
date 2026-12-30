# Chapter 20: Index Scans
*PostgreSQL 14 Internals, pages 330–349*

## Core Idea
An index returns TIDs; how the executor turns TIDs into rows (one by one, from the index alone, or via a page-sorted bitmap) decides the cost, and that cost is driven by selectivity, by the correlation between index order and heap order, and, for index-only scans, by the visibility map.

## Mechanisms

### Regular index scan (Index Scan node)
- The access method returns TIDs one at a time; for each TID the executor reads the heap page, takes the tuple and returns it if the visibility rules pass. Index and heap access are done by one node.
- `Index Cond` lists the conditions the index can check; everything else is rechecked against the heap row and shown as `Filter`.
- A `Tid Scan` node fetches tuples directly when the TIDs are known in advance (`WHERE ctid = '(0,1)'::tid`).
- **Cost** = index part + heap part.
  - Index part (B-tree): pages = index `relpages` x selectivity, read at `random_page_cost` (leaf pages are linked in order but physically scattered); CPU = `cpu_index_tuple_cost` per entry + `cpu_operator_cost` per condition operator per entry; plus the descent from root to leaf.
  - Heap part, perfect correlation: pages = table `relpages` x selectivity at `seq_page_cost`, plus `cpu_tuple_cost` per tuple. Worked example: idx 2457 + tbl 2177 = 4634 vs plan 4638.91.
  - Heap part, zero correlation: each tuple may land on a different page, so the worst case approaches one page read per tuple at `random_page_cost` (533330 in the example). The planner discounts this for caching using `effective_cache_size` (estimation only, allocates nothing): the plan showed 56957 instead of ~535787; with `effective_cache_size = '8kB'` it rose to 532745.
  - The planner computes best-case and worst-case heap I/O and interpolates by the actual `correlation` from `pg_stats` (`cost_index`).
- **Applies when** only a fraction of rows is read. With high correlation that fraction can be large; with low correlation index scans lose quickly to the alternatives. Still the leader for fetching a single row by a unique index.

### Index-only scan (Index Only Scan node)
- An index is **covering** for a query when it contains every column the query needs; the access method (with the RETURNABLE property) returns the data instead of TIDs.
- Indexes hold no visibility information, so the executor still must check visibility. It skips the heap when the TID's page is marked all-visible in the **visibility map** (set by vacuum); otherwise it reads the heap page.
- **Cost**: same index part as an index scan; heap I/O is charged only for the fraction of pages not all-visible: `(1 - relallvisible/relpages) * seq_page_cost * pages + cpu_tuple_cost * tuples`. Example: 2457 + 1330 = 3787.
- Unvacuumed changes raise the estimate and can push the planner away from this plan. In the worst case an index-only scan degrades to a regular index scan.

### INCLUDE indexes (v. 11)
- Use `CREATE UNIQUE INDEX ... (key) INCLUDE (col)` when a column cannot be added to the key: adding it would break uniqueness of the key, or the access method has no operator class for its type.
- Included columns cannot be searched on, but they make the index covering for queries that read them.
- "Covering" is a property of index plus query, not of the index: an index may cover one query and not another, with or without INCLUDE columns.
- An existing primary key can be swapped for an INCLUDE index with `ALTER TABLE ... ADD CONSTRAINT ... PRIMARY KEY USING INDEX` (dropping the old constraint cascades to dependent foreign keys, which must be recreated; do it in one transaction).

### Bitmap scan (Bitmap Index Scan + Bitmap Heap Scan)
- Bitmap Index Scan gets all matching TIDs from the access method (BITMAP SCAN property) and builds a bitmap in backend-local memory; Bitmap Heap Scan walks the bitmap in page-number order, reads each page once and checks its tuples.
- The bitmap has one fixed-size segment per heap page, large enough for all tuples a page can hold (at most 256 tuples on a standard page, which fit 32 bytes).
- Pages are read in ascending order but rarely adjacent, so OS read-ahead does not help. Bitmap Heap Scan is the only node that prefetches itself, asynchronously reading `effective_io_concurrency` pages via `posix_fadvise` where available. Set it per tablespace to match the hardware.
- Prefetch with depth `maintenance_io_concurrency` is also used for index pages when heap rows are deleted (v. 13) and for heap pages in ANALYZE (v. 14).
- **Bitmap accuracy**: the bitmap is limited by `work_mem`. When it would exceed it, segments become **lossy**: one bit per whole page, a segment covering a range of pages. Lossy pages require rechecking every tuple on the page. If even an all-lossy bitmap does not fit, the limit is ignored; the bitmap is never spilled to disk.
- `Recheck Cond` is always shown, even when no recheck happens. Actual rechecks appear as `Rows Removed by Index Recheck`.
- **Combining bitmaps**: conditions on columns with separate indexes produce one bitmap each, merged with `BitmapAnd` / `BitmapOr`. Exact segments stay exact if the result fits `work_mem`; any lossy input segment makes the result segment lossy.
- **Cost**:
  - Bitmap Index Scan = index scan cost without heap access (589 in the example, plan 591.51).
  - Pages fetched = `min(2 * relpages * reltuples * sel / (2 * relpages + reltuples * sel), relpages)`.
  - Cost per page lies between `seq_page_cost` and `random_page_cost`: `random_page_cost - (random_page_cost - seq_page_cost) * sqrt(pages_fetched / relpages)`.
  - Tuples: `reltuples * sel` for an exact bitmap; lossy segments add all tuples of their pages (v. 11 estimate accounts for expected lossiness from `work_mem`). Recheck cost (`cpu_operator_cost` per tuple) is always added.
  - Startup = Bitmap Index Scan total + `0.1 * cpu_operator_cost * tuples`. Example: startup 597, run 13845, total 14442 vs plan 14444.96. Combined bitmaps add a small merge cost.

### Parallel index scans (v. 9.6)
- All three modes have parallel flavours. CPU cost is divided among processes; I/O cost is not, because page access is synchronized.
- Parallel B-tree scan: the current index page ID lives in shared memory; the starting process descends to the first leaf; workers take the next pages and read the heap tuples for their entries.
- Parallel index-only scan differs only by skipping heap access on all-visible pages.
- Parallel bitmap scan: the bitmap is built by the leader alone (so `Bitmap Index Scan` has no "Parallel"); then `Parallel Bitmap Heap Scan` splits heap pages among workers.

### Choosing between access methods
- Seq scan cost does not depend on selectivity; past some fraction of rows it wins.
- Index scan: excellent with high correlation, worse than a seq scan quickly with low correlation.
- Index-only scan: can beat a seq scan even when all rows are selected, if the visibility map is current.
- Bitmap scan: depends on memory, much less than an index scan depends on correlation; with low correlation it is much cheaper than an index scan.

## Key Concepts
- **Correlation**: `pg_stats.correlation`, agreement between heap order and index order; near ±1 is ordered, near 0 is chaotic.
- **Covering index**: an index holding every column a given query references.
- **Visibility map**: per-page all-visible bits set by vacuum; lets index-only scans skip heap visits.
- **Heap Fetches**: EXPLAIN ANALYZE count of heap visits made by an index-only scan.
- **Lossy bitmap segment**: one bit per page instead of per tuple, forcing a recheck of the whole page.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `random_page_cost` | (not stated in this chapter) | Cost of a random page read; index pages and uncorrelated heap reads |
| `seq_page_cost` | (not stated in this chapter) | Cost of a sequential page read |
| `cpu_index_tuple_cost` | 0.005 | Per index entry processed |
| `cpu_operator_cost` | 0.0025 | Per operator evaluation |
| `cpu_tuple_cost` | 0.01 | Per heap tuple processed |
| `effective_cache_size` | 4GB | Assumed cache size for index-scan I/O estimates; allocates nothing |
| `work_mem` | 4MB | Bitmap size before segments become lossy |
| `effective_io_concurrency` | 1 | Bitmap Heap Scan prefetch depth (settable per tablespace) |
| `maintenance_io_concurrency` | 10 | Prefetch depth for index cleanup on delete and ANALYZE |
| `enable_seqscan`, `enable_bitmapscan` | (not stated in this chapter) | Forbid a method to inspect alternatives |

## Diagnostics
- Correlation: `SELECT attname, correlation FROM pg_stats WHERE tablename = 't' ORDER BY abs(correlation) DESC;`
- Visibility map coverage: `SELECT relpages, relallvisible FROM pg_class WHERE relname = 't';` — the gap is what an index-only scan pays heap I/O for.
- `EXPLAIN (analyze, timing off, summary off)` on an index-only scan: `Heap Fetches` should be near 0; a high value means the visibility map is stale (vacuum it).
- Bitmap scans in `EXPLAIN ANALYZE`: `Heap Blocks: exact=N lossy=M` and `Rows Removed by Index Recheck`. Any `lossy` means `work_mem` was too small for the bitmap.
- Estimated selectivity: `rows` from the plan divided by `pg_class.reltuples`.
- Reconstruct a cost with `current_setting('random_page_cost')::real * pages + ...` against `pg_class.relpages/reltuples` to see which term dominates.

## Worked Example
A temp table is created ordered by key with `autovacuum_enabled = off`, a primary key added, ANALYZE run. `SELECT book_ref ... WHERE book_ref < '100000'` uses an Index Only Scan, but `Heap Fetches: 132109` equals the row count and the estimated cost (4638.91) equals that of a regular index scan, because no page is all-visible yet. After `VACUUM`, the same query shows `Heap Fetches: 0` and cost 3787.91. Conclusion: an index-only scan is only as good as the visibility map behind it.

## Anti-patterns
- **Relying on physical order instead of ORDER BY**: updates move tuples to the end of the table, other indexes return other orders, and a seq scan may not start at the beginning. Always specify ORDER BY.
- **Expecting an index-only scan on a table vacuum has not reached**: every tuple is visited in the heap.
- **Starving bitmap scans of work_mem on wide result sets**: lossy segments trigger whole-page rechecks (1,145,721 rows removed by recheck in the example at 512kB).
- **Selecting columns you do not need**: it removes the chance of an index-only scan.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- A queue table with constant inserts, updates and deletes has many pages not all-visible, so index-only scans over it will show high `Heap Fetches`; do not count on them for claim queries without frequent vacuum.
- A claim query that reads by an index on an insertion-ordered key (sequence, ULID, timestamp) benefits from high correlation, keeping heap access near sequential for small batches.
- Check `Heap Blocks: lossy` if a status/time-range scan of a backlog switches to a bitmap scan under default `work_mem`.
- An `INCLUDE` index on the unique id of an inbox table can make dedup lookups covering without changing uniqueness, but only while pages stay all-visible.

## Key Takeaways
1. Read `Index Cond` vs `Filter` to see what the index actually narrows.
2. Check `pg_stats.correlation` before blaming an index scan; low correlation makes index scans expensive past small fractions.
3. For index-only scans, watch `Heap Fetches` and `relallvisible/relpages`; vacuum keeps them cheap.
4. Use INCLUDE to make a unique index covering without widening its key (v. 11).
5. In bitmap scans, any `lossy` blocks mean the bitmap overran `work_mem`.
6. Set `effective_io_concurrency` per tablespace on systems with `posix_fadvise`; only bitmap heap scans use it.

## Connects To
- **Ch 17**: statistics (correlation, n_distinct, MCV) feed the selectivity and correlation used here.
- **Ch 6**: vacuum maintains the visibility map that decides index-only scan cost.
- **Ch 18**: sequential scans and the parallel execution model behind parallel index and bitmap scans.
- **Ch 19**: access method properties (INDEX SCAN, BITMAP SCAN, RETURNABLE) that gate each scan mode.
- **Ch 21**: index scans as the inner side of parameterized nested loops.
- **Ch 23**: index scans supplying sorted input to merge joins.
