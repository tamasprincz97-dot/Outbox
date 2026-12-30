# Chapter 5: Proactive Index Design
*Relational Database Index Design and the Optimizers, pages 82–104*

## Core Idea
As soon as a program's specification is complete, check every SELECT against the current indexes with the Basic Question (BQ) and the Quick Upper-Bound Estimate (QUBE), using worst-input filter factors. Then improve in order of cost: semifat index, fat index, best (two-candidate) index, choosing the cheapest that is adequate.

## Frameworks and Mechanisms

### Basic Question (BQ)
For each SELECT: **Is there an existing or planned index that contains all the columns referenced by the WHERE clause (a semifat index)?**
1. If no: first consider adding the missing predicate columns to an existing index. This gives a **semifat index**: even if matching is inadequate (no first star), index screening ensures the table is accessed only for rows known to meet all selection criteria.
2. If that is not adequate: add enough columns to make the access path index only. This gives a **fat index**, which eliminates all table access.
3. If the SELECT is still too slow: design a new index with the two-candidate algorithm (Ch 4). By definition this is the best index possible.

Deciding whether 1 or 2 is fast enough with the worst input: either measure, or use the QUBE (far less tedious). If neither is done, adopt the fat index and use exception reports immediately after cutover to find cases where even a fat index is not enough; then design the best index for those.

**Warning**: a yes to the BQ only ensures index screening, none of the three stars. `WHERE B = :B AND C = :C` with only index (A, B, C) passes but gives a full index scan, much too slow above say 100,000 rows. Still, the BQ would have caught a significant proportion of post-cutover index problems. For joins, first break the join into single-table cursors (Ch 8).

**Measuring instead of estimating**: create one index at a time on a production-like database. The first transaction finds an empty pool and waits for file opens; a repeated input may hit 100%. So warm up with a few typical (not worst-case) inputs, then measure the worst input.

### Quick Upper-Bound Estimate (QUBE)
More effort than BQ, but it reveals all performance problems related to index or table design, provided the worst-case filter factors are close to the real ones. It is pessimistic (upper bound): it sometimes gives false alarms, whereas BQ misses some problems.

Output: **local response time (LRT)**, elapsed time within the database server, excluding network and inter-tier time (for batch: job elapsed time, excluding job queue time).

LRT = service time (CPU + synchronous reads, log writes, non-overlapped asynchronous reads) + queuing time (CPU, disk, lock waits, throttles). The QUBE sets all queuing to 0 except disk queuing, which is inside the 10 ms random touch.

**Formulas (Figure 5.2)**
- Comparison: `LRT = TR × 10 ms + TS × 0.01 ms`
- Absolute: `LRT = TR × 10 ms + TS × 0.01 ms + F × 0.1 ms`

TR = number of random touches, TS = number of sequential touches, F = number of successful FETCHes. When comparing access paths for the same statement, F is constant and can be dropped; for an absolute response time, include it (the book's examples normally include it).

### Touch
Reading one index row or one table row is one **touch** (index touch or table touch). Scanning a slice: the first row is a random touch, each next row one sequential touch. An index touch costs essentially the same as a table touch.

**Random touch = 10 ms**: two consecutive random touches are unlikely to hit the same page, so each costs one average random read; its CPU (under 0.1 ms) is ignored.

**Sequential touch = 0.01 ms**: CPU and read-ahead I/O overlap, so the larger counts. It covers accepting or rejecting the row; every examined row pays it.

**FETCH = 0.1 ms**: extra work per accepted row, including sort cost (exceptions in Ch 8). Do not count the final "no more rows" FETCH: FF 1% on 10,000 rows gives F = 100, not 101.

**When rows are "next to each other"**
- Index rows: adjacent in the pointer chain (key order; equal keys in pointer order). Order is destroyed by leaf page splits, growth into a new extent (a random touch per jump) and RAID 5 striping (whose parallel read-ahead outweighs the cost).
- Table rows: on the same or the next table page. A full table scan reads pages in order; a clustered index scan with cluster ratio 100% makes all table touches but the first sequential. Order is destroyed by rows inserted away from their home page and by grown rows moved to another page with an anchor point.
- The QUBE assumes perfect order: one random touch per slice. This optimistic assumption holds only if the need for reorganization is monitored.

**Rules for counting touches**
1. Ignore index nonleaf pages (assumed in the buffer pool or the disk server read cache).
2. Assume the DBMS goes directly to the first index row of a slice (ignore binary search in the leaf page).
3. Ignore savings from skip-sequential read (can be very pessimistic; Ch 15).
4. Assume all indexes and tables are in perfect order (optimistic unless monitored).

Visualize an index as a minitable with as many rows as its table, sorted by the index key. A full table scan of N rows is 1 random touch + N - 1 sequential touches. Skip-sequential table touches count as random.

Identify, for each index used: **matching columns, screening columns, sort avoidance columns**.

### Cheapest adequate index or best possible index
Indexing is not about minimizing I/Os; it is about making all programs fast enough without excessive disk, memory and read cache, and without overloading disks. Express the decision numerically, e.g. "is it worth U.S.$10 per month to bring a transaction run 50,000 times a month from 2 to 10 s down to 0.1 to 0.5 s and save 1000 CPU seconds per month?" Evaluate in this order: best index (to know the target), semifat (add predicate columns at the end of an existing index), fat (add the remaining SELECT columns), and only then a new index.

**Warning**: changing the column order of an existing index is as dangerous as inserting a column between existing columns. Existing SELECTs may lose matching columns or acquire a sort (and early materialization). Add columns at the end.

### When to use the QUBE
- During the design of a new program. If the worst-input LRT with current or planned indexes exceeds, say, 2 s, consider index improvements.
- Batch: the alarm limit is job specific, but check the maximum time between commit points in every batch program; it should probably be less than 1 or 2 s, or the job causes excessive lock waits.
- Even before program design, from the worst-input processing ("read 10 nonadjacent rows from table A, add 2 adjacent rows to table B"); do not design the program until the estimate is satisfactory.
- Report with one significant digit: "According to a quick estimate, the proposed index reduces the worst-case response time from 2 min to 1 s."

## Key Concepts
- **Semifat index**: all WHERE columns; passes the BQ. **Fat index**: all SELECT columns; index only.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| BQ full index scan too slow above | more than 100,000 rows | 84 |
| QUBE estimation effort (Finnish company) | added only 5% to the implementation effort | 84 |
| Post-cutover tuning reduction | reduced by 90% | 84 |
| QUBE comparison formula | LRT = TR × 10 ms + TS × 0.01 ms | 86 |
| QUBE absolute formula | + F × 0.1 ms | 86 |
| CPU of a random touch | normally less than 0.1 ms | 88 |
| Sequential touch | 0.01 ms | 89 |
| FETCH count example | F = 100, not 101 | 90 |
| Ex 5.1 primary key access | 2 × 10 ms + 0.1 ms = 20 ms | 91 |
| Ex 5.2 / 5.3 / 5.3 fat / 5.4 | 140 ms / 10 s / 120 ms / 30 ms | 92–94 |
| Example 1: existing / three-star / semifat / fat | 100 s / 120 ms / 10 s / 0.2 s | 97–99 |
| Cost question | U.S.$10 per month ... 50,000 times a month ... 1000 CPU seconds per month | 98 |
| Example 2 existing indexes | 1000 s + 1 s + 1 s = 17 min | 101 |
| Maintenance of an updated index column | +10–20 ms | 104 |
| QUBE alarm for transactions | exceeds, say 2 s | 104 |
| Max time between batch commit points | less than 1 or 2 s | 104 |

## Diagnostics and Procedures

### QUBE for the main access types (CUST, 1,000,000 rows)
| Access | Index | TR | TS | F | LRT |
|---|---|---|---|---|---|
| 5.1 Primary key, `CNO = :CNO` | (CNO) | 1 index + 1 table | 0 | 1 | 20 ms |
| 5.2 Clustering index, `ZIP = :ZIP AND LNAME = :LNAME ORDER BY FNAME`, 1000 Joneses | (ZIP, LNAME, FNAME), clustering | 1 + 1 | 1000 + 999 | 1000 | 140 ms |
| 5.3 Same, nonclustering | (ZIP, LNAME, FNAME) | 1 + 1000 | 1000 | 1000 | 10 s |
| 5.3 Three-star | (ZIP, LNAME, FNAME, CNO) | 1 | 1000 | 1000 | 120 ms |
| 5.4 Clustering, `LNAME, FNAME =` plus `CITY =` screening, ORDER BY BORN | (LNAME, FNAME, BORN, CITY), clustering | 1 + 2 | 4 | 2 | 30 ms |

In 5.2 FETCH processing dominates; sequential table touches are cheap. In 5.3 the same index without clustering costs 10 s: nonclustering access is dangerous and the third star matters. In 5.4 CITY screening halves the table touches; the two skip-sequential rows count as random. Round 999 to 1000.

## Worked Example

### Example 1: CURSOR55
`SELECT CNO, FNAME FROM CUST WHERE LNAME = :LNAME AND CITY = :CITY ORDER BY FNAME`. 1,000,000 rows; only useful index (LNAME, FNAME); max FF LNAME 1%, CITY 10%; max result 1000 rows; table in CNO order.
- **BQ**: CITY is not in the index; no semifat index; warning raised.
- **QUBE, existing (LNAME, FNAME)**: no sort, so no early materialization; MC = 1. Index TR 1, TS 1% × 1,000,000 = 10,000; table TR 10,000; F 1000. LRT = 10,001 × 10 ms + 10,000 × 0.01 ms + 1000 × 0.1 ms = 100 s. Upper bound; with much memory or cache it may be less, but this is not a false alarm.
- **Best (candidate A)**: (LNAME, CITY, FNAME, CNO) or (CITY, LNAME, FNAME, CNO); three stars, so candidate B is not needed. TR 1, TS 1% × 10% × 1,000,000 = 1000, F 1000: 120 ms. Requires a new index, since inserting CITY into the existing index could hurt existing programs.
- **Semifat (LNAME, FNAME, CITY)**: one star. Index TR 1, TS 10,000; table TR 10% × 10,000 = 1000: 10 s. Huge improvement, not enough.
- **Fat (LNAME, FNAME, CITY, CNO)**: second and third star. TR 1, TS 10,000, F 1000: 0.2 s.
Conclusion: the fat extension of the existing index is close to the best index without adding an index.

### Example 2: CURSOR56 with a range
`WHERE CITY = :CITY AND LNAME BETWEEN :LNAME1 AND :LNAME2 ORDER BY FNAME`, max FF 10% each, result up to 10,000 rows. Existing indexes (CITY) and (LNAME, FNAME).

| Type | Index | LRT (worst input) | Maintenance |
|---|---|---|---|
| Existing | LNAME, FNAME or CITY | 17 m | — |
| Semifat | CITY, LNAME | 101 s | U LNAME +10–20 ms |
| Semifat | LNAME, FNAME, CITY | 102 s | U CITY +10–20 ms |
| Fat | CITY, LNAME, FNAME, CNO | 1 s | U L & FNAME +10–20 ms |
| Fat | LNAME, FNAME, CITY, CNO | 2 s | U CITY +10–20 ms |
| Candidate A | CITY, LNAME, FNAME, CNO | 1 s | U L & FNAME +10–20 ms |
| Candidate B | CITY, FNAME, LNAME, CNO | 2 s | U L & FNAME +10–20 ms |

- Existing: both fail the BQ; MC = 1, a sort, not index only: TR 100,001, TS 100,000, F 10,000. Multiple index access (Ch 10) would be faster, still far too slow.
- Candidate A: TS = 10% × 10% × 1,000,000 = 10,000 (sort absorbed in F). Candidate B: TS = 10% × 1,000,000 = 100,000. A wins; even the best index is borderline. Without F the comparison shows 0.1 s vs 1 s, ten to one; the true advantage is 2 to 1.
- Semifat indexes still do 10,000 table TRs; the thicker slice matters only once table access is gone.
- Building up from (CITY), the only equal predicate column, by adding the BETWEEN column and then the SELECT columns, arrives at candidate A.

## Anti-patterns
- **Treating a BQ pass as proof**: it only guarantees screening.
- **Measuring with a cold or fully warm buffer pool**.
- **Inserting or reordering columns in an existing index**: existing SELECTs may lose matching columns or gain a sort.
- **Reading comparison LRTs (without F) as ratios**: exaggerates differences.
- **Reporting QUBE results with many digits**.

## Key Takeaways
1. Run the BQ on every SELECT as soon as specifications exist.
2. Estimate with `LRT = TR × 10 ms + TS × 0.01 ms + F × 0.1 ms` and worst-input filter factors.
3. Random table touches dominate: remove them with screening (semifat), then the third star (fat).
4. Extend an existing index at the end first; create a new index only if that is not adequate.
5. If you neither measure nor estimate, choose the fat index and watch exception reports after cutover.

## Connects To
- **Ch 4**: three-star index and candidate A/B.
- **Ch 6**: difficult predicates, filter factor pitfall.
- **Ch 7, 8, 10, 11, 15**: QUBE after cutover; joins; multiple index access; reorganization; skip-sequential and sub-10 ms touches.
