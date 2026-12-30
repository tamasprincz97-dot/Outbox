# Chapter 13: DBMS-Specific Indexing Options
*Relational Database Index Design and the Optimizers, pages 254–261*

## Core Idea
Product options (row suppression, nonkey INCLUDE columns, uniqueness constraints on wider indexes, backward reads, key truncation, function-based indexes, skip scan, block indexes, data-partitioned secondary indexes) change maintenance cost and touch counts; each has a trade-off the designer must count.

## Frameworks and Mechanisms

### Index row suppression for exceptional conditions
- Purpose: not disk savings but eliminating index maintenance for rows that never qualify. Example: gold customers (G = 1, one in a thousand) in CUST of 1,000,000 rows.
- Without suppression, build an index-like table GCUST holding the primary keys of gold customers, maintained by a trigger. It changes only when a gold customer is added or removed, or a customer is promoted or downgraded.
- Oracle: represent ordinary customers by NULL in G so the index holds only gold rows. Faster than GCUST (no join) and no trigger, but using NULL to mean a specific value is not recommended; it may lead to errors in the long run.

### Nonkey index columns (DB2 for LUW `INCLUDE`)
- In (A, B, C, D) with key A, B and nonkey C, D: updating C or D does not move the index row, saving up to one random read (10 ms) per updated table row. If A, B are already unique, updating C or D would not move the row to another leaf page even as key columns.
- Nonleaf pages hold only key columns, so fewer nonleaf pages and a smaller buffer pool to keep them resident.
- Cost: predicates and ORDER BY on nonkey columns lose matching and ordering. For `WHERE A = :A AND B = :B AND C = :C ORDER BY D`: (A,B,C,D) gives MC = 3, SORT = N; (A,B,(C,D)) gives MC = 2, SORT = Y.
- Biggest benefit: adding columns to the primary key index without breaking uniqueness enforcement. Without nonkey columns (or a uniqueness constraint on a partial key), never add columns to the primary key index as key columns, because uniqueness would apply to the whole key; create a separate fat index (CNO, CNAME) instead.

### Constraints to enforce uniqueness (Oracle)
- A PRIMARY KEY constraint can be enforced by index (CNO, CNAME), so the separate CNO index is unnecessary. Use UNIQUE constraints with an index that begins with the candidate key.
- Create such an index without the keyword UNIQUE, even though it is unique.

### Reading an index in both directions
- With backward reads (Oracle, SQL Server, DB2 for LUW for some time; DB2 for z/OS from V8), one index supports browsing both ways without a sort. Otherwise two mirror indexes (CNAME and CNAME DESC) are needed.
- Trick to avoid mirror indexes: save the key values of displayed screens in an auxiliary table; the user cannot go back beyond the start point.
- The facility may need enabling, e.g. `ALLOW REVERSE SCANS` in DB2 for LUW CREATE INDEX.

### Index key truncation
- Nonleaf pages store only the key prefix needed to pick the next-level page (DB2 for z/OS). Like nonkey columns, it reduces nonleaf pages.

### Function-based indexes
- Instead of a redundant upper-case column synchronized by triggers or a generated column, Oracle allows `CREATE INDEX ... ON CUST (UPPER(CNAME), CNO, CITY)`; the optimizer considers it when the predicate uses the same function (`WHERE UPPER(CNAME) BETWEEN :hv1 AND :hv2 ORDER BY UPPER(CNAME)`).
- If the result must show mixed-case CNAME, add CNAME to the index for index-only access: `(UPPER(CNAME), CNAME, CNO, CITY)`.
- Oracle 9i allows expressions and user-written functions in CREATE INDEX; SQL Server 2000 indexes computed columns.

### Index skip scan (Oracle)
- With index (CCTRY, BDATE, CNAME) and `WHERE BDATE = :BDATE` (FF = 0.01%), skip scan reads one slice per CCTRY value, skipping the first column. With a low-cardinality leading column (1,000,000 customers, 20 countries) an index starting with BDATE may be superfluous.
- QUBE comparison: full index scan 10 s; ideal index (BDATE, CCTRY, CNAME) 11 ms; skip scan 201 ms.

### Block indexes (DB2 for LUW V8 multidimensional clustering)
- `ORGANIZE BY DIMENSIONS PRODUCT AND COUNTRY`: the table is stored in blocks of 2–256 consecutive pages, each holding rows with the same values for all dimensions. A block index per dimension points to blocks; a compound block index serves INSERTs; normal indexes serve other single-row operations.
- `WHERE PRODUCT = :P AND COUNTRY = :C` ANDs the two block indexes and reads the blocks: almost all touches sequential.
- Versus a clustered or fat index on (PRODUCT, COUNTRY): inserts do not degrade clustering, so no reorganization. Price: poor space use when dimensions have high cardinality and rare values (many one-row blocks). Can sometimes replace a fat index.

### Data-partitioned secondary indexes (DB2 for z/OS V8)
- For availability, every index on a partitioned table can be partitioned with the data; partitions and their indexes can be reorganized in parallel.
- INVOICE with 500,000,000 rows in 50 partitions by INO: index (CNO, IDATE, IEUR) becomes 50 B-trees, so a query without an INO predicate makes at least 50 random index touches. Add a predicate on the partitioning column range (`AND INO > :INO`) to reduce the B-trees searched.

## Key Concepts
- **Index row suppression**: not creating index entries for rows with a given value (in Oracle: all-null keys).
- **Index-like table**: a small trigger-maintained table of primary keys that stands in for a suppressed index.
- **Nonkey index column**: an INCLUDE column stored in leaf rows only, not part of ordering or uniqueness.
- **Mirror indexes**: ascending and descending copies created when the DBMS cannot read backward.
- **Index key truncation**: storing only distinguishing key prefixes in nonleaf pages.
- **Index skip scan**: reading one slice per value of a leading column that has no predicate.
- **Block index**: index pointing to MDC blocks rather than rows.
- **Data-partitioned secondary index**: a secondary index split into one B-tree per table partition.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Gold customers | one customer out of every thousand | 255 |
| Saved by nonkey column update | one random read from the disk drive (10 ms) | 256 |
| Key vs nonkey index | MC = 3 SORT = N vs MC = 2 SORT = Y | 256 |
| Skip scan filter factor | 0.01% | 259 |
| Full index scan | 1 × 10 ms + 1,000,000 × 0.01 ms = 10 s | 260 |
| Ideal index | 1 × 10 ms + 100 × 0.01 ms = 11 ms | 260 |
| Index skip scan | 20 × 10 ms + 100 × 0.01 ms = 201 ms | 260 |
| MDC block size | 2–256 pages | 260 |
| Data-partitioned index, no partition predicate | minimum number of random index touches will be 50 | 261 |

## Worked Example
Index skip scan for `SELECT CCTRY, CNAME FROM CUST WHERE BDATE = :BDATE` (1,000,000 rows, 20 countries, FF 0.01%, 100 result rows):
- Full scan of (CCTRY, BDATE, CNAME): TR 1, TS 1,000,000, about 10 s.
- Ideal (BDATE, CCTRY, CNAME): TR 1, TS 100, about 11 ms.
- Skip scan of (CCTRY, BDATE, CNAME): TR 20 (one per country), TS 100, about 201 ms.
Conclusion: when the leading column has low cardinality, skip scan gets within a factor of about 20 of the ideal index, which may make a separate index unnecessary.

## Anti-patterns
- **Adding key columns to the primary key index without nonkey support**: uniqueness is then enforced on the whole key, allowing duplicate primary keys.
- **Putting predicate or ORDER BY columns into INCLUDE**: they lose matching and ordering, adding a sort.
- **Using NULL to encode a business value for suppression**: risks errors in the long run.
- **Querying a data-partitioned index without a partition-column predicate**: one random touch per partition.
- **Maintaining a redundant upper-case column when a function-based index is available.**

## Key Takeaways
1. Put columns only needed for index-only access into INCLUDE; keep WHERE and ORDER BY columns in the key.
2. Use nonkey columns or a PRIMARY KEY/UNIQUE constraint to make the primary key index fat.
3. Use suppression (or a trigger-maintained index-like table) for exception indexes to avoid maintenance.
4. Count skip scan as one random touch per leading-column value.
5. With data-partitioned indexes, add a partition-key predicate.

## Connects To
- **Ch 11**: nonkey columns avoid index row moves; MDC avoids reorganization; key truncation and nonkey columns shrink nonleaf pages.
- **Ch 12**: syntax and limits (INCLUDE, ALLOW REVERSE SCANS, Oracle null suppression and NVL).
