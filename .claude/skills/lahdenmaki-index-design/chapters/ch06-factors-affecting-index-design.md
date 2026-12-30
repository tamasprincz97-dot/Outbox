# Chapter 6: Factors Affecting the Index Design Process
*Relational Database Index Design and the Optimizers, pages 105–121*

## Core Idea
Only predicates that are simple enough (Boolean term, indexable) can define an index slice, so leave difficult predicates out of steps 1 and 2 of the candidate algorithm. And the worst input is not always the largest result: when a screen-at-a-time cursor has no sort and not all predicates match, an empty result can be the slowest case (the filter factor pitfall).

## Frameworks and Mechanisms

### Verifying the I/O time estimates
The 10 ms random and 40 MB/s sequential figures assume current hardware with reasonable load. Check them locally: create a table of one million rows of about 400 bytes (assumed sequential time per row 400 bytes / 40 MB/s = 0.01 ms) and time:
- A full table scan with a singleton SELECT that rejects all rows. Prediction: 1 × 10 ms + 1,000,000 × 0.01 ms = 10 s.
- An index scan with 1000 FETCH calls through an index such as (LNAME, FNAME), a 1000-row slice and 1000 synchronous table reads. Prediction: 1000 × 0.01 ms + 1000 × 10 ms = 10 ms + 10 s = 10 s.
Make sure the pages are not in memory or read cache at the start; a couple of hours between measurements on a fairly busy system is probably enough. If measured times are much longer, look for slow disk drives or paths and overloaded drives. Even if not exact, the figures serve as relative indicators.

### Multiple thin index slices
A range predicate column is the last matching column, so with two range predicates (`LNAME BETWEEN ... AND CITY BETWEEN ...`) index (LNAME, CITY, FNAME, CNO) gives MC = 1. To get MC = 2, turn the first range into equal predicates: keep an auxiliary table of the distinct LNAME values (maintained by a trigger), read the qualifying LNAMEs one at a time and open a cursor with `LNAME = :LNAME AND CITY BETWEEN :CITY1 AND :CITY2` for each. EXPLAIN shows MC = 2. Cost depends on the number of slices and rows per slice: each slice costs one random touch.
- 1,000,000 rows, LNAME FF 1%, CITY FF 10%, 50 distinct LNAMEs in the slice: one thick slice 1 × 10 ms + 10,000 × 0.01 ms = 0.1 s; 50 thin slices 50 × (1 × 10 ms + 20 × 0.01 ms) = 0.5 s. Sequential beats skip-sequential here, because each skip may be a random touch.
- 100,000,000 rows, LNAME FF max 10%, CITY FF max 0.01%, result 1000 rows, 50 LNAMEs: thick slice 1 × 10 ms + 10,000,000 × 0.01 ms = 100 s; 50 thin slices still 0.5 s.
Oracle 9i **index skip scan** generates this skip-sequential path itself, one slice per LNAME value with two matching columns.

**Simple is beautiful (and safe)**: the auxiliary table trades integrity risk for speed. A trigger is a program; would it wrongly remove JONES when ALAN JONES is deleted but another JONES remains? Use such tricks only when a quantified estimate proves performance would otherwise be unacceptable, and remember they can make things slower.

### Difficult predicates
**Definition**: a predicate is too difficult for an optimizer if it cannot participate in defining the index slice, that is, cannot be a matching predicate (nonindexable). Typical: column functions (`COL1 CONCAT COL2 > :hv`) and negations (`COL1 NOT BETWEEN :hv1 AND :hv2`). Vendor pitfall lists shrink with each release, but a pitfall may be only partly removed (some variations of a function or arithmetic expression stay difficult). Always check a suspicious predicate with EXPLAIN.

**LIKE**: with host variables, too difficult for many optimizers; the result is correct but the DBMS may scan the whole index. DB2 for z/OS builds two access paths for `COL LIKE :COL` and picks at execution: full index scan for `%XX`, index slice scan for `XX%`, unless a field procedure exists for the column (common for national characters). Use `COL LIKE :COL` only if the optimizer is known to handle it.

**OR and Boolean terms**: with index (A, B), `A > :A AND B > :B` scans one slice defined by A with B screening. `A > :A OR B > :B` cannot use that slice, since a row failing A may pass B; options are a full index scan, a full table scan, or multiple index access if another index starts with B. A predicate is **Boolean term (BT)** if a row can be rejected when that predicate alone is false; otherwise it is **non-Boolean term (non-BT)**. With only ANDs, every simple predicate is BT. **Only BT predicates can participate in defining an index slice, unless the access path is a multiple index scan.** In `SEX = 'M' AND (WEIGHT > 90 OR HEIGHT > 190)` only SEX is BT, so only SEX may enter step 1 of the candidate algorithm. A complex WHERE may need splitting into several cursors with simple WHERE clauses.

**IN**: in DB2 for z/OS V7 only one IN predicate can be matching, but its column need not be the last matching column. For candidate A, put the column of the **most selective IN predicate in step 1**. Example CURSOR66: `A = :A AND B IN (:B1, :B2, :B3)` (FF 0...10%) `AND C > 1 AND E IN (:E1, :E2, :E3)` (FF 0...1%), selecting A..E.
1. Pick A and E. 2. Add C. 3. No ORDER BY columns. 4. Add B and D.
Candidate A = (A, E, C, B, D), or (A, E, C, D, B), (E, A, C, B, D), (E, A, C, D, B). MC = 3: the DBMS reads three slices (A, :E1, C), (A, :E2, C), (A, :E3, C); B IN screens. For MC = 4 (nine slices), split into three SELECTs each with one IN list (`B = :B1`, `B = :B2`, `B = :B3`) combined with UNION ALL; EXPLAIN should show MC = 4 three times. **Candidate B**: do not put IN columns in step 1, or the sequence is destroyed and a sort is needed.

### Filter factor pitfall
The worst input is not always the maximum filter factors. It may arise when all three conditions hold:
1. There is no sort in the access path.
2. The transaction responds as soon as the first screen is built.
3. Not all predicate columns participate in defining the index slice (they are not all matching columns).

Why: without 1 and 2, the whole result table is always materialized (by the DBMS or by the program's FETCHes). Without 3 there is no screening: every row in the slice qualifies, and an empty result is found with one touch. When the pitfall applies, estimate both extremes (largest result and empty or nearly empty result) and take the worse. When the result fits on one screen, the first star (thin slice) is more important than the second (no sort).

## Key Concepts
- **Boolean term (BT)**: a predicate whose falsity alone rejects the row; non-BT predicates cannot define a slice except with multiple index access.
- **Filter factor pitfall**: an empty result costing more than a full screen because the whole slice is scanned with screening.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Sequential time per 400-byte row | 400 bytes/40 MB/s = 0.01 ms | 105 |
| Full table scan check | 1 × 10 ms + 1,000,000 × 0.01 ms = 10 s | 105 |
| Index scan check | 1000 × 0.01 ms + 1000 × 10 ms = 10 ms + 10 s = 10 s | 105 |
| Gap between measurements | a couple of hours | 106 |
| One thick slice (1M rows) | 1 × 10 ms + 10,000 × 0.01 ms = 0.1 s | 108 |
| 50 thin slices | 50 × (1 × 10 ms + 20 × 0.01 ms) = 0.5 s | 108 |
| Result size, 100M rows | 0.01% × 10% × 100,000,000 = 1000 | 108 |
| One thick slice (100M rows) | 1 × 10 ms + 10,000,000 × 0.01 ms = 100 s | 108 |
| Pitfall, large result, index (A, B, C) | 10 ms + 2 ms + 2 ms = 14 ms | 113 |
| Pitfall, empty result, index (A, B, C) | 10 ms + 100 ms + 0 ms = 110 ms | 114 |
| Pitfall, A FF 20% index only | 2 s (200,000 × 0.01 ms) | 114 |
| CURSOR68 (LNAME, FNAME), one screen | 2 s + 2 ms + 2 ms = 2 s | 116 |
| Touches per screen | 20 × (10 + 10) = 400 | 116 |
| CURSOR68 (LNAME, FNAME), empty result | 100 s + 100 ms + 0 ms = 100 s | 117 |
| Three-star index, one screen | 10 ms + 0.2 ms + 2 ms = 12 ms | 117 |
| Difference between worst inputs | about four orders of magnitude | 117 |
| Semifat, 1000 result rows | 210 ms + 2 ms + 2 ms = 214 ms | 118 |
| Semifat, empty | 10 ms + 100 ms + 0 ms = 110 ms | 119 |
| Fat, 1000 result rows | 10 ms + 2 ms + 2 ms = 14 ms | 119 |
| Fat, empty | 10 ms + 100 ms + 0 ms = 110 ms | 119 |
| QUBE equivalence | 20 TRs (200 ms) ... 20,000 TSs | 119 |
| LEE slice | 100,000 index rows ... 1 s (100,000 × 0.01 ms) | 120 |
| Slice scan limit before a three-star index is justified | of the order of 100,000 TSs | 120 |
| Maintenance, three-star new index | I/D + 10 ms U + 10–20 ms | 120 |

## Diagnostics and Procedures
- Check every suspicious predicate (functions, arithmetic, negation, LIKE with host variables, OR, IN) with EXPLAIN for its matching columns.
- For every screen-at-a-time cursor, test the three pitfall conditions; if all hold, run the QUBE for the largest and the empty result. An almost empty result (up to 20 table accesses with a semifat index) is worse still.

## Worked Example
CURSOR68: `SELECT CNO, FNAME FROM CUST WHERE LNAME = :LNAME AND CITY = :CITY ORDER BY FNAME`, at most 20 FETCHes per transaction; 1,000,000 rows; max FF LNAME 1%, CITY 10%; existing indexes (CNO) primary/clustering, (PNO) unique, (LNAME, FNAME). All fail the BQ.
- **(LNAME, FNAME), full screen**: no sort, so FETCH-by-FETCH. Each result row needs on average 10 index and 10 table touches: TR 1 + 200, TS 200, F 20 gives 2 s. Looks almost acceptable.
- **(LNAME, FNAME), empty result** (most common LNAME, a city with none of them): whole 10,000-row slice plus 10,000 table touches: 100 s. The pitfall makes "No qualifying customers" take nearly 2 min.
- **Candidate A (LNAME, CITY, FNAME, CNO)**: three stars, no candidate B needed. TR 1, TS 20, F 20: 12 ms; an empty result costs one touch. A new index, because inserting CITY into the existing index could harm existing programs.
- **Semifat (LNAME, FNAME, CITY)**: still in the pitfall. 1000-row result: TR 21, TS 200: 214 ms. Empty: TS 10,000, no table touches: 110 ms.
- **Fat (LNAME, FNAME, CITY, CNO)**: 14 ms full screen, 110 ms empty.

| Type | Index | LRT (worst input) | Maintenance |
|---|---|---|---|
| Existing | LNAME, FNAME | 100 s | — |
| Semifat | LNAME, FNAME, CITY | 0.2 s | U CITY + 10–20 ms |
| Fat | LNAME, FNAME, CITY, CNO | 0.1 s | U CITY + 10–20 ms |
| 3* | LNAME, CITY, FNAME, CNO | 0.01 s | I/D + 10 ms U + 10–20 ms |

Conclusions: the worst case depends on the index (empty result for the original and fat indexes; large result for the three-star index; either for the semifat index, since 20 TRs equal 20,000 TSs). Semifat and fat are both adequate and grow slowly with the LNAME slice: a 100,000-row LEE slice gives 1 s. The fat index only saves the 20 table reads per screen. The three-star index adds little unless the slice grows past roughly 100,000 TSs.

## Anti-patterns
- **Difficult predicates in steps 1 and 2 of the candidate algorithm**: they cannot match.
- **IN columns in step 1 of candidate B**: forces a sort.
- **Only testing the largest result for screen-at-a-time cursors**.
- **Tuning tricks without a quantified need**: integrity risk, and they may be slower (0.5 s vs 0.1 s).

## Key Takeaways
1. Only BT, indexable predicates may define a slice; check each suspicious one with EXPLAIN.
2. Put the most selective IN column among the equal columns for candidate A, never for candidate B.
3. With two ranges, multiple thin slices help only when the thick slice is large relative to the number of slices × 10 ms.
4. For screen-at-a-time cursors with no sort and screening, estimate the empty result as a worst case; prefer the first star.
5. A fat extension of an existing index is often adequate; a new three-star index is justified when the slice scan approaches about 100,000 TSs.
6. Measure 10 ms and 40 MB/s locally with cold caches.

## Connects To
- **Ch 3**: matching and screening rules, the screening experiment.
- **Ch 4**: candidate A/B algorithm steps referenced here.
- **Ch 5**: BQ, QUBE, semifat and fat evaluation order.
- **Ch 7**: EXPLAIN.
- **Ch 10**: multiple index access for OR predicates.
