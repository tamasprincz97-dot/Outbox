# Chapter 3: SQL Processing
*Relational Database Index Design and the Optimizers, pages 48–65*

## Core Idea
The cost of an index access path is set by the thickness of the index slice (matching columns) and, far more, by the number of synchronous table reads, which screening columns reduce. Design with worst-case filter factors of the compound predicate as a whole, and remember that a sort materializes the whole result even if only one row is fetched.

## Frameworks and Mechanisms

### Predicates
A WHERE clause is made of simple predicates (`SEX = 'M'`, `WEIGHT > 90`, `HEIGHT > 190`) that combine into compound predicates (`WEIGHT > 90 OR HEIGHT > 190`; the whole WHERE). Predicates are the primary starting point for index design: when an index supports all predicates, the optimizer is likely to build an efficient access path.

### Index slice, matching columns, screening columns
The access path of Figure 3.1 scans a thin **index slice** sequentially and does one synchronous table read (about 10 ms) per qualifying index row unless the page is buffered. A thicker slice costs more index pages, but the real cost is the extra synchronous table reads. **Matching columns** (MC) define the slice: where to enter, where to exit. **Screening columns** are in the WHERE clause and the index but cannot narrow the slice; they still avoid table reads, because the DBMS rejects the row from the index alone.

**Predicting M and S columns (Figure 3.2).** Examine index columns from leading to trailing:
1. Does the column have at least one simple enough predicate in the WHERE clause? If yes, it is an M column. If not, this column and all remaining columns are not M columns.
2. If the predicate is a range predicate, the remaining columns are not M columns.
3. Any column after the last M column is an S column if a simple enough predicate refers to it.

Example: index (A, B, C, D), `WHERE A = :A AND B > :B AND C = :C`. A and B are matching (MC = 2), C is screening, D is unused; the table is read only for rows that satisfy all three predicates. Variants: without the B predicate, MC = 1 and C still screens; with `B = :B`, MC = 3 and the slice is very thin; without the A predicate, the slice is the whole index with B and C screening. Which predicates are "simple enough" is DBMS-specific (Ch 6).

### Experiment: does the DBMS screen?
Many product guides never mention index screening. Test it: create a table of 100,000 rows with columns A, B, C (100 distinct values each) and a long D so that only one row fits per page. Create index (A, B, C). Run `SELECT D FROM TABLE WHERE A = :A AND C = :C`, fetch all rows, and count table pages accessed.
- Close to 10 (0.01 × 0.01 × 100,000): C = :C was used for screening.
- Closer to 1000 (0.01 × 100,000): it was not.
Repeat with complex predicates to see which are too difficult for the optimizer.

### When the access path is chosen (Figure 3.3)
- **Once**: bind for static SQL; cached dynamic SQL (optimized with the host variable values of the first call, then reused).
- **Each time**: uncached dynamic SQL; static SQL with bind option REOPT(VARS) (DB2 for z/OS).
Choosing each time costs significant CPU with cost-based optimizers, but gives the optimizer the actual values: `WHERE SALARY > :SALARY` is far less transparent than `WHERE SALARY > 1,000,000`.

### Telling the optimizer how many rows will be fetched
Cost-based optimizers assume all result rows are fetched. If only the first N are needed, say so: SQL Server `OPTIONS (FAST n)`, Oracle `SELECT /*+ FIRST_ROWS(n) */` (n from Oracle 9i), DB2 for z/OS `OPTIMIZE FOR n ROWS`. These do not limit FETCH calls; SQL Server `SELECT TOP (n)` and DB2 `FETCH FIRST n ROW(S) ONLY` do. Without the hint the optimizer may pick a wrong path, perhaps a full table scan.

### Statistics
Default statistics: table rows and pages, leaf pages, cluster ratio per index, number of distinct values (cardinality) of some columns and combinations, highest and lowest (or second highest and second lowest) values. Optional: the N most common values with row counts, and histograms. Wrong access paths often come from statistics that are too limited or out of date (gathered on request, e.g. RUNSTATS in DB2 for z/OS). Many optimizers can count or sample the cardinality of index column combinations.

### Result materialization
- **Alternative 1, each FETCH materializes one row**: chosen when there is no sequence requirement (ORDER BY, GROUP BY), or when an index provides the ORDER BY sequence and the optimizer uses it the traditional way (first index row and its table row, then the second, and so on).
- **Alternative 2, early materialization**: the whole result table is built at OPEN CURSOR or the first FETCH, most commonly because the rows must be sorted (EXPLAIN shows it). FETCHes then read a temporary table that is not updated when the database changes. If the DBMS cannot read an index backwards, a descending column must be declared DESC to avoid the sort.

## Key Concepts
- **Filter factor (FF)**: number of result rows / number of source rows for a predicate; a property of the predicate and the value distribution.
- **Average filter factor**: 1 / number of distinct values (for `CITY = :CITY`).
- **Value-specific filter factor**: the FF for a given value (`CITY = 'HELSINKI'`).
- **Worst-case filter factor**: the FF of the worst input; this, not the average, decides index adequacy.
- **Cardinality**: number of distinct values of a column or column combination.
- **Index slice thickness**: total index rows × FF of the matching compound predicate; the most important thickness measure today.
- **Matching predicate**: also range delimiting predicate; a predicate simple enough to match is indexable (DB2 z/OS) or sargable (SQL Server, DB2 VM/VSE); "index suppression" in Oracle books for those that are not.
- **Stage 1 / stage 2** (DB2 z/OS): stage 2 predicates are too complex for index screening.
- **Table lookup** (SQL Server): an index access that also reads table rows; the opposite of index only.
- **Covering index**: an index that makes an index-only access path possible; the statement is a covering SELECT.
- **Access path vs execution plan**: the way data is actually accessed vs the EXPLAIN output (EXPLAIN, SHOW PLAN, EXPLAIN PLAN).
- **Selectivity ratio**: 100 × rows identified by the key / total rows; avoid it, because vendors define "selectivity" inconsistently; use the filter factor.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Synchronous table read | perhaps 10 ms per page | 50 |
| Screening experiment: screening used | close to 10 (0.01 × 0.01 × 100,000 | 53 |
| Screening experiment: screening not used | closer to 1000 (0.01 × 100,000 | 53 |
| Filter factor CITY in 1-million-row CUST | 0.2% ... 2000 rows | 56 |
| Uncorrelated compound FF | 1/500 × 1/10,000 or 1/5,000,000 | 56 |
| CITY AND BD (uncorrelated) | FF = 0.2% × 0.27% ... 5 rows | 57 |
| MAKE and MODEL (correlated) | 1/100 and 1/1000 ... perhaps as low as 1/1000 | 57 |
| Worst-case compound FF | 0.1 × 0.01 = 0.001 = 0.1% | 58 |
| Selectivity ratio of CITY for HELSINKI | 100 × 200,000/1,000,000 = 20% | 58 |
| Two matching columns slice | MC = 2, FF = 0.1% ... 1000 index rows | 59 |
| One matching column slice | MC = 1, FF = 1% ... 10,000 index rows | 60 |
| SEX-only matching on 1,000,000 rows | 0.5 × 1,000,000 rows = 500,000 rows | 59 |

## Worked Example
Table CAR, 1,000,000 rows, index (MAKE, MODEL, YEAR). For `WHERE MAKE = :MAKE AND MODEL = :MODEL ORDER BY PRICE`, both predicates match (MC = 2); the compound FF is 0.1% (strong correlation: not 1/100 × 1/1000), so the slice is 1000 index rows: thin, though not the best possible index. For `WHERE MAKE = :MAKE AND YEAR = :YEAR`, only MAKE matches (MC = 1, FF = 1%), a 10,000-row slice; YEAR can only screen. For CUST with index (SEX, HEIGHT, WEIGHT, CNO) and `SEX = 'M' AND (WEIGHT > 90 OR HEIGHT > 190)`, only SEX matches (FF 0.5): a 500,000-row slice.

## Anti-patterns
- **Multiplying FFs of correlated columns**: CITY and LNAME, MAKE and MODEL are correlated; estimate the compound predicate as a whole. Wrong compound FF estimates were long a leading cause of bad access paths.
- **Designing with average filter factors**: use the worst input.
- **Literal "descending cardinality" column order**: gives absurd indexes such as (CNO, HEIGHT, WEIGHT, SEX). It is reasonable only as a tie-breaker when the order does not affect SELECTs or updates (with `A = :A AND B = :B`, (A, B) and (B, A) are equivalent); then it raises the chance the index serves other SELECTs.
- **Assuming OPEN CURSOR always builds the result table**: the DBMS materializes as late as possible, unless it must sort.
- **Leaving out the row-count hint for "first N rows" cursors**: the optimizer optimizes for the whole result.

## Key Takeaways
1. Count matching columns with the three-rule test; place equal-predicate columns before the first range-predicate column.
2. Add screening columns even if they cannot match: they remove table reads, which dominate cost.
3. Verify by experiment that your DBMS screens a given predicate type.
4. Estimate worst-case compound filter factors directly (the largest LNAME FF within the largest CITY), not by assuming independence.
5. If an ORDER BY needs a sort, the whole result is materialized even for a one-row FETCH; an index in the ORDER BY sequence avoids it.
6. Tell the optimizer when only the first N rows will be fetched.

## Connects To
- **Ch 2**: the 10 ms synchronous read that makes table access dominant.
- **Ch 4**: the three-star index builds on matching, screening and sort avoidance.
- **Ch 5**: QUBE counts index and table touches using these slice sizes.
- **Ch 6**: difficult predicates, index ANDing, filter factor pitfalls.
- **Ch 7**: EXPLAIN.
