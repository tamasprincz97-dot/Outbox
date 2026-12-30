# Chapter 10: Multiple Index Access
*Relational Database Index Design and the Optimizers, pages 212–218*

## Core Idea
Index ANDing stands in for a missing fat index; replace it in operational SQL. Index ORing is useful: it turns OR predicates that force a full scan into a few short slices.

## Frameworks and Mechanisms
**Index ANDing (intersection)**: collect the pointers from each index slice, sort each set by page number, merge, then touch only the rows that satisfy all predicates (skip-sequential). A composite index (A, B) needs fewer index touches; a fat index (A, B, C) is best. Three pitfalls:
1. Too many sequential touches when one predicate has a high filter factor (SEX = 'M' touches half a million rows).
2. ORDER BY needs a sort, because sorting the pointers destroys the index order.
3. No index-only access: each result row costs a table touch, even if an index is fat.

Use ANDing with thin indexes (one per search column) for **query tables** with unpredictable WHERE clauses, provided the slices hold no more than a few hundred thousand rows. Do not use thin FK indexes on a billion-row **fact table**: the pointer sets are too big to scan and sort.

**Bitmap indexes** make ANDing and ORing much faster for unpredictable queries on very large tables with few or no table touches. A semifat B-tree with the equal-predicate columns first and the range column last is still faster when there are few range predicates (6 matching columns, 100 rows: about 1 s). Bitmaps cost more CPU to read, and single-row writes are slow and disruptive because of locking. Use them when there are too many possible WHERE clauses to give each a good B-tree.

**Index ORing (union)**: for `A = :A OR B BETWEEN :B1 AND :B2` both predicates are non-BT, so without ORing even a fat index (A, B, C) is scanned in full (1,000,000 TS = 10 s). With ORing: 100 + 500 pointers, sort, remove duplicates, 600 TR = 6 s. In EXPLAIN reviews, check for multiple index access; replace harmful ORs with UNION or a split cursor, but do not ban OR.

**SQL Server index join**: merge-joins two indexes into a virtual covering index. It avoids pitfall 3; pitfall 1 and possibly 2 remain. A real covering index avoids all three.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| SEX index touches | half a million | 214 |
| ANDing slice limit | no more than a few hundred thousand rows | 214 |
| Semifat B-tree QUBE | 101 × 10 ms + 100 × 0.01 ms + 100 × 0.1 ms = 1 s | 216 |
| ORing worst case | 600 × 10 ms = 6 s | 217 |
| Full fat-index scan | 1,000,000 × 0.01 ms = 10 s | 217 |

## Key Takeaways
1. Replace index ANDing in operational SQL with a composite or fat index.
2. Use thin indexes with ANDing only for query tables with thin slices.
3. Prefer a semifat B-tree over bitmaps unless the WHERE clauses are too many to index.
4. Make sure every OR operand has an index, so that ORing can avoid the full scan.

## Connects To
- **Ch 6**: non-BT predicates.
- **Ch 9**: query and summary tables, fat indexing like dimension tables.
