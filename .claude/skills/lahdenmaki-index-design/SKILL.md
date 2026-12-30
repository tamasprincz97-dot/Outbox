---
name: lahdenmaki-index-design
description: Design or compare indexes for a SQL statement using Lahdenmäki and Leach's three-star method, worst-case selectivity, and calibrated QUBE or CQUBE estimates. Verify DBMS-specific plan behavior separately.
---

<!-- argument-hint: [topic, term, or chapter number] -->

# Relational Database Index Design and the Optimizers
**Authors**: Tapio Lahdenmäki, Michael Leach (Wiley, 2005) | **Pages**: ~327 | **Chapters**: 16 | **Generated**: 2026-11-19

## How to Use This Skill
- **Without arguments**: the core frameworks below.
- **With a topic or term**: find it in the Topic Index, read that chapter file, then answer.
- **With a chapter** (`ch05`): read that chapter file.

Read the chapter file before answering anything not stated in the core section.

---

## Core Frameworks and Mental Models

### Judge with the worst input
- Judge with the worst input (the values giving the longest elapsed time), never the average. Estimate the compound predicate's worst-case filter factor as a whole; do not multiply FFs of correlated columns. (Ch 1, Ch 3)
- Random table reads dominate cost: through any index but the clustering one, each row costs a random read unless the index is fat. (Ch 2, Ch 3)

### The three stars and the ideal index
- **First star**: relevant index rows adjacent (thin slice). **Second star**: rows in ORDER BY order (no sort). **Third star**: all columns the SELECT references (index only; often the most important). Three stars = ideal index; third star = fat index. (Ch 4)
- **Matching vs screening**, left to right: a column with a simple enough predicate matches; a range predicate ends matching; later predicate columns screen, removing table reads without thinning the slice. (Ch 3)
- **Candidate A**: (1) equal-predicate columns that are not too difficult, any order; (2) the column of the most selective range predicate (lowest worst-input FF); (3) ORDER BY columns in order, with DESC, skipping those already picked; (4) all remaining SELECT columns, nonvolatile first. No sort means it is a three-star index. (Ch 4)
- **Candidate B** (when A sorts): (1) equal-predicate columns; (2) ORDER BY columns; (3) remaining SELECT columns. Choose with the QUBE: B when the program fetches one screen (no sort, so no full materialization), A when it fetches everything. (Ch 4)
- Only Boolean-term, indexable predicates may enter steps 1 and 2. Put the most selective IN column in step 1 of A, never in B. Check suspicious predicates (functions, negation, LIKE with host variables, OR) with EXPLAIN. (Ch 6)

### Basic Question and the order of fixes
- **BQ**: is there an existing or planned index containing all columns referenced by the WHERE clause (a semifat index)? A yes only guarantees screening: index (A, B, C) passes for `WHERE B = :B AND C = :C` but needs a full index scan. (Ch 5)
- If no: (1) add the missing predicate columns at the end of an existing index (semifat); (2) add the rest of the SELECT columns (fat); (3) only then design a new best index with candidates A and B. Without a measurement or estimate, choose fat and watch exception reports after cutover. (Ch 5)
- Add columns only at the end; inserting or reordering can cost existing SELECTs matching columns or add a sort. Drop an index that is a prefix of a wider one, even if unique. (Ch 4, Ch 5)
- A fat extension is often adequate; a new three-star index pays off near 100,000 sequential touches per slice, or on CPU for a frequent SELECT. (Ch 6, Ch 15)

### QUBE
- The book's worked example uses `LRT = TR × 10 ms + TS × 0.01 ms + F × 0.1 ms`. A touch reads one index or table row. The first of a slice is random (TR), and each following touch is sequential (TS). F counts successful FETCHes and absorbs sort cost in this model. (Ch 5)
- Before ranking candidates on another system, measure random touches, sequential touches, and fetch or sort work separately under representative cache and load conditions. Use the resulting relative costs and check the ranking against observed plans and timings. (Ch 15)
- Counting rules: ignore nonleaf pages; go straight to the first slice row; count skip-sequential touches as random; assume perfect index and table order. An upper bound assuming no queuing but disk, drives 15–35% busy, 40 MB/s, rows not much over 500 bytes. (Ch 5, Ch 15)
- Alarm: worst-input LRT over about 2 s for a transaction; at most 1–2 s between batch commit points. Report one significant digit. (Ch 5, Ch 16)
- Before rejecting a cheap alternative, recost pool hits (small tables, hot spots, comebacks, resident objects) at 0.1 ms per random touch; skip-sequential is `P × 10 ms + (T − P) × 0.01 ms`. (Ch 15)
- **CQUBE**: `CPU = 100 µs × TR + 5 µs × TS + 100 µs × F + 10 µs × RS` (RS = sorted rows). Random-touch CPU ranges 10–100 µs (table), 20–300 µs (index): decide with ranges. (Ch 15)

### Filter factor pitfall
- The worst input may be an empty result when all hold: no sort, the transaction responds after the first screen, not all predicate columns match. QUBE both the largest and the empty result; prefer the first star. (Ch 6)

### Joins
- Assume a join method and order first. NLJ outer = lowest number of local rows (rows × maximum FFs); check ORDER BY, small tables, clustering. Index as single-table cursors in that order; the inner table needs a fat index starting with the join column. (Ch 8)
- **BJQ**: is there an index containing all local predicate columns of all tables? If not, inner random touches remain even with ideal indexes; cure with denormalization (downward copy, or an upward high-water-mark column) or with merge scan / hash join, costed as `2 × (rows1 + rows2) × 0.01 ms` for sort and merge. (Ch 8)
- Star joins: Cartesian product of dimension keys, then the fact table through a fat index led by the most selective FK; summary tables beyond that. (Ch 9)
- Replace index ANDing with a fat index in operational SQL; index ORing turns non-BT ORs into a few slices. (Ch 10)

### What an index costs
- About 10 ms per index per inserted or deleted row; an update costs +10–20 ms per index whose columns change. Indicator `L = N × I / D` (RAID 5): below 1 no issue, 1–10 noticeable, above 10 a problem. Space ≈ 1.5 × rows × index row length. Put volatile columns last. (Ch 1, Ch 4, Ch 5)

### Reorganization
- Slice scan after splits: `(1 + LPSR × A/B) × ORIG`; at A/B = 100, LPSR 1% doubles it, so keep LPSR below 1%. Size free space for X = 5 new rows per leaf page; reorganize when about a third of it is used. Short rows (< 2% of page): P = 10%, reorganize at 5% growth. Medium (2–5%): P = 5 × row length / page size, G = 33 × P / (100 − P). Ever-increasing keys need no free space. (Ch 11)

### Reactive tuning
- Culprit = long service time; victim = queuing for what a culprit holds. Fix promising culprits, then lock victims. Call-level filters: ET > 200 ms; ET/PR < 10 ms (else probably a victim); PR/F > 5 (probable promising culprit). Set the alarm limit for lock utilization u at no more than 0.1 (the object is locked 10% of the time). (Ch 7)
- Optimizer misestimates: default range FF (e.g. 1/3), 1/CARD on skewed columns, interpolated partial-key cardinalities. Make the good index better and collect all partial-key cardinalities before hints; watch a new index being picked by another statement. (Ch 14)

---

## Chapter Index
| # | Title | Pages | Key frameworks |
|---|---|---|---|
| [ch01](chapters/ch01-introduction.md) | Introduction | 20–29 | Worst input, obsolete indexing myths |
| [ch02](chapters/ch02-table-and-index-organization.md) | Table and Index Organization | 30–47 | I/O costs, queuing, prefetch, bitmaps |
| [ch03](chapters/ch03-sql-processing.md) | SQL Processing | 48–65 | Matching/screening, filter factors, materialization |
| [ch04](chapters/ch04-ideal-index-for-a-select.md) | Deriving the Ideal Index for a SELECT | 66–81 | Three stars, candidates A and B, index cost, L |
| [ch05](chapters/ch05-proactive-index-design.md) | Proactive Index Design | 82–104 | BQ, QUBE, semifat and fat |
| [ch06](chapters/ch06-factors-affecting-index-design.md) | Factors Affecting the Index Design Process | 105–121 | Difficult predicates, BT, IN, FF pitfall |
| [ch07](chapters/ch07-reactive-index-design.md) | Reactive Index Design | 123–150 | Spike report, culprits, victims |
| [ch08](chapters/ch08-indexing-for-table-joins.md) | Indexing for Table Joins | 152–201 | NLR, BJQ, NLJ vs MS/HJ, denormalization |
| [ch09](chapters/ch09-star-joins.md) | Star Join Considerations | 202–211 | Fact table last, summary tables |
| [ch10](chapters/ch10-multiple-index-access.md) | Multiple Index Access | 212–218 | ANDing pitfalls, ORing, bitmaps |
| [ch11](chapters/ch11-indexes-and-reorganization.md) | Indexes and Reorganization | 220–246 | LPSR, BINOMDIST, free space rules |
| [ch12](chapters/ch12-dbms-specific-restrictions.md) | DBMS-Specific Indexing Restrictions | 248–252 | Column/length limits, latches, null suppression |
| [ch13](chapters/ch13-dbms-specific-options.md) | DBMS-Specific Indexing Options | 254–261 | INCLUDE, function-based, skip scan, MDC |
| [ch14](chapters/ch14-optimizers-are-not-perfect.md) | Optimizers Are Not Perfect | 262–283 | Unseen paths, wrong FF estimates, hints |
| [ch15](chapters/ch15-additional-estimation-considerations.md) | Additional Estimation Considerations | 284–305 | QUBE assumptions, pool hits, CQUBE |
| [ch16](chapters/ch16-organizing-the-index-design-process.md) | Organizing the Index Design Process | 306–311 | Nine steps, roles, design tools |

## Topic Index
- **Assisted random reads (list prefetch, data block prefetching)** → ch02, ch15
- **Basic Join Question (BJQ)** → ch08, ch07, ch16
- **Basic Question (BQ)** → ch05, ch16
- **BINOMDIST split model** → ch11
- **Bitmap indexes** → ch02, ch10
- **Block indexes (multidimensional clustering)** → ch13, ch02
- **Boolean term predicates** → ch06, ch14
- **Buffer pool, subpools** → ch02, ch15
- **Call-level exception monitoring** → ch07, ch16
- **Candidate A and B** → ch04, ch05, ch06
- **Cardinality of partial index keys** → ch14
- **Cartesian join** → ch08, ch09
- **Clustered vs clustering index** → ch02, ch11
- **Correlated columns, compound filter factor** → ch03, ch14
- **CQUBE, CPU coefficients and calibration** → ch15
- **Culprits and victims** → ch07
- **Data-partitioned secondary indexes** → ch13
- **Default filter factors, skewed distributions** → ch14, ch08
- **Denormalization, downward and upward (high-water mark)** → ch08
- **Difficult predicates** → ch06, ch14
- **Drive load, indicator L, insert cost** → ch04
- **Ever-increasing keys** → ch04, ch11, ch12
- **EXPLAIN review** → ch07, ch16
- **Fat index** → ch04, ch05
- **Filter factor** → ch03
- **Filter factor pitfall** → ch06, ch08, ch16
- **Free space (PCTFREE, FILLFACTOR)** → ch11, ch12
- **Function-based indexes** → ch13, ch12
- **Hash join** → ch08, ch15
- **Hints** → ch14
- **Hot spots** → ch11, ch15
- **Ideal (three-star) index** → ch04
- **IN predicates** → ch06
- **Index ANDing** → ch10, ch02
- **Index locking, latches, row length limits, backward reads** → ch12, ch13
- **Index ORing** → ch10, ch14
- **Index row suppression (nulls)** → ch12, ch13
- **Index skip scan** → ch06, ch13
- **Index slice** → ch03
- **Index-organized tables, rows in leaf pages** → ch02, ch11
- **Leaf page splits, LPSR, LLPSR** → ch11
- **LIKE predicates** → ch06
- **Local response time (LRT), alarm limits** → ch05, ch07, ch16
- **LRT-level exception monitoring, spike report** → ch07, ch16
- **Matching columns** → ch03
- **Merge scan** → ch08
- **Multiple thin index slices, auxiliary table** → ch06
- **Nested-loop join** → ch08
- **NLR (number of local rows)** → ch08
- **Nonkey (INCLUDE) columns** → ch13, ch11
- **Nonleaf pages in memory, index levels, key truncation** → ch01, ch15, ch13
- **Number of indexes per table, version 0 indexes** → ch01, ch04, ch16
- **Optimizer cost estimates** → ch14
- **OR predicates, cursor splitting** → ch14, ch06
- **Pool hits, comebacks, residency time** → ch15, ch14
- **QUBE** → ch05, ch15
- **RAID 5, RAID 10** → ch04, ch02
- **Really difficult (stage 2) predicates** → ch14, ch03
- **Reorganization rules, table free space** → ch11
- **Screening columns** → ch03
- **Semifat index** → ch05, ch06
- **Skip-sequential** → ch02, ch15
- **Sort cost, early materialization** → ch04, ch15, ch03
- **Star joins, fact and summary tables** → ch09, ch10
- **Statistics, access path chosen once or each time** → ch03, ch14
- **Superfluous indexes** → ch04
- **Touch** → ch05
- **Tuning potential** → ch07
- **Volatile columns** → ch01, ch04, ch11
- **Worst input** → ch01, ch03, ch05

## Supporting Files
- [glossary.md](glossary.md): key terms with definitions
- [patterns.md](patterns.md): techniques and procedures
- [cheatsheet.md](cheatsheet.md): decision rules, formulas and thresholds

---

## Scope & Limits
- Written in 2005 for the DB2 (z/OS, LUW), Oracle and SQL Server versions of that time. PostgreSQL is not covered: translate the product-specific Ch 12, Ch 13 and parts of Ch 14.
- QUBE and CQUBE coefficients are historical examples. The counting method is reusable. Absolute and relative touch costs depend on the storage, cache state, and workload.
- Page numbers are PDF pages, about 17 to 19 ahead of the printed numbers.
- The source PDF lacks printed pages 81 and 114, so Table 5.1 and the opening of the promising-culprit section are missing.
- Figures were not read, and the chapter exercises are left out.
