# Chapter 12: DBMS-Specific Indexing Restrictions
*Relational Database Index Design and the Optimizers, pages 248–252*

## Core Idea
Index design is mostly DBMS-independent (the key decision is which columns to copy into the index), but product limits on column count, row length, padding, locking and null suppression decide whether a fat index is practical.

## Frameworks and Mechanisms

### Number and length of index columns
- Products allow 16 to 64 index columns. A "5 columns maximum" rule has no technical basis; the real constraints are length limits and leaf page splits.
- Total key length limits grow with new versions (DB2 for z/OS: 255 bytes in V7, 2000 bytes in V8).
- The next practical limit is the leaf page: if the free space cannot hold at least two new rows, splits start soon after reorganization (Ch 11). Without end-of-index inserts, rows longer than 20% of the leaf page imply frequent reorganization.

### Variable-length columns
- A DBMS that pads VARCHAR to maximum length in the index makes fat indexes too long (why fat VARCHAR indexes were rare in DB2 for z/OS V7; V8 added `NOT PADDED`). Packages that use VARCHAR for all nonnumeric columns (SAP) gain much index tuning potential when VARCHAR stays variable in the index.

### Number of indexes and index size
- Index count limits rarely matter (SQL Server 2000: 249 nonclustered plus 1 clustered). More indexes lengthen access path selection, significant only when cost estimation runs at every execution.
- Maximum index sizes are several gigabytes and rising; partition large indexes to cut utility cost and spread I/O over drives or RAID arrays.

### Index locking
- Locking an index page or subpage from update to commit serializes inserts and becomes a bottleneck (SQL Server 2000 does this; probably not a problem when the lock is row-sized).
- DB2 for z/OS uses latches for physical integrity: held only while a page is read or modified (a fraction of a microsecond); data integrity comes from locking the table row or page (data-only locking) until commit.
- With latches or index key locking, inserts at the end of an index queue only at several thousand inserts per second. "Avoid ever-increasing keys" (e.g. storing time as ss.mm.hh) is a fading myth: an ever-increasing key is good, because the last leaf page stays in the buffer pool (no synchronous reads) and, if rows do not move or grow, needs no free space or reorganization.

### Index row suppression (Oracle)
- Oracle does not index rows whose key columns are all null. Benefits: inserts of null keys skip index maintenance; indexes are smaller. Costs: `IS NULL` cannot use the index, and sort avoidance and index-only access may fail unexpectedly.
- Turn suppression off with a function-based index: `create index cust3 on cust (nvl(fname, 'null'), lname, cno, city)`; then `FNAME = 'null'` reads an index slice.

### Index creation syntax and limits (versions of the time)
| DBMS | Syntax highlights | Page size | Max columns | Max length |
|---|---|---|---|---|
| DB2 for z/OS | `CREATE [UNIQUE] INDEX ... [CLUSTER] ON t (c1 [DESC], ...) PCTFREE n, FREEPAGE n` | 4K | 64 | 2000 data bytes (V7: 255) |
| DB2 for LUW | as above plus `[INCLUDE (ca, cb...)]`, `PCTFREE n` | 4K, 8K, 16K or 32K | 16 | 1024 data bytes |
| Oracle | `CREATE [UNIQUE] INDEX ... ON t (c1, c2...) PCTFREE n`; option index-organized table (leaf pages = table) | DB_BLOCK_SIZE 2K–64K | 32 | row max 40% of DB_BLOCK_SIZE |
| SQL Server | `CREATE [UNIQUE] [CLUSTERED|NONCLUSTERED] INDEX ... WITH FILLFACTOR = f` (= 100 − PCTFREE); clustered leaf pages = table | 8K | 16 | 900 data bytes |

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Max index columns across products | between 16 and 64 | 248 |
| Contested rule of thumb | Use up to 5 columns in a compound index | 248 |
| DB2 for z/OS key length | V7 the upper limit was 255 bytes | 249 |
| DB2 for z/OS V8 key length | 2000 bytes | 249 |
| Long row threshold (non-end inserts) | longer than 20% of leaf page size | 249 |
| 20% of 4K / 8K page | 800 bytes with 4K pages and 1600 bytes with 8K pages | 249 |
| SQL Server 2000 index count | up to 249 unique nonclustered | 249 |
| Latch hold time | a fraction of a microsecond | 250 |
| End-of-index insert queuing starts | several thousand per second | 250 |
| DB2 LUW max columns | Max 16 index columns | 252 |
| DB2 LUW max length | Max 1024 data bytes | 252 |
| Oracle max columns | Max 32 index columns | 252 |
| Oracle row limit | Index row max 40% of DB_BLOCK_SIZE | 252 |
| SQL Server max length | Max 900 data bytes | 252 |

## Anti-patterns
- **Capping compound indexes at 5 columns because "experts" say so**: the limits are product length limits and split behaviour, not column count.
- **Scrambling ever-increasing keys to avoid lock contention**: obsolete with latches or key locking; it destroys the buffer-friendly append pattern and creates random inserts that need free space and reorganization.
- **Relying on an Oracle index for IS NULL, sort avoidance or index-only access when the key can be all null**: suppressed rows are not in the index; use an NVL function-based index.

## Key Takeaways
1. Check the product's key length limit and padding of VARCHAR before designing a fat index.
2. Keep index rows below about 20% of the leaf page when inserts are not at the end.
3. Prefer ever-increasing keys when the DBMS latches index pages instead of locking them.
4. In Oracle, account for null suppression; use it deliberately or disable it with NVL.

## Connects To
- **Ch 11**: leaf page splits and free space set the practical index row length limit.
- **Ch 13**: INCLUDE columns, index-organized tables, function-based indexes and row suppression used for exception indexes.
