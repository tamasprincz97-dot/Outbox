# Chapter 1: Introduction
*Relational Database Index Design and the Optimizers, pages 20–29*

## Core Idea
Inadequate indexing is the most common cause of performance disappointments, and most of the traditional rules that limit indexing (few levels, few indexes, no volatile columns) are obsolete because nonleaf pages now stay in memory. Index design should be systematic: find the SELECTs that are too slow with the worst input, then design indexes that make them fast enough without making table maintenance too slow.

## Frameworks and Mechanisms

### Systematic index design (Figure 1.2)
Two processes:
1. **Detect** SELECT statements that are, or will be, too slow due to inadequate indexing, at least with the **worst input**: the variable values that lead to the longest elapsed time ("the largest customer", "the oldest date").
2. **Design** indexes that make all SELECT statements fast enough, while INSERT, UPDATE and DELETE stay fast enough as well.

Detection at design time uses extremely simple estimates: the **QUBE** (Quick Upper-Bound Estimate, developed in IBM Finland in the late 1980s), a simple count of random I/Os, and the **Basic Question** (BQ, proposed by Ari Hovi). Both are treated in Ch 5. Design uses the **three-star index** and the related index candidates (Ch 4), because even harmless-looking SELECTs, particularly joins, have a huge number of reasonable indexing alternatives; estimating each is too much effort, measuring each even more, and intuition produces mistakes.

### History of approaches (why column-oriented thinking is wrong)
- 1960s **column activity matrix**: predict how often each column is read and updated, rows inserted and deleted; index single columns to minimize peak-time disk I/O. Still produces the "index columns with these properties, avoid those" advice.
- 1980s **response-oriented approach**: the goal is to make every database call fast enough within hardware capacity. IBM S/38 (later AS/400, iSeries) built an index per database call automatically.
- Later: tools that sample the production workload, generate index candidates for its SELECTs and rank them with simple formulas or the cost-based optimizer (spread slower than expected; see Ch 16).
- 1990s: improving indexes after cutover, based on monitoring software plus an intelligent way to use its data.

### Index level cost model (Myth 1)
Per index level: up to 50 µs CPU when the nonleaf page is in the buffer pool; about 1 ms if found in the disk server read cache; about 10 ms for a random read from a disk drive. Only leaf pages normally need a disk read, so the number of levels hardly matters.

## Key Concepts
- **Worst input**: the host variable values that give the longest elapsed time; slowness is judged with these.
- **Compound (composite) index**: a multicolumn index; it often contains columns that make the key unique.
- **Response-oriented indexing**: indexing whose objective is that every database call is fast enough, not that particular columns are indexed.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| CPU time added per index level with nonleaf page in buffer pool | 50 microseconds (µs) | 24 |
| Reading a nonleaf page from disk server read cache | about 1 millisecond (ms) | 24 |
| Random read from a disk drive | perhaps 10 ms | 24 |
| Example index: table rows / index row length | 100 million rows with an average length of 100 bytes | 24 |
| Example index: index rows per leaf page (with free space) | 35 index rows per leaf page | 24 |
| Example index: leaf pages | 2,900,000 leaf pages | 24 |
| Example index: nonleaf pages | 85,500 nonleaf pages | 24 |
| Example index total size | about 3,000,000 4 K pages, which requires 12 GB | 25 |
| Next-to-leaf level size | 83,000 × 4 K, which is 332 megabytes (MB) | 25 |
| Upper levels size | roughly 2500 × 4 K = 10 MB | 25 |
| Access to any row in the six-level index | between 10 and 20 ms | 25 |
| Disk server read cache size assumed | 64 GB | 24 |
| Moving an index row 20 years ago | 6 × 30 ms = 180 ms | 26 |
| Moving an index row today (nonleaf pages in memory) | 2 × 10 ms = 20 ms | 26 |
| Updating a volatile column that is the last column of a unique compound index | adds only 10 ms | 26 |
| Indexed volatile column becomes an issue when updated | more than 10 times a second | 27 |
| Typical improvement with the manual algorithms | two orders of magnitude | 28 |
| Effort per case with the methods of Ch 4, 5, 7, 8 | as little as 5 or 10 min | 28 |

## Worked Example
**Six-level index (Figure 1.1).** 100,000,000 index rows of 100 bytes, 35 per leaf page, no key truncation in nonleaf pages (also 35 entries): 2,900,000 leaf pages, then 83,000, 2,400, 70, 2 and 1 pages. Leaf pages (almost 12 GB) are read from disk (10 ms); the 332 MB next level may stay in the 64 GB disk server cache or a 4 GB index buffer pool; the upper 10 MB almost certainly stays in the buffer pool. Result: any of the 100 million rows costs 10 to 20 ms, even if the index is disorganized. Conclusion: an arbitrary limit on index levels makes no sense.

**DB2 browsing transaction.** Installation average local response 0.2 s; one browsing transaction regularly over 30 s, worst a couple of minutes, on a 2-million-row table. Causes: the volatile column STATUS (updated up to twice a second), ANDed to five other predicates, was left out of the index on purpose; and an ORDER BY needed a sort, because an extra index was feared for INSERT load. Fix: one new index with the five columns and STATUS at the end. Longest response went from a couple of minutes to under a second; UPDATE and INSERT were not compromised and the drive was not overloaded.

## Anti-patterns
- **"No more than five index levels"**: based on the obsolete assumption that only the root page stays in memory.
- **"No more than six indexes per table"**: makes a handful of statements run badly with no way to fix them; all SQL must run acceptably, and if that needs 10 indexes, create 10.
- **"Volatile columns should not be indexed"**: with nonleaf pages in memory a move costs about 20 ms, and a volatile column placed last in a unique compound index never moves to another leaf page.
- **Rejecting a reasonable request for a new index intuitively**: disk drive load and maintenance speed still cap the number of indexes, but the ceiling is far higher than 20 years ago.
- **Leaving indexing to production experiments**: creating an index on a production table carries risk and makes updaters wait while CREATE INDEX scans the table; indexing should be in good shape before production and finalized soon after cutover.
- **Column-oriented rules ("index all restrictive columns", "index design is an art")**: vague, and they ignore the statement being served.

## Key Takeaways
1. Judge every SELECT with its worst input, not the average one.
2. Assume nonleaf pages are in memory: cost an index access as one leaf-page read (about 10 ms from disk), not one read per level.
3. Put a volatile column at the end of an index, never first, when it is needed for a predicate.
4. Do not cap the number of indexes or levels by rule; cap it by measured maintenance cost and disk load.
5. Use the QUBE and BQ to find slow statements, and the three-star approach to design their indexes.

## Connects To
- **Ch 2**: pages, buffer pools and the 10 ms / 1 ms / 0.1 ms I/O figures used here.
- **Ch 4**: the three-star index and candidate algorithms.
- **Ch 5**: QUBE and the Basic Question.
- **Ch 11**: disorganized indexes and leaf page splits.
- **Ch 16**: why automated index design tools spread slowly.
