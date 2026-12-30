# Chapter 7: Reactive Index Design
*Relational Database Index Design and the Optimizers, pages 123–150*

## Core Idea
After cutover, find index problems from the measured components of local response time (LRT), not from EXPLAIN alone. Classify each slow transaction or SQL call as a promising culprit, an unpromising culprit or a victim, estimate its tuning potential, and fix promising culprits first.

## Frameworks and Mechanisms

### EXPLAIN review
- Alarms: a full table or index scan first; then a sort of result rows, which has two causes: no index avoids it, or the optimizer added a redundant sort. Most sorts are harmless, so this alarm is often false; random I/O is what kills response time.
- Cost estimates: check the highest ones (e.g. the top 20 of a new application). But the estimate can be far from the actual LRT, and with host variables it uses the average or a default filter factor. Substitute the worst input literals to get a worst-case estimate.
- EXPLAIN exists to analyse optimizer problems, not to design indexes. A range predicate with MC = 1 can scan the whole index with the worst input (index (IDATE, CNO), `IDATE > :IDATE` with an old date), and EXPLAIN will not flag it.

### LRT-level exception monitoring: the spike report
- Averages per program mix functions and inputs ("trucks and bicycles"). Monitor individual transactions, starting in test, to catch the worst input.
- **Spike report**: one line per exceptional transaction. Fields: program, dominant module and its % of LRT, date, end time; LRT, SQL elapsed, SQL CPU, sync read, wait for prefetch, lock wait, other wait; average sync read ms; sync reads of table pages and of index pages; SQL calls; table and index pages accessed; prefetch requests; commits; quick diagnosis. Drawn as a **bubble chart**.
- Sort by transaction code and end time to find programs that are often slow and to see when a fix worked. Sort by end time to chase lock waits or write bursts. Measure for hours, not minutes. Keep the rows in a history table.

### Culprits and victims
A **culprit** has a long service time; a **victim** has a long queuing time for resources a culprit holds. Order of work: promising culprits, then lock victims, then the rest. CPU and drive queuing victims usually need hardware once the culprits are tuned. File open or extend waits are system tuning.

How the table pages were read:
1. Random synchronous reads, which do not overlap CPU.
2. Skip-sequential reads (list prefetch), which tend to be I/O bound and show as wait for prefetch.
3. Sequential prefetch, roughly balanced between CPU and I/O; it is CPU bound when there is no wait for prefetch.

An average sync read of hundreds of ms (an overloaded drive) marks a victim.

### Tuning potential (upper bound on the LRT saving)
| Dominant component | Potential |
|---|---|
| Random reads, read-only program | table pages read synchronously × average sync read time |
| Skip-sequential | current wait for prefetch |
| Sequential, CPU bound | almost all of the SQL CPU time, if a thinner slice exists |
| Many SQL calls (unpromising) | calls eliminated × base CPU per call (e.g. 0.1 ms) |
| Lock victim | lock wait time |

A program that writes has less potential, because the table pages must be updated however fat the indexes are. Transactions with more than 10,000 SQL calls and CPU as the largest component are hard to improve.

### Lock waits
Find the hot row or page: use a lock wait trace, or list the module's tables (usually the most popular row of a small table, or the last page of a table that takes inserts at the end). **Q = u/(1 − u) × S**, single server with Poisson arrivals and service; for locks, u = request rate × lock duration. Set the alarm limit for u at no more than 0.1 (the object is locked for 10% of the time). At u = 0.5 the average wait equals the lock duration. Better indexes shorten S. Typical cause: counters updated early instead of near the commit.

### Call-level exception monitoring
The inputs are ET, CPU, READS (disk reads), PR (page requests: DB2 GETPAGE, Oracle consistent gets + db block gets, SQL Server logical reads) and F (fetches). Filter in three subsets:
1. **Slow SELECT**: ET > 200 ms.
2. **Possible culprit**: ET/PR < 10 ms. If ET > PR × 10 ms, the call is probably a victim. PR is the best service-time indicator, because it does not depend on load or warm-up.
3. **Probable promising culprit**: PR/F > 5. A good path needs one or two page requests per table per FETCH.

Also: CPU close to ET means mostly sequential. With low CPU, ET/READS clearly below 1 ms means mostly sequential, several ms means mostly random. CPU > 500 ms is an interesting culprit. Analyse subset 3 with the BQ or BJQ, then EXPLAIN to separate optimizer problems from index problems.

LRT level is still better: call-level reports miss fast calls in loops. A singleton SELECT run 500 times at 20 ms is a 10 s transaction; adding the missing columns halves it.

## Key Concepts
- **Spike**: one caught occurrence of a transaction; other runs may be fine.
- **Dominant module**: the module that contributes most to the LRT; small modules make the slow SQL easy to find.
- **Promising culprit**: reads many table pages, so better indexes can remove most of its time.
- **Unpromising culprit**: its time comes from a huge number of SQL calls.
- **Tuning potential**: the upper limit of the LRT saving that planned index changes can give.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Cost-estimate review | 20 statements that have the highest cost estimates | 125 |
| Trace overhead | a few microseconds of CPU time per SQL call | 126 |
| Trace overhead, FETCH-heavy batch | as much as 20% | 126 |
| Modules fixed per specialist | 5 to 10 modules per week | 130 |
| Sync read with 100:1 read cache | as low as 3 ms | 132 |
| QUBE sequential cost | 0.01 ms per row | 133 |
| Random-read potential example | 50,331 × 9 ms = 453 s | 134 |
| Sequential touch | 10 µs | 136 |
| Minimum cost of the SQL calls | 935,206 × 0.1 ms = 93 s | 137 |
| Hard-to-improve call count | more than 10,000 | 138 |
| Lock utilization alarm | no more than 0.1 | 139 |
| Queuing at u = 0.1 | 11% of the resource locked time | 139 |
| Filters | ET > 200 ms; ET/PR < 10 ms; PR/F > 5 | 141 |
| Interesting culprit by CPU | more than 500 ms | 142 |
| Fat index, worst input | 1 × 10 ms + 1000 × 0.01 ms + 1000 × 0.1 ms = 0.1 s | 145 |
| Gurry "bad SQL" limits | more than 3,000 disk I/Os or access more than 40,000 database pages | 149 |

## Diagnostics and Procedures
1. Run LRT-level exception monitoring over the peak hours.
2. For each spike, find the dominant SQL component in the bubble chart and classify the spike.
3. Compute the tuning potential and rank the work by it.
4. Find the SQL in the dominant module (skip `WHERE PK = :PK`, use an SQL trace if there is one).
5. Apply the BQ/BJQ, then EXPLAIN for optimizer problems (difficult predicate, wrong filter factor estimate, wrong index or table order).
6. Compute the QUBE for the current, semifat and fat index with the **worst** input.
7. Produce a new report after the fixes; workload changes bring new problems.

For a CPU-bound sequential spike: SQL CPU / 10 µs gives the touch count (14 s gives 1,400,000). Then look for SELECTs that scan more than 100,000 pages or 1,000,000 rows.

## Worked Example
Oracle 9i: `SELECT CNO, FNAME, ADDRESS, PHONE FROM CUST WHERE LNAME = :x AND CITY = :y ORDER BY FNAME`. CUST has 1,000,000 rows; the only index is (LNAME, FNAME). Measured ET 7 s, CPU 31 ms, PR 1021, 1017 physical reads, 5 rows. ET/PR = 7 ms means it is not a victim; PR/F = 200 means a very promising culprit. CITY is not in the index, so 1000 random table touches return 5 rows: QUBE 10 s (measured 7 s). Worst input (LNAME 1%, CITY 10%): current index 100 s (measured 72 s); semifat 0.07 s for the measured input but 10 s worst; fat (LNAME, CITY, CNO, FNAME, ADDRESS, PHONE) 0.1 s. On SQL Server 2000 with the worst input, the optimizer scanned the whole clustered index: 34 s, PR/F = 50. With the fat index: 244 ms and PR/F 0.2, still over 200 ms but no longer a culprit.

## Anti-patterns
- **Postponing index design until after cutover**: some programs will be painfully slow.
- **Treating every sort as the enemy**: random I/O is the real cost.
- **Trusting cost estimates with host variables**: they use the average or a default filter factor.
- **Fixing for the measured input only**: a semifat index tuned to it failed the worst case by 100x.
- **Updating hot counters early in a transaction**: holds the lock too long.
- **One huge module**: the slow SQL is hard to find.

## Key Takeaways
1. Measure first; use EXPLAIN only to see the chosen path.
2. Fix promising culprits first and lock victims next; skip unpromising culprits.
3. At call level, filter with ET > 200 ms, ET/PR < 10 ms, PR/F > 5.
4. Design the fix with the worst-input QUBE.
5. Keep lock utilization at or below 0.1.

## Connects To
- **Ch 4–5**: the semifat, fat and three-star fixes.
- **Ch 8**: the BJQ for slow joins.
- **Ch 14**: optimizer estimate errors and redundant sorts.
- **Ch 15**: the 10 µs sequential touch.
