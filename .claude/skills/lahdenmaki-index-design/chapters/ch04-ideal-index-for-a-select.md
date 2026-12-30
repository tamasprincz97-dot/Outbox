# Chapter 4: Deriving the Ideal Index for a SELECT
*Relational Database Index Design and the Optimizers, pages 66–81*

## Core Idea
"The EXPLAIN is clean" means nothing: an inappropriate index can be slower than a full table scan. Derive the three-star index (thin slice, no sort, index only); when a range predicate makes that impossible, derive candidate A (first star) and candidate B (second star) and pick between them with the QUBE. Then check existing indexes and the maintenance cost before creating anything.

## Frameworks and Mechanisms

### Basic assumptions for disk and CPU times
| Operation | Time |
|---|---|
| Random read | 10 ms (4K or 8K page) |
| Sequential read | 40 MB/s |
| CPU: examine a row (sequential scan) | 5 µs |
| CPU: FETCH | 100 µs |

### The three stars
- **First star**: the index rows relevant to the SELECT are next to each other, or as close as possible. Minimizes the thickness of the scanned index slice.
- **Second star**: the index rows are in the order the SELECT needs. Eliminates sorting.
- **Third star**: the index rows contain all columns referred to by the SELECT. Eliminates table access: the path is index only. Often the most important star, because a missing column can cause many slow random reads.

**Fat index**: an index with at least the third star.

### Building a three-star index (no range predicates)
1. **First star**: take the columns of all equal predicates (WHERE COL = ...) as the first index columns, in any order.
2. **Second star**: add the ORDER BY columns in their order, ignoring columns already picked in step 1 (for `ORDER BY LNAME, FNAME` or `ORDER BY FNAME, CITY`, only FNAME is added).
3. **Third star**: add all remaining columns of the SELECT. Their order does not affect the SELECT; put volatile columns at the end to cut update cost.

CURSOR41 (`WHERE LNAME = :LNAME AND CITY = :CITY ORDER BY FNAME`, selecting CNO, FNAME): (LNAME, CITY, FNAME, CNO) or (CITY, LNAME, FNAME, CNO).

### Range predicates break the three-star index
With `LNAME BETWEEN :LNAME1 AND :LNAME2 AND CITY = :CITY ORDER BY FNAME` (CURSOR43):
- Second star needs FNAME before the range column: (CITY, FNAME, LNAME, ...) or (FNAME, ...). After it, as in (CITY, LNAME, FNAME), the rows are not in FNAME order and a sort follows.
- First star needs CITY, LNAME adjacent (MC = 2); any column between them thickens the slice.
- (LNAME, CITY, ...) is worse: the range column is the last matching column, so CITY cannot match (MC = 1).
So you get the third star plus the first or the second, never both; the first is usually more important (Ch 6).

### Algorithm to derive the best index for a SELECT
**Candidate A** (first star kept):
1. Pick the equal predicate columns that are not too difficult for the optimizer (Ch 6). These are the first index columns, in any order.
2. The next column is the column in the most selective range predicate, if any. Most selective means the lowest filter factor with the worst input. Consider only range predicates that are not too difficult for the optimizer.
3. Add the ORDER BY columns in the correct order (with DESC if an ORDER BY column has DESC). Ignore columns already picked in step 1 or 2.
4. Add all remaining columns referred to by the SELECT, in any order, but start with the nonvolatile columns.

If candidate A has no sort, it is a three-star index. Otherwise it is a two-star index and you derive:

**Candidate B** (second star kept, first star sacrificed):
1. Pick the equal predicate columns that are not too difficult for the optimizer; first, in any order.
2. Add the ORDER BY columns in the correct order (with DESC where needed), ignoring columns picked in step 1.
3. Add all remaining columns referred to by the SELECT, in any order, starting with the nonvolatile columns.

CURSOR43: candidate A = (CITY, LNAME, FNAME, CNO) (sorts); candidate B = (CITY, FNAME, LNAME, CNO). Choose between them with the QUBE (Ch 5). At this point you have the ideal or best index, not yet a practical one.

### Why candidate B when sorting is fast
In-memory sort CPU is roughly 10 µs per row; 50,000 rows sort in as little as 0.5 s. If the program fetches all result rows, candidate A is as fast or faster than B. If it fetches one screen (e.g. 20 rows, CURSOR44), candidate B is much faster: without a sort the DBMS materializes FETCH by FETCH and never builds more than 20 rows, even with millions of qualifying rows. A sort materializes the entire result first, and the result can be huge, e.g. after a user's typing error.

### Mechanical ideal index per SELECT
Automatable from the SELECT, statistics, worst-case filter factors and current indexes. Checking only for identical twins is not enough: one AS/400 system built 60 indexes on one table; many were dropped without slowing any query noticeably.

### Three kinds of superfluous index
- **Totally superfluous**: (A, B) and (B, A) both exist and no query has a range predicate on A or B. One is useless (one phone book suffices when both names are always known).
- **Practically superfluous**: an existing index is a prefix of the new ideal index, e.g. (LNAME, CITY, FNAME, CNO) and a 14-column index starting with those four. Uniqueness that is not a primary or candidate key is no reason to keep it; with nonkey columns or uniqueness constraints, columns can even be added to a primary key index. Widening rows barely changes CPU, and sequential processing stays CPU bound, so drop the old index.
- **Possibly superfluous**: ideal (A, B, C, D, E, F) vs existing (A, B, F, C). Extending the existing one to (A, B, F, C, D, E) makes it index only; the ideal may still give more matching columns or avoid a sort. Compare with the QUBE. More often than not, adding columns at the end of an existing index is adequate.

### Cost of an additional index
**Response time**: adding a row to an index typically adds 10 ms to the INSERT (one leaf page read from disk). One row into a table with 10 indexes: 10 × 10 ms = 100 ms, probably acceptable. 20 rows into a table with 10 indexes: 181 random reads, 1.8 s (one leaf page in the ever-increasing-key index, 20 different leaf pages in each of the other 9). A large table with many inserts or deletes per transaction may not tolerate 10 indexes.

**Drive load**: writes are asynchronous but load the drives. RAID 5: each random page update touches two drives, each 12 ms (one seek 4 ms + two rotations 2 × 4 ms), so 24 ms of drive busy per modified page; RAID 10: 2 × 6 ms = 12 ms. DELETEs cost the same as INSERTs (watch mass deletes); UPDATEs affect only indexes whose columns change.

**Indicator L** (RAID 5 rule of thumb):

`L = N × I / D`, with N = number of indexes with random inserts, I = insert rate (table rows per second), D = number of disk drives excluding spares.
- L < 1: drive load increase is not an issue, probably less than 2%.
- 1 to 10: may be noticeable.
- L > 10: likely a problem unless cache hit ratios are high.

If drive load is the problem, combine indexes: one 10-column index causes much less drive load than two 6-column indexes. A low-insert table such as CUST tolerates dozens of indexes; then insert response time is the limit.

**Disk space**: matters above about 10 million rows. Size ≈ 1.5 × rows × index row length; 1.5 allows about 25% free space per leaf page. Increase buffer pool or cache as indexes grow, or nonleaf I/O increases. Direct pointers are normally under 10 bytes; symbolic pointers (to an index holding the table rows) may be longer.

## Key Concepts
- **Best index** vs **ideal (three-star) index**: the best is achievable; with a range predicate it has two stars.
- **Ever-increasing key**: inserts go to the same (last) leaf page, so they cause little I/O.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Random read | 10 ms (4K or 8K page) | 67 |
| Sequential read | 40 MB/s | 67 |
| CPU examine a row | 5 µs | 67 |
| CPU FETCH | 100 µs | 67 |
| CUST example | 1,000,000 rows, 150,000 pages, 600 MB table, 100 MB index | 67 |
| Inadequate index: slice read | 10 ms + 1 MB/40 MB/s = 35 ms | 68 |
| Inadequate index: table reads | 10,000 × 10 ms = 100 s | 68 |
| Full table scan | 10 ms + 600 MB/40 MB/s = 15 s | 68 |
| Three-star index slice | 1 × 10 ms + 1000 × 0.1 ms = 0.1 s | 69 |
| Sort CPU per row | roughly 10 µs | 74 |
| Sorting 50,000 records | as short as 0.5 s | 74 |
| Automatic per-query indexing | 60 indexes on one table | 76 |
| Wider index CPU | CPU time = 1000 × 0.1 ms + 10,000 × 0.005 ms = 150 ms | 76 |
| Leaf pages, 4 columns | 1.5 × 10,000 × 50/4000 = 200 | 76 |
| Leaf pages, 14 columns | 1.5 × 10,000 × 200/4,000 = 800 | 77 |
| Sequential read 4 vs 14 columns | 200 × 0.1 ms = 20 ms / 800 × 0.1 ms = 80 ms | 77 |
| Index maintenance per inserted row | adds 10 ms | 77 |
| 1 row, 10 indexes | 10 × 10 ms = 100 ms | 77 |
| 20 rows, 10 indexes | 181 random reads, 1.8 s | 77 |
| Inserts that may not tolerate 10 indexes | more than 10 inserted rows per second | 78 |
| RAID 5 drive busy per modified page | 24 ms | 78 |
| RAID 10 drive busy per modified page | 2 × 6 ms = 12 ms | 78 |
| Worst-case drive load of four indexes | 80 × (6 ms + 24 ms) = 2400 ms/s = 2.4 = 240% | 79 |
| Per drive over 112 drives | 240%/112 = 2% | 79 |
| Ideal average drive load | as low as 25% | 79 |
| Queuing at 25% load | 3 ms | 79 |
| Time between references to a leaf page | 75,000 × 50 ms = 3750 s = 1 h | 79 |
| Indicator L | L = N × I/D | 79 |
| L thresholds | L < 1 ... between 1 and 10 ... L > 10 | 79 |
| Example L | L = 4 × 20/112 = 0.7 | 79 |
| Disk space matters above | more than 10 million rows | 80 |
| Disk rent | U.S.$50 per gigabyte | 80 |
| 400-byte index on 10 million rows | 1.5 × 10,000,000 × 400 bytes = 6 GB ... $300 per month | 80 |
| Free space coefficient | 1.5 ... 25% of free space per leaf page | 80 |
| Direct pointer length | less than 10 bytes | 80 |

## Worked Example
CUST: 1,000,000 rows, clustered by CNO, table 600 MB, index (LNAME, FNAME) 100 MB. CURSOR41 with the most common LNAME (FF 1%).
- **Index (LNAME, FNAME)**: CITY is not in the index, so 10,000 index rows and 10,000 table rows are examined regardless of the CITY FF. Slice read 10 ms + 1 MB / 40 MB/s = 35 ms; table reads 10,000 × 10 ms = 100 s. Far too slow.
- **Full table scan**: 10 ms + 600 MB / 40 MB/s = 15 s of I/O; more CPU (1,000,000 rows examined instead of 20,000, plus a sort), overlapped with I/O. Faster than the inadequate index, still not fast enough.
- **Three-star index (LNAME, CITY, FNAME, CNO)**: 1000 result rows means FF 0.1%; MC = 2, slice of 1000 rows: 1 × 10 ms + 1000 × 0.1 ms = 0.1 s, no table access, no sort.

**Disk server stress (Figure 4.5)**: TRANS, 5,000,000 rows, 20 inserts/s, four 0.3 GB indexes with random inserts, RAID 5 with 112 active drives (16 spares), 64 GB read and 2 GB write cache: 80 random reads and 80 writes per second, 2% average drive busy. Caches save little: each leaf page is referenced about once an hour, while read cache residency is about 30 min and write cache holding perhaps 10 min. They help when access is not random.

## Anti-patterns
- **"Every statement uses an index, so it is tuned"**: ask whether it is the best index, whether another would help, whether a full table scan is faster.
- **Mechanically creating the best index for every SELECT**: maintenance may slow programs or overload drives, which affects every program.
- **Range column before an equal column**, or **ORDER BY column after the range column**.
- **Rejecting an index column because it "wastes disk space"**.
- **Keeping a prefix index because it happens to be unique**.

## Key Takeaways
1. Start with the three-star index; the third star removes the 10 ms table reads.
2. Equal columns first, then the most selective range column (A) or the ORDER BY columns (B); compare with the QUBE.
3. Prefer B when the program fetches a screenful, A when it fetches everything.
4. Before creating an index, try adding columns at the end of an existing one.
5. Compute L = N × I / D for insert-heavy tables; combine indexes if L approaches 10.

## Connects To
- **Ch 3**: matching, screening, materialization.
- **Ch 5**: QUBE to choose between candidates.
- **Ch 6**: difficult predicates; first vs second star.
- **Ch 8, 11, 15**: joins; free space; CPU estimation.
