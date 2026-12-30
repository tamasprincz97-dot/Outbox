# Chapter 15: Additional Estimation Considerations
*Relational Database Index Design and the Optimizers, pages 284–305*

## Core Idea
The QUBE is deliberately pessimistic: nonleaf pages are assumed in memory, every leaf and table page read from disk. Know when its assumptions break (pool hits, hot spots, comebacks, skip-sequential, long rows, slow sequential read), and estimate CPU with the CQUBE `CPU = 100 µs × TR + 5 µs × TS + 100 µs × F + 10 µs × RS`, using ranges for important decisions.

## Frameworks and Mechanisms

### Assumptions behind the QUBE
CPU and other queuing insignificant; drive busy 15–35%; CPU dominates sort time; nonleaf pages in memory or read cache, leaf and table pages from disk; at least 200 mips or 1 GHz per processor, 10,000 or 15,000 rpm drives with seek under 5 ms, sequential read 40 MB/s; rows not much over 500 bytes; nonsequential touches are random.

### Are nonleaf pages in memory?
- A typical fat index (80-byte rows, 10% free space, 4K pages, no key truncation) has nonleaf pages about 2% of its leaf pages: 10,000,000 rows give 220,000 leaf pages, 4900 + 110 + 3 + 1 nonleaf pages (about 20 MB). Key truncation cuts this when a unique prefix precedes long columns (as low as 2000 instead of 5000).
- 500 GB of operational indexes means about 10 GB of nonleaf pages, too much for servers of 16 to 64 GB. A disk server read cache (e.g. 64 GB) larger than the buffer pool keeps them cheap: under 1 ms per 4-kb page. With pools and cache at 10% of that, an index row often costs two disk reads (20 ms), which may double update transactions that maintain many indexes.
- A small database (32 GB) in a 64-GB read cache gives TR of about 1 ms only with friendly neighbors: files that never occupy much cache. Sequential pages leave quickly; infrequent random pages stay until LRU (about 10 min); pages touched more than once every 10 min stay long. A cache shared by 64 or 128 drives has many bad neighbors, so 1 ms per TR is optimistic unless the server is dedicated.

### Buffer subpools
- Typical five: application indexes, application tables, work files, system tables, a dedicated pool for in-memory objects. Reasons: monitoring (random reads by tables vs indexes, much cheaper than per-object) and prioritization (pinning; a few gigabytes is realistic).
- Pools start empty (the largest may take half an hour to fill) and use LRU with shorter stays for sequential pages. Grow pools until paging is imminent; pool size is a powerful priority mechanism. Platforms without pools (IBM iSeries) and disk read caches offer no priorities. A fairly large buffer pool reduces response time variation when the read cache is shared.

### Long rows and slow sequential read
- TS I/O per row = page I/O time / rows per page: 100 µs per 4K page at 40 MB/s and 10 rows per page give the QUBE's 10 µs. Rows over 400 bytes, especially with much free space, cost more.
- Calibrate TS to measured peak-hour speed: at 10 MB/s, 0.4 ms instead of 0.1 ms per page.

### When actual response time is much shorter than the QUBE
Check how pessimistic the QUBE is for the cheaper alternative before paying for the expensive one (fat vs semifat when the extra space exceeds 10 GB; ideal vs fat when the peak hour inserts more than 10,000 rows). Treat buffer pool plus read cache as "the pool"; an untouched random page stays about 10 min. A pool hit is a cheap random touch: 0.1 ms.
- **Small tables**: 100 equally popular pages accessed once a second (100 s per page) stay in the pool, with the active leaf pages.
- **Hot spots**: e.g. a 90-day seat reservation table clustered by departure date keeps the last 1% in the pool. Average time between accesses per page should be at most half the residency (5 min for 10 min): hot area ≤ 300 s × page access rate (10 pages/s gives 3000 pages).
- **Comebacks**: a page touched again within the residency time is a pool hit. Residency must be at least twice the average interval between touches per page. Critical for massive batch.
- **Resident tables and indexes**: read once after restart; remember the cold start. Optimizers estimate pool hits poorly and may not see resident objects.
- **Measure residency**: access a single-page table every N seconds; synchronous reads show whether it stayed in memory, read time whether it stayed in cache. Under a minute means a relatively small pool. Massive random batch jobs shrink it.

### Assisted random reads
- **Skip-sequential**: nonconsecutive rows read in one direction; natural born (ascending singleton SELECTs; a join whose outer rows arrive in inner key order) or optimizer generated (sorted pointer lists: DB2 list prefetch, hybrid join). Only the first qualifying row per page causes a read. When touches T exceed pages P in the slice: `P × 10 ms + (T − P) × 0.01 ms`. Pessimistic when read-ahead starts (0.1 or 0.2 ms per page for 4 or 8K). It spans the whole range from random ("black") to sequential ("white"); a thousand QUBE-random nested-loop touches can be fast if skip-sequential.
- Sparse skip-sequential with stripe reads: time per touch = (10 ms + (n − 1) × 1 ms) / n for n qualifying rows per stripe read.
- **Oracle data block prefetching** over three striped drives: best case (n × 10 ms)/3.
- Eliminating random reads is still better than assisting them: drive load stays high.
- **Assisted sequential reads**: n parallel processes bring a scan toward T/n.

### CQUBE coefficients
- **Sequential touch (5 µs)**: depends on row length (per-page CPU is high), nonmatching predicates, locking, compression. Measured: 1 µs per row + 13 µs per page on a 100-mips server; 0.7 µs per row compressed on 440 mips; 10 µs per long row on a small server. Calibrate per platform with long and short rows.
- **Random touch (100 µs)**: dearer because each touch requests a page, I/O-related CPU is high, CPU caches cannot prefetch, and a three-level index touch makes three page requests (index touches cost more than table touches). Measured: 173 µs (cold pool) and 58 µs (warm), both converted to 250 mips. Typical: table 10–100 µs, index 20–300 µs; below 10 µs for bursts on few in-memory pages. Eliminating disk reads saves significant CPU. For decisions (denormalization, new index) use a range, e.g. 100–300 µs for truly random touches to a large index, and estimate the TR share before claiming savings (removing 9000 of 10,000 TRs from a 600 ms call cannot save 900 ms).
- **FETCH (100 µs)**: 50–100 µs multitier or through a transaction manager; 10–20 µs for batch in the database server; lower bound 8 µs at 440 mips, 14 µs at 250 mips with one column. Part shows in transaction monitor reports only. Multirow FETCH may cut API CPU by up to 50% with few columns.
- **Sorted row (10 µs)**: near linear while sorts stay in memory; measure a SELECT sorting at least 10,000 rows with and without ORDER BY (expect 100 ms difference).

### CPU-based design comparisons
- **Fat vs ideal index**: LRT 110 ms vs 12 ms, CQUBE 50 ms vs 2 ms: the three-star index is 25 times better in CPU. A new index adds only a fraction of a millisecond to INSERT and DELETE, so it pays off if the SELECT is frequent.
- **NLJ with denormalization vs ideal indexes for MS/HJ**: NLJ 4 ms CPU per screen; MS/HJ about 1 s at worst input. Acceptable if infrequent; optionally two cursors with MERGE and HASH hints, "a small price to pay for avoiding table denormalization".
- **Hash join vs merge scan**: hash probe CPU depends on CPU cache fit; a small table that stays in the CPU cache makes probes cheap; a 10 MB hash table against a shared 1-MB cache can cost 50 µs per probe, and merge scan wins. Partitioned hash tables rescan the probe side once per partition. Index design differs only in the sort avoidance MS allows. With non-BJQ queries MS/HJ often has lower elapsed but higher CPU time than NLJ.
- **CPU still matters**: mainframe CPU may cost U.S.$1000 per hour; elsewhere saving CPU avoids hitting server capacity, and splitting load across servers adds overhead and lock-wait risk.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Drive busy assumption | between 15 and 35% | 284 |
| Nonleaf share of leaf pages | 2% | 286 |
| Read cache to memory | less than 1 ms per 4-kb page | 286 |
| Random touch from read cache | about 1 ms instead of 10 ms | 287 |
| LRU stay of random page | 10 min | 287 |
| TS coefficient at 10 MB/s | 0.4 ms instead of 0.1 ms | 289 |
| Hot spot size rule | 300 s × 10 pages/s = 3000 pages | 290 |
| Comeback residency | 2 × 2 min = 4 min | 291 |
| Small pool indicator | less than a minute | 292 |
| Skip-sequential formula | P × 10 ms + (T - P) × 0.01 ms | 293 |
| Skip-sequential example | 2500 × 10 ms + (20,000 −2500) × 0.01 ms = 25 s | 293 |
| DB2 dynamic prefetch | 32 pages ahead | 293 |
| Stripe-read refined estimate | 20,000 × 7 ms = 140 s | 294 |
| CQUBE | CPU time = 100 µs × TR + 5 µs × TS + 100 µs × F + 10 µs × RS | 295 |
| Measured TS CPU | X = CPU time per row = 1 µs | 296 |
| Random table touch CPU | between 10 and 100 µs | 298 |
| Random index touch CPU | between 20 and 300 µs | 298 |
| FETCH CPU multitier | from 50 to 100 µs | 298 |
| FETCH CPU batch | between 10 and 20 µs | 298 |
| Multirow FETCH saving | up to 50% | 299 |
| Sort CPU | 10 µs per sorted row | 299 |
| QUBE table scan vs index cut-off | filter factor of 0.1% | 299 |
| NLJ CPU per screen | 4 ms | 301 |
| MS/HJ merge scan worst input, CPU time (the 1.8 s of Ch 8 is elapsed time) | 1.2 s | 302 |
| Hash vs merge break-even | X < 25 | 304 |
| Skip-sequential CPU per touch | 17 µs | 305 |
| Mainframe CPU | U.S.$1000 per hour | 305 |

## Diagnostics and Procedures
**Calibrate CQUBE**: TS from full scans with a never-true predicate on a nonindexed column (long-row and short-row tables; solve rows × X + pages × Y); TR by comparing CPU before and after a semifat or fat index removes unproductive random touches, cold and warm pool; F from an all-accepted scan minus an all-rejected one; RS from the same SELECT with and without ORDER BY.

**Recost a cheap alternative**: measure residency; classify touches as small table, hot spot, comeback or resident and recost them at 0.1 ms; recost skip-sequential with P × 10 ms + (T − P) × 0.01 ms.

## Worked Example
Chapter 11 batch join with POLICY clustered by PNO: 5,000,000 random table touches × 10 ms = 50,000 s = 14 h if each reads disk. POLICY is 1 GB (250,000 pages). With a pool well over 2 GB each page is read once (200,000 × 10 ms = 2000 s, 34 min) and the other 4,800,000 touches are pool hits (× 0.1 ms = 480 s, 8 min): 42 minutes. Each page is touched 20 times in about 40 min (every 2 min), so residency must be at least 4 min.

## Anti-patterns
- **Trusting 1 ms per TR because the database fits the read cache**: shared caches have bad neighbors.
- **Single-point CPU coefficients for big decisions**: random-touch CPU varies more than tenfold.
- **Relying on assisted random reads instead of eliminating them**: drive load stays high.
- **Ignoring CPU because LRT is acceptable**: a fat index or MS/HJ can cost far more CPU than an ideal index or NLJ.

## Key Takeaways
1. Use the QUBE to find slow paths; refine with pool, hot-spot, comeback and skip-sequential effects before rejecting a cheaper index.
2. Estimate CPU with the CQUBE; calibrate per platform.
3. Compare candidates on CPU as well as LRT.
4. Hint MERGE or HASH when the optimizer cannot know the CPU cache fit.

## Connects To
- **Ch 11**: the order-sensitive batch job; resident indexes.
- **Ch 14**: optimizers assume only the root page stays in memory and estimate pool hits and CPU poorly.
- **Ch 16**: step 5 refines slow SELECTs with these considerations.
