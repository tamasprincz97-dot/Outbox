# Chapter 11: Indexes and Reorganization
*Relational Database Index Design and the Optimizers, pages 220–246*

## Core Idea
Leaf page splits barely hurt single-row lookups, but each split met in a slice scan can add a random I/O, so with A/B = 100 a leaf page split ratio (LPSR) of only 1% doubles slice scan I/O time. Size free space (P) so at least five new rows fit per leaf page (X = 5) and reorganize when about one third of the distributed free space is used.

## Frameworks and Mechanisms

### B-tree basics
- Index row length is about the key columns plus 10 bytes. In a nonunique index the pointers per key are kept in pointer order, so even a million pointers per key do not slow deletes.
- Nonleaf pages stay in pool or read cache, so a single-row SELECT is about two random reads (leaf + table). A slice scan positions on the first qualifying row and follows the leaf chain until the matching predicates fail.

### Inserts and splits
- Table rows go to their home page by clustering key, else a nearby page, worst case the end of the table; existing rows are not moved and real table pages never split.
- A full leaf page splits: half its rows move to a new page, as near as possible, worst case at the end of the index. A split costs one extra synchronous read (10 ms); a new level costs only CPU.
- In a slice scan each split met may add two random touches (out to the moved half and back).

### Slice scan cost after splits
`(1 + (LPSR × A/B)) × ORIG` with LPSR = splits / leaf pages, A = time per random read, B = time per sequentially read page, ORIG = I/O time before splits. It assumes one random I/O per split. The higher A/B, the lower the LPSR alarm limit.

### Insert patterns
1. **End of index (ever-increasing keys)**: no free space or reorganization, if the DBMS does not split the last page. Exceptions: periodic deletes at the front (a creeping index) need reorganization to reclaim space; variable-length rows need free space to grow.
2. **Random inserts**: use the binomial model and the row-length rules below.
3. **Hot spots** (e.g. (BO, DATE): new rows at the end of each BO slice): splits accumulate until each new row per BO is on its own page (20 random touches for the last 20 rows). Tailor intervals per index. If old rows are deleted periodically, do not reorganize after the deletes: "cutting the tails makes room for the growing heads". Or make the index resident: random touches cost about 0.1 ms instead of 10 ms, so it may need no reorganization; a resident semifat index if fat is too expensive.

### Binomial split prediction (random inserts)
- P% = free space requested (PCTFREE 25 in Oracle and DB2 = FILLFACTOR 75 in SQL Server). X = new rows that fit per leaf page after reorganization. Y = rows added since reorganization. Z = leaf pages after reorganization.
- Probability a page is not split: `BINOMDIST(X, Y, 1/Z, TRUE)`; LPSR ≈ 1 minus that.
- Used free space: `F = 100 × Y/(X × Z)%`.
- Figure 11.6 gives LPSR = 1% at: X = 1, F = 15%; X = 2, F = 22%; X = 5, F = 36% (use 33%); X = 6, F = 38%; X = 10, F = 48%; X = 11, F = 47%. Accurate at low LPSR, pessimistic above 10% (each split leaves two half-empty pages).
- Splits come early because random inserts hit pages unevenly: at 2 hits per page on average, nearly 15% of pages get none and 1.2% get 6.

### Growth before REORG
`G = F × (P/(100 − P))`: growth of the data at which reorganization keeps LPSR < 1% (slice scan below 2 × ORIG at A/B = 100). Use it to set the interval for a given P, or P for a given interval (Figure 11.7).

### Rules by index row length (unique index, random inserts, deleted space reusable)
| Rows | Size (4K / 8K page) | Rule |
|---|---|---|
| Short | < 2% (< 80 / < 160 bytes) | P = 10%, reorganize at 5% growth ("P = twice the predicted growth"); or P = 20%, G = 12%; longer: G = 50 × P/(100 − P), or P = 100 × G/(G + 50) for G > 33% |
| Medium | 2...5% (80...200 / 160...400 bytes) | P = 5 × row length / page size (X = 5); reorganize at G = 33 × P/(100 − P) |
| Long | > 5% (> 200 / > 400 bytes) | pick reasonable X (at least 2) and P; read F at LPSR 1% from Figure 11.6; G = F × P/(100 − P) |

Long rows: when frequent reorganization is impossible, raise P, or leave every Nth leaf page empty (FREEPAGE in DB2 for z/OS) so split halves move only a few pages and are often found in pool or cache. For rows that are not this long, prefer high P to empty pages; both slow sequential read. Random index touches rise steeply with inserts when X < 5.

### Special cases
- Nonunique index where every key has many pointers (e.g. SEX): fine until 67% (vs. 33%) of free space is used. If some keys have one pointer, use the unique rules.
- DBMS that keeps deleted row space until reorganization: use gross growth (inserts), not net.

### Volatile index columns
- A leading volatile column whose moves are not random, e.g. (INV_THIS_M, CNO, CNAME), makes a split-bound hot spot: every update moves the row forward. Fixes: resident index with P = 0; a resident semifat index on the volatile column (only when there are many index touches per FETCH and few FETCHes); or reorganize often, perhaps nightly.
- Random moves (ZIPCODE changes) do not cause split problems; reorganization depends only on net growth.
- Put the volatile column as far right as possible: (ITEMNO, STATUS), not (STATUS, ITEMNO). A fixed-length volatile column after the primary key never moves the row. Nonkey columns (Ch 13) never move it either.

### Table disorganization
- Table free space P is used up after growth of `P/(100 − P)`. Overflow rows go nearby (cheap while buffered), then to the end of the table, each costing a random I/O.
- Without a clustering index new rows go to the end: frequent reorganization, or make the index fat, or store table rows in the index. If the table is not in scan order at all, use a fat index: "the order of the table rows does not matter as long as the access path is index only".

### Table rows stored in leaf pages
- **SQL Server 2000 clustered index**: saves table touches and space; INSERTs about 10 ms faster; nonclustered indexes point via the clustered key, so splits need no pointer updates. LPSR grows steeply with long rows unless the key is ever increasing.
- **Oracle 9i Index-Organized Table**: primary key only; secondary indexes hold a direct-pointer first guess plus the primary key; optional overflow area. Reorganize often enough to keep first guesses near 100%.

### Reorganization cost and split monitoring
- Reorganize by full index scan or by full table scan plus sort (like CREATE INDEX). Sort dominates. A simple utility may S-lock the table; a utility that applies logged updates before the sort locks much shorter. If locking forbids frequent reorganization, make volatile indexes resident.
- Predict for indexes on large, insert-heavy tables; monitor the rest. LLPSR (long leaf page splits / leaf pages) beats LPSR because short splits seldom cause random touches; DB2 for z/OS V7 RTS: `100 × REORGLEAFFAR / NACTIVE`. Without LLPSR, exclude ever-increasing keys manually if the DBMS splits the last page.
- A high LPSR only marks suspects (irrelevant for single-row access, maybe for thin slices); the real need is random leaf page reads per SQL call.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Scan of 5000 adjacent leaf pages | 10 ms + 5000 × 0.1 ms = 510 ms | 224 |
| Same with 1% split | 51 × 10 ms + 5000 × 0.1 ms = 1010 ms | 224 |
| Split cost formula | (1 + (LPSR × A/B)) × ORIG | 224 |
| Short row rule | P = 10%; reorganize the index when it has grown by 5% | 226 |
| Recommended X | X = 5 | 227 |
| Split probability | BINOMDIST(X,Y,1/Z,TRUE) | 227 |
| Used free space | F = 100 × Y/(X × Z)% | 228 |
| Model pessimistic above | LPSR >10% | 228 |
| X = 5 reorganize at | no more than 36% | 229 |
| Growth before REORG | F × (P/(100 −P)) | 229 |
| Fast-growing new index | very high P (even 99%) | 230 |
| Medium rows | G = 33 × (P/(100 −P)) | 231 |
| P for given G | P = 100 × G/(G + 50) | 232 |
| X = 1 | LPSR = 4.5% | 235 |
| Table free space used up | P/(100 - P) = 11% | 239 |
| Table free space for 10% growth | at least 20% | 239 |
| Reorg by table scan per million rows | 4 min | 243 |
| Sort CPU | 10 s for one million rows | 243 |
| LLPSR | (100 × REORGLEAFFAR / NACTIVE) | 243 |
| Weekly report | LPSR >1% | 243 |
| Thin slice | less than 1000 rows | 244 |

## Diagnostics and Procedures
**Reorganization frequency for a given P**: short rows: P = 10%, G = 5% (or 20%, 12%); medium rows: P = 5 × row length / page size, G from Figure 11.7; interval = G / growth rate. As a new table grows, recompute: at 10,000 rows/day for 3 years (> 10,000,000 rows) P = 20% gives G = 8%, an 80-day interval.

**P for a given interval**: short rows: (G = 5%, P = 10%), (G = 12%, P = 20%), (G = 33%, P = 40%), above 33% P = 100 × G/(G + 50); medium rows: assume LPSR 1%, X = 5, F = 33%, read P from Figure 11.7 (G = 14% gives P = 30%).

**Weekly split report**:
1. List indexes with LPSR (or LLPSR) > 1%.
2. Confirm with an exception report of slow SQL; many random index reads mean a non-BJQ nested-loop join or a high LPSR with a slice scan.
3. Reorganize all suspects only if reorganization causes no contention and CPU is not charged externally; otherwise only proven ones.
4. Compare LPSR growth with inserts; excess growth means hot spots, consider pinning.

## Worked Example
Batch join CUST (1,000,000) to POLICY (5,000,000) by CNO, nested loop, commit every ~500 FETCHes: LRT = 4 × 10 ms + 12 million × 0.01 ms + 5 million × 0.1 ms = 10 min, valid only in perfect order.
- POLICY grows 10% with P = 10%. Index (CNO, ...) has 150-byte rows; 24 fit after reorganization, 27 in a full page: X = 3, 208,000 leaf pages.
- After 500,000 inserts: F = 80%; BINOMDIST(3,500000,1/208000,TRUE) = 0.78, LPSR 22%; full index scan (1 + 0.22 × 100) × 21 s = 23 × 21 s = 8 min (pessimistic).
- Redesign for G = 10%: P = 23%, X = 7, F = 29%, LPSR 0.1%: 1.1 × 25 s = 28 s.
- The table with P = 10% fills after 11% growth; more than 100,000 far rows add more than 15 min. Use at least 20% table free space.
- If POLICY is clustered by PNO, LRT = 14 h even right after reorganization; make (CNO, ...) fat. Table rows in leaf pages (SQL Server clustered indexes, Oracle IOT for CUST) give 9 min. An 8K IOT page with 6 CUST rows and room for 2 (X = 2) needs reorganization at F = 20%, i.e. 7% growth.

## Anti-patterns
- **Waiting for the free space to be used up**: LPSR reaches 1% after about a third of it at X = 5, much earlier at X < 5.
- **Adding columns without checking row length**: long rows split early; sometimes create a new index instead.

## Key Takeaways
1. Target LPSR < 1%; size P for X = 5 (medium rows) or P = 10%, G = 5% (short rows).
2. Predict splits with BINOMDIST when designing an index on a growing table.
3. Ever-increasing keys need no free space; hot spots need pinning or tailored schedules.
4. Monitor LLPSR or LPSR weekly, then confirm with random leaf reads per call.

## Connects To
- **Ch 13**: nonkey index columns.
- **Ch 15**: comebacks in the same batch job.
