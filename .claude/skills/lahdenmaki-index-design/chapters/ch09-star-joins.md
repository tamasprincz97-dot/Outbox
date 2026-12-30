# Chapter 9: Star Join Considerations
*Relational Database Index Design and the Optimizers, pages 202–211*

## Core Idea
In a star join, read the huge fact table last. First build a Cartesian product of the qualifying dimension keys, then probe the fact table through a fat index that starts with the most selective foreign key. When that still touches too many rows, only summary tables help.

## Frameworks and Mechanisms
**Star join**: the fact table is far larger than its dimension tables, and the best path joins the dimensions as Cartesian products (they share no columns). A customer table with code tables is not a star join. By the NLR rule the fact table goes innermost.

**Dimension indexes**: begin with one fat index per search column. Sequential touches = product of the matching filter factors × rows, and a range column ends the matching. Full coverage needs k! indexes for k search columns (24 for four). Trace user queries and add indexes with the equal-predicate column first for common combinations: (SEX, DOB, A, B, CNO) gives 2 matching columns and a 0.5 s slice instead of 1 s.

**Access order**: starting from DATE alone (one week, 0.7%) touches 7,000,000 fact rows. Instead, build TEMP1 = DATE × STORE = 7 × 1000 = 7000 rows and TEMP2 = TEMP1 × ITEM = 7,000,000 short rows (under 100 MB). Sort TEMP2 by the fat index columns and merge it with the fact index.

**Fact indexes**: a fat index (DATENO, ITEMNO, STORENO, CNO, EUR). With 1 matching column the slice is 7,000,000 rows (70 s). With 2 matching columns there are 7000 subslices of about 10 rows (71 s). Total star join: a few minutes. Prepare for any query with one fat index per dimension, each starting with that dimension's FK. The cost: 240 GB, $12,000 a month. Fact indexes are often larger than the table, because tables are compressed, and non-clustering indexes take random inserts and need 30 or 40% leaf free space. The main risk is unpredictable filter factors: an item group at 10% gives a TEMP2 of 70 million rows.

**Summary tables (query tables)**: denormalized, pre-aggregated fact tables with no joins, feasible up to a few million rows. Weekly sales by (week, item, store) answer in under a minute; by (week, item group, store), in under a second. Refresh time is the limit. They help only if the optimizer can pick the right one (automatic summary tables, materialized views).

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Dimension scan, DOB 10% | 0.1 × 1,000,000 = 100,000 sequential touches | 204 |
| Fat indexes for 4 search columns | 4 × 3 × 2 × 1 = 24 | 205 |
| One-week DATE filter | 7/1000 = 0.7% | 205 |
| TEMP2 rows | 7000 × 1000 = 7,000,000 | 206 |
| 1 MC fact scan | 1 × 10 ms + 7,000,000 × 0.01 ms = 70 s | 207 |
| 2 MC subscans | 70 s + 0.7 s = 71 s | 207 |
| Four fat fact indexes | 4 × 1.5 × 1,000,000,000 × 40 bytes = 240 GB | 208 |
| Their cost | U.S.$12,000 per month | 208 |
| Leaf free space | 30 or 40% | 209 |
| Summary table size | perhaps only a few million | 209 |

## Key Takeaways
1. Put the fact table innermost and Cartesian-join the qualifying dimension keys first.
2. Give the fact table one fat index per dimension, and budget the space and free space for it.
3. When tens of millions of fact rows qualify, build summary tables that the optimizer can pick.

## Connects To
- **Ch 8**: the NLR rule and Cartesian joins.
- **Ch 10**: ANDing on query tables; why thin indexes fail on fact tables.
