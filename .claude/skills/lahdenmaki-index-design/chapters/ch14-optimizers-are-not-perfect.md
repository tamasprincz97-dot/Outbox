# Chapter 14: Optimizers Are Not Perfect
*Relational Database Index Design and the Optimizers, pages 262–283*

## Core Idea
When a SELECT is slow despite suitable indexes and service time (not queuing) dominates, the optimizer either did not see the best access path (difficult predicates, non-BT ORs, unnecessary sorts) or saw it but misestimated filter factors. The most robust fix is usually to make the best index so good that a cost-based optimizer cannot resist it, and to give the optimizer cardinalities of all partial index keys.

## Frameworks and Mechanisms

### What the optimizer works from
- It chooses without running queries, only from statistics: cardinality, second largest and smallest value, N most common values with frequencies, histograms with N bars. Many are optional. It validates a little at run time (e.g. turning on sequential prefetch after seeing the access pattern).
- Cost is mostly a predicted local response time: a weighted sum of CPU and synchronous I/O, from formulas with tens of variables (QUBE uses two: TR and TS), possibly including processor and disk speeds and buffer pool size.
- Key decisions: index(es), matching and screening columns, prefetch; for joins also join method and table access order.
- Two problems to live with: (1) optimizers do not always see the best alternative; (2) their cost estimates may be very wrong.

### Problem 1: the best alternative is not seen
- **Difficult predicates** (cannot define the slice; SQL Server: nonsearch arguments; Oracle books: index suppression; DB2 for z/OS: nonindexable). Keep a pitfall list per optimizer version with circumventions.
- **Really difficult predicates** cannot even be screened in the index, so the table row is read although the columns are in the index (DB2 for z/OS: stage 2). Classic case: `:hv BETWEEN COL1 AND COL2`; rewrite as `COL1 <= :hv AND COL2 >= :hv` unless the optimizer transforms it.
- **Non-BT predicates**: with OR, a predicate cannot reject a row when false, so it can define a slice only via multiple index access. With only ANDs every predicate is BT. `WHERE P1 AND P2 AND (P3 OR P4)` still gets MC = 2 from P1, P2.
  - Browse-repositioning cursor `(LNAME = :LNAMEPREV AND CNO > :CNOPREV) OR (LNAME > :LNAMEPREV AND LNAME <= :LNAMEMAX) ORDER BY LNAME, CNO` with index (LNAME, CNO, FNAME): ideal is MC = 2, index only, no sort (TR = 1, TS = 19). With no BT predicates the optimizer must choose a full index scan (MC = 0) or multiple index access, which collects pointers (not index only) and materializes the whole result (1000 result rows = 1000 unnecessary random table touches).
  - Fix: split the cursor. CURSOR A: `LNAME = :LNAMEPREV AND CNO > :CNOPREV` (MC = 2, index only, no sort); if it runs out before 20 rows, close it and open CURSOR B: `LNAME > :LNAMEPREV AND LNAME <= :LNAMEMAX` (MC = 1, index only, no sort). Save the last LNAME, CNO for the next transaction. LRT = 1 × 10 ms + 19 × 0.01 ms = 10 ms. UNION ALL would probably add a sort for ORDER BY; omitting ORDER BY is risky.
  - When the whole result is fetched in one transaction, replacing OR by UNION works and makes ideal indexes easy to derive (large men: `SEX = 'M' AND WEIGHT > 90` UNION `SEX = 'M' AND HEIGHT > 190`).
  - Optimizers learn simple rewrites like `COLX = :hv1 OR COLX = :hv2` to `COLX IN (:hv1, :hv2)`; cursor splitting needs application code.
- **Unnecessary sorts** (DB2 for z/OS V7 pitfalls): UNION with ORDER BY always sorts; a join with ORDER BY sorts if the ORDER BY column is not in the outermost table. Dropping ORDER BY assumes the DBA will always notice an access path change. Safest: split the cursor; compromise: fat or ideal indexes so materializing the whole result is fast enough.
- **Unnecessary table touches**: some products skip index-only access with literals or functions in the select list, or (Oracle) when the result might involve nulls (`WHERE name > ''` helps). An unexpected EXPLAIN often means the path was seen but misestimated.

### Problem 2: cost estimates are very wrong
- **Range predicates with host variables** (`COL1 > :COL1`): without values at execution the optimizer uses a default FF, constant (e.g. 1/3) or cardinality-dependent (DB2 for z/OS V7: smaller for higher cardinality). Optimize-on-first-execution with stored plan is better than defaults but unpredictable if first values are atypical.
- **Equal predicates** get 1/CARD (correct on average) but the worst input can be far worse (CARD 10: assumed 10%, worst 50%).
- **Skewed distribution**: with `SEX = :SEX` the optimizer assumes 1/cardinality = 0.5 and picks a full table scan even if 99.9% are men. If the index exists only to find exceptions, use a literal (`SEX = 'F'` gets 0.1%). If both values are queried: two SELECTs with literals chosen by the program, or a statement pool with literals kept distinct (Oracle CURSOR_SHARING: FORCE shares one plan across literals, EXACT gives a plan per literal, SIMILAR examines statistics and may use different plans). So "Do not create an index for a column with a low cardinality" is a myth.
- Saved-access-path pools matter for packages (SAP, Peoplesoft): several gigabytes hold about a million access paths; without reuse every SELECT pays for cost estimation.
- **Correlated columns** (`MAKE = :MAKE AND MODEL = :MODEL`): a good estimate needs CARD(MAKE, MODEL). Collected on request for leading index columns (DB2 for z/OS) or automatically (SQL Server 2000 "density"). Otherwise the optimizer assumes `1 / CARD(MAKE) × 1 / CARD(MODEL)`, or a default cardinality (e.g. 25), or interpolates between CARD(first column) and CARD(full key) (e.g. 50 and 2000 give 1025).
- **Partial index keys**: by default the optimizer often knows only CARD(first column) and CARD(full key), and interpolates for anything in between.
- **I/O cost formulas**: the optimizer needs coefficients (e.g. 10 ms per random read, 40 MB/s sequential). Sequential speed varies from 2 MB/s (old) to 80 MB/s. Approaches: fixed coefficients per version (DB2 for z/OS, SQL Server 2000); external parameters (DB2 UDB for LUW); measured and stored in System Statistics (Oracle 10g). If it assumes 4 MB/s while actual is 40 MB/s, a 400-MB table scan is estimated at 100 s versus 10 s actual, and the break-even between a full table scan and a nonfat nonclustering index moves from the actual FF = 0.1% (1000 random reads) to FF = 1% (10,000 random reads).
- **Pool and cache**: optimizers appear to assume only the root page stays in memory, so they may reject the right (often fat) index because it has one more level. You can add to the QUBE a cheap random touch of 0.1 ms for pages known to stay in the pool.
- **CPU estimates**: instructions × processor coefficient, made inaccurate by high-speed CPU cache misses, which grow with SQL complexity and contention (CPU longer at peak than in stand-alone benchmarks).
- Cost is not response time: 3 s with 100,000 parallel asynchronous pages and 2 s CPU is a poor choice over 5 s with 1000 synchronous pages and 0.1 s CPU when 1000 users run concurrently.

### Helping the optimizer (in order of preference)
1. **Modify indexes**: make the right index more attractive or the wrong one unattractive. Often the best approach.
2. **Optimize every time with actual values**: only when the best path depends on input values (skew). CPU overhead is too high for operational applications otherwise. DB2 for z/OS: bind with `REOPT(VARS)`. Oracle: separate literal SELECTs, CURSOR_SHARING EXACT or SIMILAR. Possibly dynamic SQL with caching disabled. Needs histograms or TOP/BOTTOM N. Do not confuse with optimize-the-first-time (Oracle 9i bind variable peeking, DB2 for z/OS V8 `REOPT(FIRST)`): a first execution for men fixes a full table scan forever.
3. **Access path hints**: when the best path is independent of input; the optimizer skips cost estimation if it can build the hinted path. Kinds: specific, restrictive, informative. Oracle has more than 100 (e.g. `ORDERED`, `LEADING`, `FULL`, `INDEX`, `INDEX_FFS` for a fast full index scan in physical, not key, order, `USE_NL`, `USE_HASH`, `USE_MERGE`, `CARDINALITY`); SQL Server 2000 a few (`OPTION(FAST 20)`, `INDEX =`, HASH, MERGE, LOOP, FORCE ORDER); DB2 for z/OS edits PLAN_TABLE and rebinds (good for fast fallback and for packages without source changes, but cannot add matching columns a difficult predicate prevents); DB2 for LUW V8 has none. For unchangeable SQL: views with hints or Oracle stored outlines.
4. **Redundant predicates** (dirty): `WHERE (A < :A OR 0 = 1) AND C = :C` makes A non-BT so index A has no matching columns. Risks: a future optimizer removes it; A gets only one matching column if later added to index C; maintainability.
5. **Falsifying statistics** (most risky): affects many SQL calls; legitimate only to make test databases mimic production.

### Do optimizer problems affect index design?
A qualified no. A really good index wins; when poor FF estimates pick the wrong index, make the good index better. The qualification: a new index can be wrongly picked up by another statement that was fine before; monitor after adding an index. The risk is smaller when adding columns to an existing index. Specific hints on every call would avoid it but are tedious, risky and forfeit the side benefit that one index improvement speeds many calls. Cardinalities of partial keys help equal predicates even with host variables, e.g. index (A,B,C) and `WHERE A = :A AND B = :B`.

## Key Concepts
- **Really difficult predicate (stage 2)**: cannot even be screened in the index.
- **Default filter factor**: FF assumed when the host variable value is unknown.
- **Partial index key cardinality**: CARD of the first N index columns, e.g. CARD(MAKE, MODEL).

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Split-cursor LRT | 1 × 10 ms + 19 × 0.01 ms = 10 ms | 266 |
| Covering index success across 8 DBMSs | 6/8 | 268 |
| Constant default range FF | 1/3 | 269 |
| Host-variable FF on SEX | 1/cardinality = 0.5 | 271 |
| Uncorrelated assumption | 1 / CARD (MAKE) × 1 / CARD (MODEL) | 272 |
| Interpolated CARD(MAKE,MODEL) | 1025 (the average of 50 and 2000) | 272 |
| Access path pool | space for a million access paths | 272 |
| Touches via new index | 0.002 × 2,000,000 = 4000 | 275 |
| Sequential speed range | 2 MB/s for really old disk servers and 80 MB/s | 277 |
| Wrong break-even (4 vs 40 MB/s) | FF = 1% (10,000 random reads) | 277 |
| Cheap random touch (pool hit) | 0.1 ms | 277 |

## Diagnostics and Procedures
**Slow SELECT despite suitable indexes:** confirm service time dominates; check EXPLAIN against the pitfall list (difficult or stage 2 predicates, non-BT ORs, UNION or join ORDER BY sorts, literals or nullable columns blocking index only); else compare optimizer FFs with actual and worst-input FFs; fix by improving the index, then consistent partial-key cardinalities, then optimize-every-time (skew only), then hints.

## Worked Example
Cautionary tale of partial index keys. SALES has 2,000,000 rows and primary key index (C1, ..., C9). SQLA `WHERE C1 = :C1 AND C3 = :C3 AND C10 = :C10` used the primary key with MC = 1 and a thick slice; new index (C1, C3, C10) gave MC = 3 and fixed it. Then a reporting tool's SQLB `WHERE C1 = ... AND C8 = :C8` (eight equal predicates) switched from the primary key (MC = 8) to the new index (MC = 2) and became very slow.
- Actual: CARD(C1,C3) = 500, so 0.2% FF, 4000 index + 4000 table touches via the new index; CARD(C1..C8) = 20,000, so only 100 + 100 via the primary key.
- Optimizer estimates (interpolating from first-column and full-key cardinality): CARD(C1,C3) 20,000 and CARD(C1..C8) 500,000, so the new index looked as selective as the old.
- Fix: make the new index (C10, C1, C3). SQLB has no matching columns on it and keeps the primary key; SQLA still gets MC = 3. Also: collect cardinality of all partial keys; partial optional statistics can be worse than none (a case where knowing CARD(CNO) = 5,000,000 but defaulting CARD(CNAME) to 25 chose the wrong index).

## Anti-patterns
- **Omitting ORDER BY because rows happen to come in order**: breaks silently when the access path changes.
- **Collecting optional statistics for only some columns**: inconsistent knowledge can be worse than consistent defaults.
- **Falsifying statistics**: a recovery restored correct index levels and a critical transaction ran slowly for hours.

## Key Takeaways
1. Make the best index even better; a really good index is hard for a cost-based optimizer to resist.
2. Split cursors to remove ORs and unnecessary sorts in browse and repositioning logic.
3. Collect cardinalities of all partial index keys, consistently.
4. Watch for a new index being picked up by an unrelated statement; choose its column order to avoid that.

## Connects To
- **Ch 11**: high LPSR, the other cause of many random index reads.
- **Ch 15**: QUBE assumptions and pool hits.
