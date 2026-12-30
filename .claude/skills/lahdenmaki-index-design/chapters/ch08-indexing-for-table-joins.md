# Chapter 8: Indexing for Table Joins
*Relational Database Index Design and the Optimizers, pages 152–201*

## Core Idea
Join indexes can only be designed against an assumed join method and table access order. In a nested-loop join the killer is the number of random touches to the inner table or its index, which even ideal indexes cannot remove. Remove it with the Basic Join Question (all local predicates in one index, denormalizing if needed) or with a merge scan or hash join.

## Frameworks and Mechanisms

### Join methods
- **Nested-loop join (NLJ)** (SQL Server: loop join): for each outer row that satisfies its local predicates, find the inner rows and check theirs. Best with PK = FK joins, foreign key indexes, a result that is not exceptionally large, and ideally all local predicates on one table.
- **Merge scan (MS)** (Oracle sort-merge, SQL Server merge join): scan each table or index for its local rows, sort into join order if needed, merge. No table page is touched twice. It beats NLJ when (1) there is no join-column index, (2) the result is very large, or (3) more than one table has local predicates with low filter factors.
- **Hash join (HJ)**: MS with hashing instead of sorting. The smaller set is hashed into a temporary table on the join columns; the other set probes it. MS wins if both inputs come presorted from indexes; otherwise HJ tends to win, especially when one set fits in memory. If both sets are large, the hash table is partitioned and the other set is scanned several times. Oracle, SQL Server and DB2 for LUW tend to choose HJ; DB2 for z/OS has no HJ but may use a hybrid join (nested loop + list prefetch).
- **QUBE for MS/HJ**: the scans cost as usual; sort and merge cost 0.01 ms per row each: **2 × (rows1 + rows2) × 0.01 ms**. Leave out an input's sort term when it already arrives in join order. Cost HJ the same way.

### Program join vs SQL join
With the same access path the disk I/O is identical; the SQL join only saves SQL calls, which matters when CPU dominates. An outer join forces the preserved table first.

### Predicting the table access order
NLJ rule of thumb: **the outer table is the one with the lowest number of local rows (NLR)**, which is rows × the **maximum** filter factors of its local predicates. The rule ignores (1) ORDER BY (another order may avoid the sort), (2) very small tables (buffer-resident, random touch under 0.1 ms) and (3) clustering ratio. It also ignores the filter factor pitfall, which is risky when one order avoids a sort and the program fetches only part of the result. Write the assumed method and order down ("on the wall"). Then design indexes as if the program used single-table cursors in that order. The NLJ inner table usually needs a fat index that starts with the join column.

### Basic Join Question (BJQ)
**Is there an existing or planned index that contains all the local predicate columns?** That means the local predicates of all the tables. Purpose: touch an inner table or index only when its rows are needed. If no table holds them all, the only cure for the unproductive inner TRs is redundant columns, so that one table holds them all (maintained by triggers). Apply it when a join is written or generated and when tables are designed.

### Ideal indexes per join method
NLJ outer table and both MS/HJ inputs: a fat index with a very thin slice. NLJ inner table: the same, plus the join column, without excessive TRs. MS outer input: the join column right after the equal-predicate columns, so no work file or sort is needed. A range predicate in front of it breaks the order.

### More than two tables, subqueries, unions
Avoid access orders that need a Cartesian join (no common columns), even if the NLR rule suggests one. Mixed plans work: NL for one pair into a work file, then MS/HJ. Optimizers often rewrite subqueries as joins. Otherwise noncorrelated subqueries run innermost first (through a temporary table) and correlated ones run outermost first. Index for the fastest order, and rewrite the statement or use a join if the optimizer misses it. UNION branches are optimized one at a time, so index each SELECT; UNION with ORDER BY causes early materialization.

### Table design for joins
- **Downward denormalization**: copy a parent column into the child (CCTRY into INVOICE). Predict the worst-case index touches when the copy is updated: a customer with 1000 invoices who moves country costs 2000 random index touches, up to 20 s.
- **Upward denormalization**: put summary data in the parent so that the NLJ skips parents with no qualifying child. CLARGE flag: hard to maintain, and a redefinition means a massive batch. CTOTAL_IEUR: 2 random touches per invoice INSERT/DELETE, and some probes are still unproductive. CMAX_IEUR: no unproductive probes. **CHWM_IEUR** (high-water mark) is best: it must be at least the largest current value. An INSERT updates it only when the new IEUR is higher (one random touch to the CUST index per insert); a periodic refresh lowers it after deletes.
- **Cost**: the I/O to update the redundant column and an index. Downward denormalization can move many index rows in one UPDATE; upward denormalization adds I/O to many writes (an issue above about 10 a second). Both trade some integrity for speed. Try the best fat indexes for NLJ and MS/HJ and memory-resident indexes first.
- **Unconscious table design**: 1:1 or 1:C splits (CUST_BASIC/PRIVATE/COMPANY/DEATH) turn one random touch into at least two, and single-table queries into non-BJQ joins. Missing data is not a normalization violation. Splitting a 1.5 GB table saves under $75 a month. Whoever proposes the split carries the burden of proof.

## Key Concepts
- **Local / join predicate**: a predicate on one table / a predicate that connects tables (usually PK = FK).
- **Outer / inner table**: the table read first / the table probed per outer row.
- **Fuzzy indexing**: indexing join and local columns with no assumed access path.
- **Optimistic table design**: refusing all redundancy.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Example 8.1 (CUST outer, 20 rows) | 230 ms + 0.2 ms + 2 ms = 232 ms | 154 |
| Full scan, 1M rows | 1 × 10 ms + 1 m × 0.01 ms = 10 s | 161 |
| Table scan beats nonfat nonclustered index scan | filter factors greater than 0.1% | 161 |
| Sort cost | 0.01 ms per row | 162 |
| A, current indexes | 2070 s = 35 min | 162 |
| B, current indexes | 600 s = 10 min | 164 |
| Optimizer default range FF | 33 or 50% | 165 |
| A, ideal indexes | 1011 s = 17 min | 168 |
| B, ideal indexes | 2 s + 202 s = 3.5 min | 169 |
| B+, one screen | 14 ms + 2 s = 2 s | 173 |
| BJQ index, one screen | 210 ms + 0.2 ms + 2 ms = 0.2 s | 177 |
| Redundant CCTRY space | 1.5 × 40,000,000 × 3 bytes = 180 MB | 177 |
| Small-table random touch | less than 0.1 ms | 179 |
| MS/HJ, current indexes | 10 s + 200 s + 2.6 s = 200 s = 3.5 min | 184 |
| MS/HJ, ideal indexes | 1 s + 0.2 s + 0.6 s = 1.8 s | 186 |
| TS vs TR | 1000 rows sequentially in the time it takes to access one row randomly | 187 |
| 3-table NLJ, best order | 70,000 × 10 ms = 700 s | 189 |
| 3-table NL + MS/HJ | 30 s | 191 |
| High-water mark, 20 FETCHes | 20 × 10 ms + 20,000 × 0.01 ms + 20 × 0.1 ms = 0.4 s | 197 |
| Upward denormalization load | more than 10 INSERTs or UPDATEs per second | 197 |

## Worked Example
**Case study.** CUST has 1,000,000 rows and INVOICE 20,000,000 (20 per customer). Find the large invoices (IEUR > :IEUR) of one foreign country (CCTRY = :CCTRY), ORDER BY IEUR DESC. Worst filter factors: CCTRY 10%, IEUR 0.1%, so the result is 2000 rows. Indexes: CUST (CNO) clustering, CUST (CCTRY), INVOICE (INO), INVOICE (CNO) clustering. Program A: CUST outer. Program B: INVOICE outer. Program C: a join cursor.

1. **Current indexes, NLJ.** A: the CCTRY index needs 100,001 TR = 1000 s, so a table scan is better (20 s with the FETCHes). The inner step makes 100,000 × (1 random index + 1 random table touch) = 200,000 TR + 3,900,000 TS = 2050 s. **A = 35 min.** B: scan INVOICE (200 s), then 20,000 large invoices × 2 TR into CUST (400 s). **B = 10 min**, with no IEUR index at all. C: with a default IEUR filter factor the optimizer probably takes A's order, 35 min.
2. **Ideal three-star indexes, NLJ.** A: (CCTRY, CNO, CNAME, CTYPE) + (CNO, IEUR DESC, INO); still 100,000 inner TR, **17 min**. B: (IEUR DESC, INO, CNO) + (CCTRY, CNO, CNAME, CTYPE); 20,000 TR, **3.5 min**. Inner TRs cap what ideal indexes can do.
3. **One screen per transaction (B+).** Fetch 20 rows with no sort (ORDER BY IEUR DESC, INO) and save the last IEUR and INO. The next transaction opens CURSORI1 (`IEUR = :IEURLAST AND INO > :INOLAST`) and then CURSORI2 (`IEUR < :IEURLAST`). At CCTRY 10%: 200 index rows and 200 TR, **2 s**.
4. **FF pitfall.** The worst input is now a country with 19 large invoices (≈ 0.1%): the whole 20,000-row slice is scanned with 20,000 TR, **3.5 min**.
5. **BJQ fix.** Copy CCTRY into INVOICE and index (CCTRY, IEUR DESC, INO, CNO): 1 TR + 19 TS, then 20 TR into (CCTRY, CNO, CNAME, CTYPE). **0.2 s** for any input. The cost: 180 MB of disk, and 60 × 10 ms = 0.6 s when a customer changes country.
6. **MS/HJ.** Current indexes: scan both tables (10 s + 200 s), sort and merge 2(100,000 + 20,000) × 0.01 ms = 2.4 s, fetch 2,000 × 0.1 ms = 0.2 s (together 2.6 s), **3.5 min**. Ideal indexes: (CCTRY, CNO, CNAME, CTYPE) returns rows in CNO order because CCTRY is an equal predicate. (IEUR DESC, CNO, INO) has two stars; candidate B (CNO, IEUR DESC, INO) would scan 1000 times as many rows. Scans 1 s + 0.2 s, sort only the invoice side 2(20,000) × 0.01 ms = 0.4 s, fetch 0.2 s: **1.8 s**, with no program change or denormalization.

| Variant | A | B/C NLJ | C MS/HJ |
|---|---|---|---|
| Current indexes | 35 min | 10 min | 3.5 min |
| Ideal indexes | 17 min | 3.5 min | 1.8 s |
| Ideal, one screen | | 2 s | |
| Ideal, one screen, FF pitfall | | 3.5 min | |
| BJQ ideal, one screen, FF pitfall | | 0.2 s | |

MS/HJ wins because it removes the inner random touches and uses fast sequential reads. If 2 s is too slow, use an NLJ that satisfies the BJQ.

**Three tables.** ITEM (100,000 rows, FF 1%), INVOICE_ITEM (50,000,000 rows, no local predicate), INVOICE (20,000,000 rows, FF 0.1%). The NLR order needs a 20,000 × 1000 Cartesian product. NLJ from INVOICE: 70,000 TR = 700 s; from ITEM: 501,000 TR. Copying the predicate columns into INVOICE_ITEM cuts this to 1000 TR. Pure MS/HJ has to scan 50,000,000 rows (500 s). The best plan without redundancy: NL from ITEM into INVOICE_ITEM (15 s, a 500,000-row work file), then MS/HJ with INVOICE through (IEUR, ...): 5 s for the scans + 10 s for the merge = **30 s**, or 20–30 s with HJ, against 12 min for the nested loop.

## Anti-patterns
- **Fuzzy indexing ("index the join columns")**: makes an NLJ possible, not fast; indexes often need to be fat, and each access order needs its own.
- **Trusting the "obvious" outer table**: customer first was the slowest program.
- **Testing only the largest filter factors**: with one screen per transaction, the low filter factor is the worst case.
- **Forcing the optimizer back to index scans or NLJ**: table scans and MS/HJ are often right now.

## Key Takeaways
1. Fix the join method and order first (lowest NLR outer; check ORDER BY, small tables, clustering), then index as for single-table cursors.
2. Ask the BJQ for every join. If it fails, expect many inner random touches.
3. NLJ inner table: a fat index that starts with the join column. MS outer input: the join column after the equal-predicate columns.
4. If MS/HJ is too slow, denormalize downward or upward (high-water mark), after predicting the update touches.

## Connects To
- **Ch 4–5**: ideal-index candidates, the BQ and the QUBE.
- **Ch 6**: the filter factor pitfall.
- **Ch 7**: the BJQ is the first check for a slow join.
- **Ch 9**: star joins, where Cartesian products are the right plan.
