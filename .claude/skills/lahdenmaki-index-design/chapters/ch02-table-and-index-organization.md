# Chapter 2: Table and Index Organization
*Relational Database Index Design and the Optimizers, pages 30–47*

## Core Idea
Cost is driven by where a page is when it is requested: buffer pool (CPU only), disk server read cache (about 1 ms), or disk drive (about 10 ms random); sequential reads cost about 0.1 ms per 4K page. A table read in the order of its clustering index is read sequentially; read via any other index it is read randomly.

## Frameworks and Mechanisms

### B-tree structure
Rows are grouped in pages (often 4K). Leaf pages hold index rows: column values copied from the table plus a pointer that usually contains the table page number. Nonleaf pages hold the (possibly truncated) highest key of each lower page with a pointer, up to a single **root page**. Balanced: the same number of nonleaf pages is needed to find every index row.

**Index row** (the unit used in evaluation): in a unique index, one leaf entry. In a nonunique index, visualize one entry per table row (same key value, different pointer), although storage is usually one key value followed by a pointer chain ordered by table row address.

### Where a page comes from
1. **Database buffer pool**: only the cost of processing the rows; a rejected row costs very little, an accepted row much more.
2. **Disk server read cache**: about 1 ms.
3. **Disk drive, random**: about 10 ms, regardless of how many rows of the page you need.

Breakdown of the 10 ms (Figure 2.3): seek 4 ms + half a rotation 2 ms + transfer 1 ms + queuing 3 ms. Service time S = 6 ms (the drive is busy for 6 of the 10 ms). Queuing:

`Q = (u / (1 - u)) × S`, with u = average drive busy. At 50 random reads a second, u = 50 × 0.006 = 0.3, so Q = (0.3 / 0.7) × 6 ms = 3 ms.

### Sequential reads
Four cases read pages sequentially: full table scan, full index scan, index slice scan, and scanning table rows via the clustering index. The DBMS issues multi-page I/Os for pages not already in the pool and reads them ahead (**prefetch**). Estimate 0.1 ms per 4K page (40 MB/s), but the range is large: measure it in your environment before using the figure. Names: Sequential Prefetch, Multi-Block I/Os, Multiple Serial Read-Ahead Reads.

### Assisted random reads (book's own term)
- **Automatic skip-sequential**: noncontiguous rows read in one direction; I/O per row is shorter than random, the shorter the skips the better. Enhanced when the disk server or the DBMS (DB2 z/OS **dynamic prefetch**) detects near-sequential access and reads ahead.
- **List prefetch** (DB2 z/OS): read all qualifying index rows, sort the pointers into table page order, then read the table skip-sequentially.
- **Data block prefetching** (Oracle): collect pointers from the index slice and start many random I/Os in parallel; rows on different drives are read concurrently.
- Cost: both may destroy the index order, so an ORDER BY that the index would have satisfied may need a sort.

**Assisted sequential reads**: the optimizer splits a large scan into range-predicate cursors run in parallel (Ch 15).

### Synchronous vs asynchronous I/O
Synchronous: the DBMS waits (random reads, log writes). Asynchronous: prefetch and assisted random reads overlap with processing; a synchronous read starts the prefetch. Most database writes are asynchronous; their main effect is extra disk load that slows reads. **Disk Read Ahead**: the disk system reads the rest of the stripe or track into its cache.

### Page adjacency (Figure 2.10)
- Level 1 (automatic): many rows per page. 10 rows per 4K page with 10 ms random I/O gives 1 ms per row.
- Level 2 (DBMS or disk system makes logically adjacent pages physically adjacent): may reduce sequential I/O time per row to 0.1 ms.
- Level 3 (disk server reads ahead, e.g. RAID striping across seven drives in parallel): may reduce it to 0.01 ms per row; 0.1 ms per 4K page needs fast channels and a server that detects sequential processing.

### Index-only tables
Oracle index-organized table (primary index) and SQL Server CLUSTERED index store the table rows in index leaf pages; other indexes (secondary / nonclustered) point to it. Gains: disk space, slightly faster INSERT/UPDATE/DELETE (one page less). Costs: with direct leaf-page pointers, a leaf split in the primary index costs many I/Os in the other indexes, and a moved key forces pointer updates. SQL Server therefore uses the clustered key as the pointer: no split overhead, but larger secondary indexes if that key is long, and two sets of nonleaf pages per access (harmless while nonleaf pages are buffered). For design, treat the primary/clustered index as a clustering index that is fat for all SELECTs. Choose a clustered key that is not updated.

### Bitmap indexes
One bit vector per distinct value, one bit per row. ANDing and ORing them is fast even with hundreds of millions of rows; B-trees would need to collect and sort large pointer sets. But the table must still be accessed unless the SELECT list has only COUNTs, so a fat B-tree may be much faster. Use bitmaps only when all three hold:
1. There are too many predicate combinations to design adequate B-tree indexes.
2. Simple predicates have a high filter factor but the compound WHERE has a low one, or the SELECT list has only COUNTs.
3. Updates are batched (no lock contention).

### Hashing
A randomizer converts the primary key into a home page 1..N; overflow rows chain from the home page. At about 70% space utilization, about 1.1 I/Os per record, versus two index I/Os plus one table I/O for a three-level index of that era. Costs: constant monitoring of space utilization, overflow chains grow with inserts, no range predicates.

## Key Concepts
- **Clustering index** (DB2 sense, used throughout the book, marked C in diagrams): the index that defines the home page for an inserted table row; calculations assume table rows are in its order.
- **Clustered index** (DB2 sense): an index whose order is highly correlated with table row order; several can be clustered at once. **CLUSTERRATIO** measures that correlation and feeds the optimizer's I/O estimates.
- **Clustered index** (SQL Server sense): the index that stores the table rows.
- **Cluster** (Oracle sense): interleaving rows of several related tables in one page; unrelated to the clustering index.
- **Multidimensional clustering**: DB2 for LUW V8 option to group related rows (Ch 13).
- **Prefetch**: reading pages before they are requested because the DBMS knows they will be.
- **Skip-sequential**: reading noncontiguous rows in one direction.
- **Table clustering** (Oracle): rows of several tables keyed by, e.g., policy number in one page, so one I/O instead of five.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Random read from disk drive | roughly 10 ms | 33 |
| Seek / half rotation / transfer / queuing | Seek 4 ms, Half a rotation 2 ms, Transfer 1 ms, Queuing (Q) 3 ms | 34 |
| Queuing formula | Q = (u / (1–u)) × S | 34 |
| Drive busy at 50 reads/s | u = 50 read/s × 0.006 s/read = 0.3 | 34 |
| Service time | One random read keeps a drive busy for 6 ms | 34 |
| Read from disk server cache | as low as 1 ms | 34 |
| Sequential read | 0.1 ms for 4K pages (40 MB/s) | 35 |
| Drive speeds | 10,000 or 15,000 rotations per minute | 39 |
| Average seek | 3 or 4 ms | 39 |
| One rotation | 4 ms (15,000 rpm) or 6 ms (10,000 rpm) | 41 |
| Fault-tolerant disk server cost per GB | U.S.$500 (purchase price) or U.S.$50 per month | 40 |
| RAM, Intel servers | about $500 per gigabyte | 40 |
| RAM, RISC and mainframe | U.S.$10,000 per gigabyte | 40 |
| Cost assumption: CPU time | $1000 per hour, based on 250 mips per processor | 40 |
| Cost assumption: memory | $1000 per gigabyte per month | 40 |
| Cost assumption: disk space | $50 per gigabyte per month | 40 |
| Table row length that hurts space use | more than one third of the page size | 41 |
| Index row length that hurts space use, causes splits | longer than 20% of the leaf page | 41 |
| SQL Server 2000 page / max index row | 8K / 900 bytes | 41 |
| Oracle max index row | 40% of BLOCK SIZE | 41 |
| DB2 z/OS max index row | 255 bytes in V7, 2000 bytes in V8 | 41 |
| DB2 LUW max index row | 1024 bytes | 41 |
| Max index columns | SQL Server 16, Oracle 32, DB2 for z/OS 64, and DB2 for LUW 16 | 42 |
| Index entry control information assumed | about 10 bytes | 42 |
| SQL Server allocation unit | chunks of eight 8K pages | 44 |
| Page adjacency level 1 | I/O time = 1 ms per row | 44 |
| Page adjacency level 3 | 0.01 ms | 44 |
| Hashing at good area size | about 70% space utilization, as low as 1.1 | 45 |

## Diagnostics and Procedures
- Measure sequential read speed in your own environment before relying on 0.1 ms per 4K page (procedure in Ch 6).
- Make sure the RAID stripe size holds at least one page; otherwise one page read touches more than one drive.
- Ascertain your own CPU, memory and disk costs; the book's figures are for outsourced mainframes and may be far higher than yours.

## Anti-patterns
- **Very long rows or index rows**: rows over a third of the page waste space; index rows over 20% of the leaf page give poor space use and frequent leaf splits.
- **Bitmap index where a fat B-tree fits**: bitmaps still need table access unless only COUNTs are selected.
- **Long, updated clustered key** (index-only tables): enlarges all secondary indexes and forces pointer maintenance.
- **Hashing for anything but single-row primary key lookups**: no range predicates and degrading overflow chains.
- **Assuming page size matters for random I/O**: 2K, 4K and 8K random reads cost about the same because a track exceeds 100 kb.

## Key Takeaways
1. Cost a random page read at 10 ms, a cached one at 1 ms, a sequential 4K page at 0.1 ms, and measure the sequential figure locally.
2. Only the clustering index gives sequential table access; every other index gives one random table read per row unless the index is made fat.
3. Keep busy drives below high utilization: queuing grows as u / (1 - u).
4. Treat an index-only table's primary index as a clustering index that is fat for all SELECTs.
5. Use bitmap indexes only for unpredictable compound predicates on batch-updated tables.

## Connects To
- **Ch 1**: the obsolete "only the root stays in memory" assumption.
- **Ch 3**: how these structures are scanned: matching, screening, filter factors.
- **Ch 4**: fat and three-star indexes eliminate the random table reads described here.
- **Ch 6**: measuring sequential read speed; index ANDing.
- **Ch 11**: free space, leaf page splits, reorganization.
- **Ch 15**: estimating assisted random and assisted sequential reads.
