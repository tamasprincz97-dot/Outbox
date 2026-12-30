# Patterns: Relational Database Index Design and the Optimizers

## Basic Question check
**When to use**: Every SELECT, from specification on.
**How**: Does an existing or planned index hold every WHERE column? If not, append the missing predicate columns to an existing index (semifat); if too slow at worst input, append the SELECT columns (fat); then candidates A and B. Joins: the BJQ.
**Trade-offs**: A yes guarantees only screening; a full index scan can still pass. (Ch 5, Ch 16)

## Candidate A and B derivation
**When to use**: Semifat and fat are not adequate, or to know the target.
**How**: A: equal-predicate columns (not difficult, any order), then the most selective range column, then ORDER BY columns (skip those picked), then the remaining SELECT columns with nonvolatile ones first. If A needs no sort it is three-star; else B: equal-predicate columns, ORDER BY columns, remaining columns. QUBE both.
**Trade-offs**: A keeps the thin slice but sorts and materializes the whole result; B avoids the sort but scans a thicker slice. B for screen-at-a-time programs, A when all rows are fetched. (Ch 4)

## QUBE estimate
**When to use**: Before and during program design, and to choose between candidates.
**How**: Note matching, screening and sort-avoidance columns. Count TR (one per slice entry, one per nonadjacent table row), TS (each next slice row), F (accepted FETCHes). LRT = TR × 10 ms + TS × 0.01 ms + F × 0.1 ms. Ignore nonleaf pages, assume perfect order, count skip-sequential as random. Report one significant digit.
**Trade-offs**: Pessimistic upper bound with occasional false alarms; optimistic about order. (Ch 5, Ch 15)

## Measuring an index instead of estimating
**When to use**: An estimate is in doubt and a production-like database exists.
**How**: Create one index at a time; warm up with a few typical inputs, then measure the worst input. Check 10 ms and 40 MB/s with cold caches: a never-true full scan of 1,000,000 400-byte rows and a 1000-row slice with 1000 table reads should each take about 10 s.
**Trade-offs**: Cold pools and repeated inputs both distort results. (Ch 5, Ch 6)

## Filter factor pitfall check
**When to use**: For screen-at-a-time cursors.
**How**: If there is no sort, the transaction responds after the first screen, and not all predicate columns are matching, QUBE both the largest result and the empty or nearly empty result and take the worse.
**Trade-offs**: When the pitfall applies, the first star matters more than the second. (Ch 6, Ch 8)

## Multiple thin slices for two ranges
**When to use**: Two range predicates and a large thick slice.
**How**: Keep a trigger-maintained table of distinct first-column values; open one cursor per value with an equal predicate on it (MC = 2). Oracle skip scan does this itself.
**Trade-offs**: Each slice costs a random touch: 50 slices (0.5 s) lose to a 10,000-row slice (0.1 s), beat a 10,000,000-row one (100 s). Integrity risk; use only with a quantified need. (Ch 6, Ch 13)

## Splitting IN lists with UNION ALL
**When to use**: Several IN predicates, only one matching.
**How**: Put the most selective IN column in step 1 of candidate A; for more matching columns, one SELECT per value of another IN list, combined with UNION ALL.
**Trade-offs**: IN columns in step 1 of candidate B bring the sort back. (Ch 6)

## Cursor splitting for OR and browse repositioning
**When to use**: A browse-repositioning cursor whose OR leaves no BT predicates.
**How**: Cursor A with the equal-and-greater predicate; when it runs out before a screen is full, cursor B with the range. Save the last key values. If the whole result is fetched, UNION works too.
**Trade-offs**: Needs application code; UNION ALL with ORDER BY probably sorts. (Ch 14)

## Join design against an assumed access order
**When to use**: Any join, before indexing.
**How**: Write down method and order: NLJ outer = lowest NLR; check ORDER BY, small tables, clustering; avoid Cartesian joins outside star joins. Index as for single-table cursors in that order: the inner table gets a fat index starting with the join column; an MS outer input gets the join column right after its equal-predicate columns. Ask the BJQ.
**Trade-offs**: Each access order needs its own indexes; indexing join columns alone makes NLJ possible, not fast. (Ch 8)

## Merge scan / hash join with ideal indexes
**When to use**: The BJQ fails and inner random touches make NLJ too slow.
**How**: Give each input a fat index with a thin slice; cost scans as usual plus 2 × (rows1 + rows2) × 0.01 ms for sort and merge, leaving out a sort term when an input arrives in join order.
**Trade-offs**: Often more CPU than a BJQ-satisfying NLJ; hash probe CPU depends on CPU cache fit. (Ch 8, Ch 15)

## Downward and upward denormalization
**When to use**: Ideal indexes for NLJ and MS/HJ are not enough.
**How**: Downward: copy the parent's predicate column into the child's index. Upward: a parent summary column lets the NLJ skip parents without qualifying children; prefer a high-water mark, raised on insert, lowered by periodic refresh.
**Trade-offs**: Downward: a parent change moves many index rows (1000 invoices: 2000 random touches, up to 20 s). Upward: I/O on every write (an issue above about 10 per second). Both trade integrity for speed. (Ch 8)

## Star join with fact table last
**When to use**: A fact table far larger than its dimensions.
**How**: Build the Cartesian product of qualifying dimension keys, sort it into fact index order, probe through a fat index starting with the most selective FK (one per dimension FK); summary tables for huge results.
**Trade-offs**: Fat fact indexes can outgrow the table and need 30–40% leaf free space; unpredictable FFs can explode the product. (Ch 9)

## Index ORing instead of a full scan
**When to use**: OR of predicates on different columns.
**How**: Give each OR operand an index so pointers from short slices can be merged; check EXPLAIN for multiple index access.
**Trade-offs**: Not index only; ORDER BY needs a sort. Replace harmful ORs with UNION or a split cursor. (Ch 10)

## Free space and reorganization sizing
**When to use**: Designing an index on a table with random inserts.
**How**: X = new rows per leaf page after reorganization; aim for X = 5. Probability a page is not split = BINOMDIST(X, Y, 1/Z, TRUE). LPSR reaches 1% at F ≈ 33% for X = 5. Short rows: P = 10%, reorganize at 5% growth (or P = 20%, G = 12%). Medium rows: P = 5 × row length / page size, G = 33 × P / (100 − P). Long rows: X ≥ 2, read F from the model, or leave empty pages. Ever-increasing keys: no free space. Interval = G / growth rate.
**Trade-offs**: Free space slows sequential reads; hot spots need tailored schedules or a resident index. (Ch 11)

## Weekly split report
**When to use**: Production indexes not covered by prediction.
**How**: List indexes with LPSR or LLPSR above 1%; confirm with exception reports showing many random index reads; reorganize proven suspects; compare LPSR growth with inserts to spot hot spots.
**Trade-offs**: High LPSR is irrelevant for single-row access. (Ch 11)

## LRT-level spike report
**When to use**: From test onward, at the first production peak hour and at least weekly.
**How**: Record each exceptional transaction with its LRT components (SQL CPU, sync reads, prefetch wait, lock wait), pages, calls and dominant module. Classify (promising or unpromising culprit, victim), rank by tuning potential, QUBE current, semifat and fat with the worst input.
**Trade-offs**: Trace overhead up to 20% for FETCH-heavy batch; measure for hours. (Ch 7, Ch 16)

## Call-level exception filter
**When to use**: When LRT-level monitoring is not available.
**How**: Keep calls with ET > 200 ms; of those, ET/PR < 10 ms (not a victim); of those, PR/F > 5 (probable promising culprit). Analyse with BQ/BJQ, then EXPLAIN.
**Trade-offs**: Misses fast calls run in loops. (Ch 7)

## Helping a wrong optimizer
**When to use**: A suitable index exists, service time dominates, and the path is wrong.
**How**: In order: improve the index; collect consistent partial-key cardinalities; optimize every time with actual values only for skew; hints; redundant predicates; never falsified statistics in production. Order a new index's columns so other statements cannot misuse it.
**Trade-offs**: Optimize-the-first-time can freeze a bad path from atypical first values. (Ch 14)

## CQUBE calibration
**When to use**: Before CPU-based decisions on a new platform.
**How**: TS from never-true full scans of long- and short-row tables; TR from CPU before and after a fat index removes random touches; F from all-accepted minus all-rejected scans; RS from a SELECT with and without ORDER BY.
**Trade-offs**: Random-touch CPU varies more than tenfold; decide with ranges. (Ch 15)

## Nine-step index design process
**When to use**: A new application.
**How**: Version 0 indexes; QUBE heavy programs against ideal indexes and fix table design; obvious indexes; cap indexes on very volatile tables; worst-input QUBE per program (alarm e.g. 2 s); BQ/BJQ on written SQL; EXPLAIN review of full scans before production; spike reports at the first peak hour, then weekly.
**Trade-offs**: Costs 1–2 weeks of education per developer; one 50/50 specialist per 5–10 developers. (Ch 16)
