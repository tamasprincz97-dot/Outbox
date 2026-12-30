# Cheatsheet: Relational Database Index Design and the Optimizers

## Decision rules
| Symptom or situation | Action | Why | Ch |
|---|---|---|---|
| New SELECT, specification known | Ask the BQ; QUBE it with worst-input filter factors | Catches most index problems before cutover | 5 |
| BQ fails | Add missing WHERE columns at the end of an existing index (semifat), then the SELECT columns (fat) | Removes random table touches without a new index | 5 |
| Fat index still too slow | Derive candidates A and B; QUBE both | Gives the best possible index | 4, 5 |
| Candidate A needs a sort, program fetches one screen | Prefer candidate B | No sort means no materialization of the whole result | 4 |
| Program fetches the whole result | Prefer candidate A | Thinner slice; sort of 50,000 rows costs about 0.5 s | 4 |
| Screen-at-a-time cursor, no sort, not all predicates match | QUBE the empty result too | Filter factor pitfall: the whole slice is scanned | 6 |
| Two range predicates | Consider one thin slice per value of the first column (auxiliary table, skip scan) | Only the first range column matches | 6, 13 |
| Predicate uses a function, negation, LIKE :hv, OR | Check EXPLAIN for matching columns; keep it out of steps 1–2 | Difficult or non-BT predicates cannot define a slice | 6, 14 |
| OR in a browse-repositioning cursor | Split into cursors with BT predicates | MC = 2, index only, no sort: 10 ms | 14 |
| Join is slow | Ask the BJQ; check outer table = lowest NLR | Inner random touches survive ideal indexes | 8 |
| BJQ fails and NLJ too slow | Try MS/HJ with ideal indexes, then denormalize | MS/HJ removes inner TRs; redundancy costs integrity | 8 |
| Call with ET > 200 ms, ET/PR < 10 ms, PR/F > 5 | Treat as promising culprit; BQ/BJQ, then EXPLAIN | One or two page requests per table per FETCH is normal | 7 |
| ET > PR × 10 ms | Treat as victim; find the culprit | Queuing, not service time | 7 |
| Lock utilization u > 0.1 | Shorten lock duration (update hot counters near commit, better indexes) | At u = 0.5 the wait equals the lock duration | 7 |
| Optimizer picks the wrong index | Make the right index better; collect all partial-key cardinalities | A really good index is hard to resist | 14 |
| Weekly LPSR (or LLPSR) > 1% | Confirm with random leaf reads per call, then reorganize | High LPSR alone only marks suspects | 11 |
| Table takes > 50 rows/s writes | QUBE how many indexes it tolerates | Each index adds a random leaf touch per row | 16 |

## Choices
| Choice | Pick the first when | Pick the second when | Ch |
|---|---|---|---|
| Semifat vs fat | Table touches are few (screening already leaves few) | Each result row still costs a random table touch | 5, 6 |
| Fat extension vs new three-star index | Slice scan well below about 100,000 TS | Slice nears 100,000 TS, or the SELECT is frequent (CPU) | 6, 15 |
| Full table scan vs nonfat nonclustered index | Filter factor above 0.1% | Filter factor below 0.1% | 8, 15 |
| NLJ vs MS/HJ | BJQ holds, result small, PK = FK with indexes | No join index, large result, low FFs on several tables | 8 |
| Hash join vs merge scan | Hash table fits the CPU cache, inputs unsorted | Both inputs arrive sorted from indexes | 8, 15 |
| Index ANDing vs composite/fat index | Query tables, unpredictable WHERE, slices < a few hundred thousand rows | Operational SQL | 10 |
| Bitmap vs B-tree | Too many predicate combinations, batch updates, COUNT-only or low compound FF | Few range predicates; single-row writes | 2, 10 |
| Optimize every time vs once | Best path depends on input (skew) | Otherwise (CPU cost) | 14 |

## Formulas and thresholds
- QUBE: `LRT = TR × 10 ms + TS × 0.01 ms + F × 0.1 ms` (Ch 5)
- CQUBE: `CPU = 100 µs × TR + 5 µs × TS + 100 µs × F + 10 µs × RS` (Ch 15)
- Random read 10 ms = seek 4 + half rotation 2 + transfer 1 + queuing 3; read cache 1 ms; sequential 0.1 ms per 4K page (40 MB/s) (Ch 2)
- Queuing: `Q = u / (1 − u) × S` (Ch 2, 7)
- Skip-sequential: `P × 10 ms + (T − P) × 0.01 ms`; pool hit 0.1 ms (Ch 15)
- MS/HJ sort and merge: `2 × (rows1 + rows2) × 0.01 ms` (Ch 8)
- Drive load: `L = N × I / D`; < 1 fine, 1–10 noticeable, > 10 problem (Ch 4)
- Index size ≈ 1.5 × rows × index row length (Ch 4)
- Split penalty: `(1 + LPSR × A/B) × ORIG`; target LPSR < 1% (Ch 11)
- Free space used: `F = 100 × Y / (X × Z)%`; growth before reorg `G = F × P / (100 − P)`; X = 5 gives F ≈ 33% (Ch 11)
- Short index rows (< 2% of page): P = 10%, reorganize at 5% growth; medium (2–5%): P = 5 × row length / page size (Ch 11)
- Table free space P is used up after growth of P/(100 − P); use at least 20% for 10% growth (Ch 11)
- Index row > 20% of leaf page (non-end inserts): frequent splits (Ch 2, 12)
- Alarms: transaction LRT 2 s; batch commit interval 1–2 s; call-level report 100 ms if no LRT report (Ch 5, 16)

## Never
- Never judge an index by a clean EXPLAIN or by average input. (Ch 4, 7)
- Never insert or reorder columns in an existing index without checking every SELECT that uses it. (Ch 5)
- Never cap indexes per table or columns per index by rule of thumb. (Ch 1, 12)
- Never put IN columns in step 1 of candidate B, or INCLUDE columns where WHERE or ORDER BY needs them. (Ch 6, 13)
- Never omit ORDER BY because rows happen to come back in order. (Ch 14)
- Never feed a design tool host variables instead of worst-case values. (Ch 16)
