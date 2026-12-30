# Chapter 21: Nested Loop
*PostgreSQL 14 Internals, pages 350–366*

## Core Idea
A nested loop scans the inner set once per outer row, so it is cheap exactly when the outer set is small and the inner set can be reached by index (a parameterized join) or served from a cache (Materialize, Memoize); it is the only join method that handles any join condition and returns the first row immediately.

## Mechanisms

### Join types and methods
- Logical joins: inner (equi-join when keys must be equal; CROSS JOIN is an inner join with a true condition), left/right/full outer, semi-join (left rows with at least one match, each once) and anti-join (rows with no match). SQL has no explicit semi/anti join; `EXISTS` and `NOT EXISTS` produce them.
- Physical methods: nested loop, hash join, merge join. Each has flavours per join type; nested loop supports inner (`Nested Loop`), left (`Nested Loop Left Join`), semi and anti joins, but not right or full joins.

### Basic nested loop
- The outer loop walks every row of the outer set; for each, the inner set is scanned for matches, and each match is returned at once.
- The inner set is accessed as many times as there are outer rows, so efficiency depends on: outer cardinality, an efficient access method for the inner set, and repeated access to the same inner rows.
- In the plan, the upper child is the outer set, the lower child is the inner set.

### Cartesian product and Materialize
- A nested loop is the most efficient way to compute a Cartesian product.
- `Materialize` stores the rows its child returns (in memory up to `work_mem`, then spills to a temporary file) and serves repeat scans without calling the child.
- If an equality to a constant links both sides, the planner substitutes the constant into both conditions (equivalence classes), turning the equi-join into a Cartesian product of two filtered sets.
- **Cardinality** of a Cartesian product = product of cardinalities.
- **Cost**: startup = sum of child startup costs. Total = outer total + first full inner fetch + (N - 1) x rescan cost of inner + `cpu_tuple_cost` per output row. The rescan cost of Materialize is not shown in the plan (0.0125 per rescan in the example): `1.09 + (1.14 + 8 * 0.0125) + 45 * 0.01 = 2.78`.

### Parameterized joins
- The nested loop passes a value from the current outer row as a parameter into the inner node, which sees `ticket_no = constant` (shown as `Index Cond: (ticket_no = t.ticket_no)`).
- **Join cardinality** = outer x inner x join selectivity. Rows with NULL join keys are excluded.
  - With a foreign key, selectivity = 1 / rows of the referenced table (each child row has exactly one parent).
  - Without one, for an equi-join under uniform distribution: `min(1/nd1, 1/nd2)` using `n_distinct` of both join keys. MCV lists on both sides refine this; histograms are not used.
  - Foreign keys make join estimates more accurate, especially for composite join keys, which are otherwise often heavily underestimated.
- **Cost**: each inner rescan costs the same as the first scan: `12.46 + 2 * 16.57 + 6 * 0.01 = 45.66` (plan 45.68).
- In `EXPLAIN ANALYZE`, inner `actual rows` and time are per-loop averages; multiply by `loops` for totals.

### Memoize (v. 14)
- Caches the inner rows per parameter value when the inner set is rescanned with repeated values. Unlike Materialize, it keeps rows separately per parameter value and never spills to disk (spilling would defeat caching).
- Memory = `work_mem` x `hash_mem_multiplier`. Rows are stored in a hash table with open addressing; the key (`Cache Key`) is the parameter value(s).
- Keys form an LRU-like list with a hot and a cold end. A hit returns cached rows without calling the child and moves the key to the hot end; a miss pulls rows from the child, caches them and makes the key hot. When memory is full, rows of cold keys are evicted. A key whose rows alone exceed memory is skipped (counted as an overflow).
- **Cost**: the Memoize cost shown in the plan is only the child cost + `cpu_tuple_cost`; the real benefit is in the rescan cost, computed from the expected number of distinct parameter values (`estimate_num_groups`) and the cache size: expected hits lower it, expected evictions raise it. Memoize is chosen only when cheaper than the child.

### Outer joins
- `Nested Loop Left Join`; may be non-parameterized, with identical inner scans behind Materialize and a `Join Filter`.
- Cardinality: computed as for an inner join, then the larger of that and the outer cardinality is taken. An outer join never reduces row count.
- Inner and outer joins can yield different plans and filters for the same tables.
- Right and full joins are not supported: the outer set is scanned in full but the inner set may be read only partially via index, so unmatched inner rows cannot be found.

### Anti- and semi-joins
- For each outer row it is enough to find one inner match: the anti-join drops the row and exits the inner loop; the semi-join keeps the row and exits.
- `NOT EXISTS` and `LEFT JOIN ... WHERE inner.key IS NULL` yield the same `Nested Loop Anti Join` plan; `EXISTS` yields `Nested Loop Semi Join`.
- Cardinality: semi-join selectivity is estimated as usual but with inner cardinality taken as one; anti-join selectivity = 1 - that.
- Cost accounts for stopping at the first match, though the inner node still shows its full row estimate (rows=149 while `actual rows=1`).

### Non-equi-joins
- Nested loop accepts any condition. If the inner set is an indexed table and the operator belongs to the index's operator class, the inner access is efficient; otherwise it is a filtered Cartesian product (`Join Filter` over `Materialize`).

### Parallel mode (v. 9.6)
- Only the outer set is processed in parallel (workers split its scan); each worker searches the inner set itself, sequentially.
- A sequential nested loop at the top is fine when its outer set is a single row by unique key, even with a large inner set produced by a parallel subplan under `Gather`.

## Key Concepts
- **Outer / inner set**: the scanned-once driving set (upper child) and the repeatedly accessed set (lower child).
- **Parameterized join**: the inner node receives the outer row's key as a parameter, enabling index access per outer row.
- **Join selectivity**: fraction of the Cartesian product that survives the join condition.
- **Materialize**: caches all child rows for rescans; spills past `work_mem`.
- **Memoize**: per-parameter hash cache of inner rows with eviction; never spills.
- **Join Filter**: condition evaluated on joined pairs rather than in the inner scan.
- **Semi-join / anti-join**: keep outer rows with at least one / no inner match; stop at the first match.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `work_mem` | 4MB | Materialize in-memory limit before spilling; base of Memoize cache size |
| `hash_mem_multiplier` | 1.0 | Multiplies `work_mem` for the Memoize hash table |
| `enable_memoize` | on | Allow the planner to use Memoize |
| `cpu_tuple_cost` | 0.01 | Per output row of the join; added to Memoize's displayed cost |
| `enable_mergejoin` | (not stated in this chapter) | Used in the chapter to force a nested loop |

## Diagnostics
- `EXPLAIN (analyze, timing off, summary off)`: compare inner `rows` estimate with `actual rows`, and note `loops`; totals = per-loop value x loops.
- Memoize lines: `Cache Key`, `Cache Mode`, `Hits`, `Misses`, `Evictions`, `Overflows`, `Memory Usage`. Large Evictions or Overflows mean the cache is too small, often because the distinct-value estimate was wrong; then Memoize can be expensive and `SET enable_memoize = off` is the last resort.
- Check join-key distinctness: `SELECT n_distinct FROM pg_stats WHERE tablename = '...' AND attname = '...';` (negative = fraction of rows, -1 = unique).
- `Join Filter` on a nested loop means the condition is not pushed into the inner scan; expect inner rescans of all rows.

## Worked Example
`flights JOIN aircrafts_data ON aircraft_code WHERE flight_no = 'PG0003'`: 113 outer rows from a bitmap scan, inner side `Memoize` over an index scan on `aircrafts_pkey`. EXPLAIN ANALYZE shows `Memoize (actual rows=1 loops=113)`, `Hits: 112 Misses: 1 Evictions: 0 Overflows: 0 Memory Usage: 1kB`, and the inner index scan ran with `loops=1`. All flights on that route use one aircraft type, so one key is cached and 112 index probes are avoided.

## Anti-patterns
- **Nested loops over large outer sets without index access to the inner set**: cost is proportional to the product of the set sizes.
- **Relying on join estimates for composite keys without a foreign key**: selectivity is often heavily underestimated, which can wrongly favour a nested loop.
- **Reading per-loop actuals as totals**: inner node time and rows are averages per loop.
- **Trusting Memoize's displayed cost**: it is child cost + `cpu_tuple_cost`, not its real cost.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- Inbox checks written as `NOT EXISTS` or `EXISTS` against a processed-messages table become anti/semi joins that stop at the first match; with a unique index on the message id they stay cheap per outer row.
- A batch claim joined to a small type or routing lookup table may get a Memoize node; check `Hits` vs `Misses` in EXPLAIN ANALYZE.
- Declare foreign keys between outbox-related tables where they exist; they make join cardinality estimates reliable.
- For small batch sizes (tens to hundreds of rows), a parameterized nested loop with index access is the expected plan; a hash join here suggests a cardinality misestimate.

## Key Takeaways
1. Use nested loops for small outer sets with indexed inner access; check `loops` to see how many inner scans really happened.
2. Multiply per-loop actual rows and time by `loops`.
3. Define foreign keys to improve join selectivity estimates.
4. Watch Memoize `Evictions` and `Overflows`; they indicate a bad distinct-value estimate.
5. Write existence tests as EXISTS / NOT EXISTS; both forms of anti-join get the same plan.
6. Nested loop cannot do right or full joins; it is the only method for non-equality conditions.

## Connects To
- **Ch 17**: n_distinct and MCV statistics drive join selectivity.
- **Ch 20**: index scans as parameterized inner access.
- **Ch 22**: hash join, the alternative for large equi-joins; Memoize shares the hash table and `hash_mem_multiplier`.
- **Ch 23**: merge join and the comparison of all three methods.
- **Ch 18**: parallel plans and Gather.
