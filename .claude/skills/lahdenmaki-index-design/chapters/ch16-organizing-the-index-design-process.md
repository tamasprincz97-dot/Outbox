# Chapter 16: Organizing the Index Design Process
*Relational Database Index Design and the Optimizers, pages 306–311*

## Core Idea
Index design is best delegated to application developers who apply the BQ and the worst-input QUBE to every new SQL statement, supported by part-time specialists, run as a nine-step process from version 0 indexes through weekly LRT-level exception reports. Design tools work best one SELECT at a time with worst-case values.

## Frameworks and Mechanisms

### Responsibilities
- Each programmer evaluates current indexes for every new SQL statement, at least with the BQ, ideally also with the QUBE for the worst input. Unsatisfactory cases go to a database specialist, possibly with proposed extra columns or a new index. The final decision can be centralized for integrated corporate applications, where specialists estimate overall costs and side effects.
- Delegating response to index alarms gives the best results; the cost is about 1 to 2 weeks of education and mentoring per developer.
- Compromise in large organizations: 50/50 specialists (half development, half helping colleagues with index evaluation and performance, e.g. reading EXPLAIN). One per 5 to 10 application developers works well.
- Teaching indexing to application developers is easier than teaching specialists the application details.

### Computer-assisted index design
- Tools (since the nineties; first rule-based, now optimizer-driven) seek the index set minimizing average LRT for a recorded workload (SQL calls, frequencies, statistics). They derive ideal indexes per statement, then prune if space is insufficient.
- Pruning is a huge search space: evaluating one dropped index needs many cost estimates. Heuristics cut run time but reduce quality; think-time limits give the best proposal found in the time. The optimal set is not necessarily a subset of the ideal indexes. Example scale: 500 tables, 5000 SQL statements, 3000 indexes (900 GB) pruned to 2000 indexes (200 GB): execution time very long, quality variable.
- Realistic approach: give the tool one SELECT at a time with production statistics and worst-case values in place of host variables (not trivial: the filter factor pitfall). Then make the compromises yourself: how many indexes each table tolerates, and merging proposed indexes.

### Summary of the basic approach (Figure 16.4)
- Find the slow SELECTs: BQ, QUBE, call-level and LRT-level exception monitoring.
- Design good candidates: semifat, fat, ideal; consider joins and subqueries (BJQ), optimizer issues (difficult predicates, FF estimates).
- Make the right choice between candidates: worst-input LRT, I/U/D elapsed time, storage cost, drive busy, CPU busy.

### Nine steps toward excellent indexes
1. When the first table design is done (primary keys, foreign keys, table row order), create version 0 indexes: primary key, foreign key and candidate key indexes.
2. QUBE a few heavy transactions and batch programs assuming ideal indexes. If unsatisfactory, combine tables with 1:1 or 1:C relationships and add redundant data to dependent tables in 1:M relationships. A table diagram suffices; no CREATE TABLE needed.
3. When the table structure is stable, add obvious indexes from application knowledge.
4. For an extremely volatile table (e.g. more than 50 rows inserted, replaced or deleted per second), estimate with the QUBE how many indexes it tolerates.
5. When a program's database processing is known, compute the worst-input QUBE against the latest database version. If a transaction's LRT exceeds the application alarm limit (e.g. 2 s), improve indexing (semifat, fat, ideal). For batch, judge case by case, but the alarm limit between two commit points equals the LRT alarm limit (to prevent long lock waits). If still unsatisfactory with ideal indexes, or more indexes are needed than step 4 allows, estimate more accurately (Chapter 15); then change the table design as in step 2; at worst renegotiate specifications with users or hardware with management. Specifications in steps 2–5 need the same information as the SQL, not its formulation; assume the optimizer chooses (or can be made to choose) the assumed access path.
6. When SQL is written, the programmer applies the BQ or, for joins, the BJQ.
7. At move to production, do a quick explain review: analyze every SQL call that does a full table scan or full index scan, to catch inadequate indexing or optimizer problems.
8. When production starts, produce an LRT-level exception report (spike report) for the first peak hour. If a long LRT is not due to queuing or an optimizer problem, go to step 5.
9. Produce an LRT-level exception report at least once a week.
- Variation 1: without time to QUBE every program, limit estimates to suspicious ones (browsing transactions, massive batch).
- Variation 2: without LRT-level reporting, use call-level exception reporting with a low threshold (e.g. 100 ms elapsed), and QUBE visibly slow transactions whose calls the report misses.

## Key Concepts
- **Version 0 indexes**: primary key, foreign key and candidate key indexes created with the first table design.
- **50/50 specialist**: developer spending half their time assisting colleagues with index and performance work.
- **LRT-level exception report (spike report)**: report of transactions whose local response time exceeds the alarm limit.
- **Call-level exception report**: report of individual SQL calls exceeding an elapsed-time threshold.
- **Quick explain review**: pre-production check of all calls whose access path is a full table or full index scan.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Education and mentoring per developer | about 1 to 2 weeks | 306 |
| Specialist time split | 50% of their time in application development | 306 |
| Specialist ratio | one 50/50 specialist per 5 to 10 application developers | 307 |
| Tool pruning example before | 3000 indexes 900 GB | 308 |
| Tool pruning example after | 2000 indexes 200 GB | 308 |
| Extremely volatile table | more than 50 rows inserted, replaced, or deleted per second | 309 |
| Transaction LRT alarm limit example | 2 s | 309 |
| Call-level exception threshold | 100 ms elapsed time | 310 |

## Anti-patterns
- **Leaving all index design to a central specialist**: one person can no longer know all processing requirements.
- **Feeding a tool the whole workload and accepting its pruned set**: heuristics and time limits make quality variable; the optimum need not be a subset of ideal indexes.
- **Giving a tool host variables instead of worst-case values**: hides the filter factor pitfall.
- **Waiting for CREATE TABLE before index design**: a table diagram is enough to start.

## Key Takeaways
1. Make every programmer apply the BQ (or BJQ) and the worst-input QUBE to each new statement.
2. Start with version 0 indexes and QUBE heavy programs against ideal indexes to validate table design early.
3. Cap indexes on extremely volatile tables by QUBE estimate.
4. Use the same alarm limit for batch commit intervals as for transaction LRT.
5. Before production, review every full scan in EXPLAIN; after, run LRT-level exception reports at the first peak hour and weekly.
6. Use design tools per SELECT with worst-case inputs, then reconcile per table yourself.

## Connects To
- **Ch 14**: optimizer issues and filter factor pitfalls the explain review and tools must handle.
- **Ch 15**: refined estimates when step 5 fails even with ideal indexes.
