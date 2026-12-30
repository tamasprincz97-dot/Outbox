# Chapter 23: Sorting and Merging
*PostgreSQL 14 Internals, pages 387–407*

## Core Idea
A merge join walks two inputs sorted on the join key in one pass with almost no memory and returns sorted output; its price is getting sorted input, either free from an index or from a Sort node whose method (quicksort, top-N heapsort, external merge, incremental sort) depends on `work_mem` and LIMIT.

## Mechanisms

### Merge join
- Inputs must be sorted by the join key: either pre-sorted by an index scan or sorted by the executor first. Output keeps that order, so the planner prefers it when ORDER BY matches, and a merge join's output can feed another merge join without re-sorting.
- Algorithm: two pointers start at the first rows of the outer and inner sets. If keys differ, the pointer with the smaller key advances. On a match, the pair is returned and the inner pointer advances. It stops when either set ends. To handle duplicates in the outer set, when the outer key repeats, the inner pointer returns to the first matching inner row.
- One pass over each input, no extra memory.
- Only equality conditions (equi-joins); the join key type needs a B-tree operator class.
- **Cost**:
  - Startup >= sum of child startup costs, plus the fraction of either input scanned before the first match, estimated by comparing smallest keys via histograms (`mergejoinscansel`).
  - Total = child total costs (scaled down if one input ends early, estimated by comparing maximum keys) + `cpu_operator_cost` per comparison (rows of both sets plus repeat reads caused by duplicates; repeats = join cardinality - inner cardinality) + `cpu_tuple_cost` per result row.
  - Example: `0.99` startup; `139110.29 + 570972.46 + 0.01 * 8391852 + 0.0025 * (2949857 + 8391852) = 822355.54`.
- **Parallel mode (v. 9.6)**: no parallel flavour, but usable in parallel plans: workers split the outer set; each reads the whole inner set. Full and right merge joins are not allowed in parallel plans.
- **Join types**: all types are supported, but full and right joins need merge-compatible conditions ("outer-column equals inner-column" or "column equals constant"); inner and left joins can just filter on other conditions. Inner and left merge joins preserve sort order; full and right do not (NULLs wedge in), so the planner adds a Sort. A full join with an extra non-mergeable condition (`AND tf.amount > 0`) can only be a hash join, used even with `enable_hashjoin` off.

### Sort node
- Used for merge join inputs, ORDER BY, and window functions (`WindowAgg` over `Sort`). The sort component (`tuplesort.c`) picks the algorithm by available memory and other factors.

### Quicksort
- Used when the data fits `work_mem`.
- **Cost**: O(n log2 n) comparisons, each at 2 x `cpu_operator_cost`. Startup = child total + all comparisons (everything is sorted before the first row). Total adds `cpu_operator_cost` per returned row (not `cpu_tuple_cost`, since Sort overhead per row is small). Example: 104 rows: `4.04 + 0.0025 * 2 * 104 * log2(104) = 7.52`, total 7.78.

### Top-N heapsort
- Used with LIMIT when sorting cuts the rows at least by half, or when the input does not fit memory but the output does.
- Keeps a heap of k rows; each new row is added and the extreme removed; at the end the heap holds the k answers.
- **Cost**: complexity O(n log2 k), but each operation is costlier than in quicksort, so the formula uses n log2 2k: `21.39 + 0.0025 * 2 * 1339 * log2(200) = 72.57`, total 72.82.

### External merge sort
- When the data does not fit, scanned rows are quicksorted in memory and written to a temporary file; this repeats until all data is in pre-sorted files ("runs"). The files are then merged (more than two at a time), needing room for about one row per file; reads go in batches of 32 pages.
- Files merged per iteration ("merge order") depend on memory, never fewer than 6 and at most 500. If they cannot all be merged at once, multiple passes write intermediate files, each adding I/O; more memory means fewer passes. The final merge is deferred and done on the fly as the parent pulls rows. Temporary file management is the "tape" component (`logtape.c`).
- **Cost**: same comparisons as quicksort plus I/O: all data written and read once per pass, assumed 3/4 sequential and 1/4 random: `(seq_page_cost * 0.75 + random_page_cost * 0.25) * 2 * pages * passes`. Pages depend on row count and the columns in the query (2309 estimated vs 2624 table pages). Example: startup 31883.96, total 32421.13.

### Incremental sort (v. 13)
- If input is already sorted by the first m of n keys, split it into groups with equal leading keys and sort each group by the remaining keys. Uses less memory and returns rows after the first group.
- Large groups are sorted by the remaining keys (`Pre-sorted Groups`); small groups are combined and fully sorted (`Full-sort Groups`) to cut per-call overhead.
- Also usable for window functions since v. 14.
- **Cost**: based on expected number of groups (`estimate_num_groups`) and the cost of sorting an average group. Startup = sorting the first group; total = all groups.

### Parallel sort and Gather Merge (v. 10)
- Workers sort their shares, but `Gather` loses order; `Gather Merge` keeps it by merging worker outputs through a binary heap, row by row, for a small fixed number of sources.
- **Cost**: startup = child startup + `parallel_setup_cost` + heap build n log2 n comparisons (n = processes) at 2 x `cpu_operator_cost`. Total adds `parallel_tuple_cost` x 1.05 per row transferred (5% for waits) + per row log2 n comparisons at 2 x `cpu_operator_cost` + `cpu_operator_cost`. Example (3 processes, 674 rows): startup 123399.61, total 123478.26.

### Grouping and distinct by sorting
- `Unique` removes duplicates from sorted input; `GroupAggregate` aggregates sorted input (`Partial GroupAggregate` / `Finalize GroupAggregate` in parallel plans). A common parallel shape: `Partial HashAggregate` in workers, small `Sort`, `Gather Merge`, `Finalize GroupAggregate`.
- `MixedAggregate` (v. 10) combines hashing and sorting for GROUPING SETS, CUBE, ROLLUP: it groups the sorted input by one key, simultaneously re-sorts for a second key and fills a hash table for a third, then processes each.

### Comparison of join methods
- **Nested loop**: no prerequisites, first rows immediately, only method that need not read the whole inner set (with an index), supports any condition (but not full joins). Best for short OLTP queries. Cartesian products are quadratic, but with indexed inner access the cost usually grows linearly with a high coefficient. Memoize (v. 14) can let it beat a hash join.
- **Hash join**: best for large sets; linear with enough RAM; typical in OLAP with seq scans. Bad for response time (builds the full table first). Equi-joins only; key type must be hashable.
- **Merge join**: good for OLTP and OLAP; linear, little memory, no preprocessing if input is already sorted (cheapest via index scans, which for large sets are efficient only with minimal heap access). If sorting is needed (O(n log2 n), memory-hungry), a hash join is almost always cheaper unless sorted output is required. Symmetric: no dependence on choosing inner and outer correctly. Equi-joins only; B-tree operator class required.
- With large `work_mem` hash join usually wins; with temporary files, merge join beats it. Both hash join and sort+merge show a cost "step" where memory runs out and temp files start.

## Key Concepts
- **Merge Cond**: equality condition the merge join walks.
- **Sort Method**: `quicksort`, `top-N heapsort`, `external merge` in EXPLAIN ANALYZE, with `Memory` or `Disk`.
- **Run / merge order**: a pre-sorted temp file / number of runs merged at once.
- **Presorted Key**: leading keys already ordered in an incremental sort.
- **Gather Merge**: order-preserving gather of sorted worker outputs.
- **Unique / GroupAggregate / MixedAggregate**: sort-based distinct, aggregation, and mixed grouping sets.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `work_mem` | 4MB | Quicksort vs external merge; merge order |
| `cpu_operator_cost` | 0.0025 | Per comparison (doubled for sort comparisons); per sorted row returned |
| `cpu_tuple_cost` | 0.01 | Per merge join result row |
| `parallel_setup_cost` | 1000 | Launching workers for Gather Merge |
| `parallel_tuple_cost` | 0.1 | Per row passed to the leader (x 1.05 in Gather Merge) |
| `log_temp_files` | -1 (see Ch 22) | Log temp files from external sorts |

## Diagnostics
- `EXPLAIN (analyze, buffers, costs off, timing off, summary off)` on a Sort: `Sort Method: external merge Disk: 17136kB` with `Buffers: temp read=2142 written=2150` means the sort spilled; `quicksort Memory: 52kB` means it fit; `top-N heapsort` confirms LIMIT was pushed into the sort.
- Incremental sort: `Presorted Key`, `Full-sort Groups`, `Pre-sorted Groups`, each with `Sort Method`, `Average Memory`, `Peak Memory`.
- Parallel sort: per-worker `Worker N: Sort Method ...` lines under the Sort node.
- `enable_hashjoin = off` (session only) to compare a merge join plan's cost.

## Worked Example
`flights JOIN airports_data ON departure_airport = airport_code ORDER BY airport_code` with EXPLAIN ANALYZE: Merge Join over two Sorts. The 214867-row flights input shows `Sort Method: external merge Disk: 17136kB`; the 104-row airports input shows `quicksort Memory: 52kB`. One plan, two sort methods: the default 4MB `work_mem` holds the small set but not the large one.

## Anti-patterns
- **Sorting large sets just to merge-join them when order is not needed**: a hash join is almost always cheaper.
- **Full/right merge joins expecting sorted output**: order is lost; a Sort is added.
- **Low work_mem for big ORDER BY**: external merge writes and reads all data once per pass; more memory, fewer passes.
- **Assuming Gather preserves order**: only Gather Merge does.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- `ORDER BY id LIMIT n` on a claim query should come from an index scan in key order (no Sort); if a Sort appears, `top-N heapsort` over the whole backlog means every pending row is read before the batch is returned.
- An index on (status or partition key, id) can let an `ORDER BY` with an equality prefix avoid sorting, or at least use an incremental sort.
- Watch `Sort Method: external merge` in retention or replay queries over large outbox ranges; it is the sign `work_mem` is too low for that query.
- For short batch claims, nested loop with indexes is the expected join method; merge and hash joins belong to bulk operations.

## Key Takeaways
1. Merge join is cheap only when inputs arrive sorted from indexes; otherwise prefer a hash join unless output order is required.
2. Read `Sort Method` and `Memory`/`Disk` in EXPLAIN ANALYZE; `external merge` means temp files.
3. Use LIMIT to enable top-N heapsort; it needs memory only for k rows.
4. Provide an index on leading ORDER BY keys to enable incremental sort (v. 13).
5. Use BUFFERS to see temp read/written for sorts.
6. Choose join method by size and latency: nested loop for small OLTP, hash for large unsorted, merge for sorted or memory-constrained.

## Connects To
- **Ch 20**: index scans that supply sorted input.
- **Ch 21**: nested loop, the other side of the join comparison.
- **Ch 22**: hash join and HashAggregate alternatives; temp file parameters.
- **Ch 17**: histograms used for merge join start/end estimates; group-count estimates.
- **Ch 18**: parallel plans, Gather and its costs.
