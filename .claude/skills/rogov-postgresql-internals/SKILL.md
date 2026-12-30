---
name: rogov-postgresql-internals
description: Explain PostgreSQL 14 internals when diagnosing MVCC, HOT updates, vacuum and freezing, WAL, lock waits, planner behavior, or index access methods. Use version-matched PostgreSQL documentation for newer behavior.
---

<!-- argument-hint: [topic, parameter name, or chapter number] -->

# PostgreSQL 14 Internals
**Author**: Egor Rogov (Postgres Professional, 2023) | **Pages**: ~548 | **Chapters**: 29 | **Covers**: PostgreSQL 14 | **Generated**: 2026-11-19

## How to Use This Skill

- **Without arguments**: the core mental models below.
- **With a topic or parameter** (`HOT`, `autovacuum_vacuum_scale_factor`, `SKIP LOCKED`): find it in the Topic Index, read that chapter file, then answer.
- **With a chapter** (`ch13`): read that chapter file.
- A cross-reference such as "p. 123" inside a chapter file is a book page; the Chapter Index gives each chapter's page range.

Read the chapter file before answering anything not stated in the core section. Every chapter file has Mechanisms, Parameters and Defaults, Diagnostics and a Worked Example.

---

## Core Mental Models

### Row versions (Ch 3, 4)
- An UPDATE is a delete plus an insert: the old tuple gets `xmax`, a new tuple is written, and every index gets a new entry unless the update is HOT (a partial index only if the new version satisfies its predicate). Nothing is removed until pruning or vacuum.
- ROLLBACK costs the same as COMMIT: it sets status bits in CLOG and leaves the aborted tuples in the page.
- Any reader can dirty a page. The first access after a commit sets hint bits in the tuple header, because the committing transaction does not.
- A snapshot is `xmin:xmax:xip_list`. An xid below `xmin` is visible if committed; between `xmin` and `xmax` it is visible unless listed in `xip_list`; at or above `xmax` it is invisible.
- At Read Committed each statement takes its own snapshot, so check-then-act logic belongs in one statement (a CTE, `INSERT ... ON CONFLICT`, a constraint).

### The horizon (Ch 4, 6)
- The database horizon is the oldest `backend_xid` or `backend_xmin` of the sessions in that database, prepared transactions, the `xmin` of replication slots and the feedback of standbys (`hot_standby_feedback`) included. Sessions of other databases and a running plain `VACUUM` do not hold ordinary tables; a running `VACUUM FULL` or `ANALYZE` in the same database does. Vacuum and pruning remove only versions beyond it, so one long transaction, or one session that is idle in transaction after a write, holds dead versions in every table of the database. A Read Committed session that is idle in transaction, has run only plain `SELECT`s and has no open cursor or exported snapshot holds no dead versions (it still keeps its relation locks). A `SELECT ... FOR UPDATE` or another row-locking read that finds a row counts as a write here: it gets a transaction id, which holds dead versions until the transaction ends.

### Pruning and HOT (Ch 5)
- Page pruning works inside one page, during ordinary reads and updates. It frees space for later updates in that page only; it does not update the free space map or the visibility map, and index entries stay.
- An update is HOT when no column that an index refers to gets a different stored value and the new version fits in the same page. Columns in `INCLUDE`, in an index expression and in a partial index predicate count; since v. 16 columns that only a BRIN index covers do not. The indexes keep one entry per row, and pruning later recycles the chain through a redirect pointer.
- `fillfactor` below 100 reserves room for HOT versions and makes the table larger.

### Vacuum and freezing (Ch 6, 7)
- Vacuum scans the heap, collects dead tuple ids (an array of 6 bytes each; since v. 17 a tree that is much smaller when pages hold many dead tuples), scans every index in full, then cleans the heap. Each time these ids fill `maintenance_work_mem` (`autovacuum_work_mem` for autovacuum, if set), another full pass over all indexes starts. When fewer than 2% of the table's pages have dead item identifiers and their ids need less than 32 MB, it skips the index scan by default: those identifiers and their index entries stay, and the pages that contain them are not marked all-visible.
- Autovacuum triggers a table when dead tuples exceed `autovacuum_vacuum_threshold + autovacuum_vacuum_scale_factor × reltuples`; a separate formula covers inserts (v. 13).
- Vacuum rarely shrinks files. Space goes back to the operating system only through a rewrite (`VACUUM FULL`, pg_repack) or a truncated empty tail.
- Transaction IDs are 32-bit. An aggressive vacuum uses the visibility map to skip all-frozen pages and also scans all-visible pages that may contain unfrozen IDs. It freezes eligible old tuples and can advance `relfrozenxid` after covering all pages that might contain older unfrozen IDs. (Ch 7)

### Buffer cache and WAL (Ch 9, 10, 11)
- Eviction is a clock sweep over usage counts. A backend that picks a dirty victim writes it itself; the background writer and the checkpointer exist to keep victims clean.
- WAL is one byte-addressed stream. Subtract two LSNs to measure the WAL a workload generates.
- The first change to a page after a checkpoint logs the whole page (a full page image), so WAL volume peaks after each checkpoint.
- Synchronous commit pays a WAL flush per commit. Asynchronous commit can lose about 3 × `wal_writer_delay` of commits on a crash and never loses consistency; `fsync = off` can corrupt the cluster.

### Locks (Ch 12, 13, 14, 15)
- A relation lock can wait behind a conflicting granted lock or an earlier conflicting request. A queued `ACCESS EXCLUSIVE` request can hold up later plain reads. Check the lock mode before attributing blocking to DDL. (Ch 12)
- Row locks live in the tuple header (`xmax` plus infomask bits) and use no shared memory. A transaction waiting for a row waits on the holder's transaction id.
- `FOR NO KEY UPDATE` is what a plain UPDATE of non-key columns takes, and it does not conflict with the `FOR KEY SHARE` locks of foreign key checks. `FOR UPDATE` conflicts with all four modes.
- The `tuple` lock orders only the first waiter. After the holder commits, the other waiters race, and compatible shared lockers can starve an exclusive waiter.
- Several concurrent lockers of one row turn `xmax` into a multixact, which needs its own freezing.
- `SKIP LOCKED` skips rows locked by others. The author recommends it for queue-like processing only.
- Lightweight locks and spinlocks have no queue and little instrumentation; sample wait events over time to see them.

### Planner (Ch 16, 17)
- Bad plans come mostly from wrong row estimates, not from the cost model. Errors at the leaves grow up the tree.
- Predicates joined by AND are multiplied as if independent; extended statistics correct correlated columns.
- A prepared statement gets custom plans for its first five executions, then switches to a generic plan if that plan's cost estimate is no worse. `plan_cache_mode` overrides this.

### Scans and joins (Ch 18, 20, 21, 22, 23)
- Sequential scan cost follows `relpages`, so bloat is paid in full whatever the number of live rows.
- An index scan is cheap for few rows or for high `correlation`. An index-only scan skips the heap only for pages marked all-visible, so it depends on vacuum. A bitmap scan reads each heap page once and turns lossy when it outgrows `work_mem`.
- Nested loop suits a small outer set with an indexed inner side. Hash join is linear and spills to batches beyond `work_mem × hash_mem_multiplier`. Merge join needs sorted input.
- Statements that modify or lock rows never run in parallel.

### Indexes (Ch 19, 24 to 29)
- B-tree pages split and never merge. Deduplication (v. 13) and removal of dead entries run before a split. B-tree is the only access method that enforces uniqueness.
- A multicolumn B-tree narrows the search only by a leading prefix of its columns.
- GIN defers inserts into a pending list that every search must also scan. BRIN summaries only widen, so BRIN needs append-only, well-correlated data.

---

## Chapter Index

| # | Title | Pages | Key mechanisms |
|---|-------|-------|----------------|
| [ch01](chapters/ch01-introduction.md) | Introduction | 20–36 | forks, pages and segments, TOAST, process model |
| [ch02](chapters/ch02-isolation.md) | Isolation | 39–61 | anomalies per level, Read Committed re-read, serialization failures, SSI |
| [ch03](chapters/ch03-pages-and-tuples.md) | Pages and Tuples | 62–79 | page layout, tuple header, hint bits, virtual xids, subtransactions |
| [ch04](chapters/ch04-snapshots.md) | Snapshots | 80–91 | snapshot fields, visibility rule, horizon, snapshot export |
| [ch05](chapters/ch05-page-pruning-and-hot-updates.md) | Page Pruning and HOT Updates | 92–101 | pruning triggers, HOT chains, redirect pointers, fillfactor |
| [ch06](chapters/ch06-vacuum-and-autovacuum.md) | Vacuum and Autovacuum | 102–122 | vacuum phases, tid array, trigger formulas, throttling |
| [ch07](chapters/ch07-freezing.md) | Freezing | 123–134 | wraparound, freeze ages, relfrozenxid, failsafe, COPY FREEZE |
| [ch08](chapters/ch08-rebuilding-tables-and-indexes.md) | Rebuilding Tables and Indexes | 135–143 | VACUUM FULL, REINDEX, pgstattuple, pg_repack, batched updates |
| [ch09](chapters/ch09-buffer-cache.md) | Buffer Cache | 147–163 | pins, usage count, clock sweep, buffer rings, prewarming |
| [ch10](chapters/ch10-write-ahead-log.md) | Write-Ahead Log | 164–181 | LSN, checkpoints, recovery, background writer |
| [ch11](chapters/ch11-wal-modes.md) | WAL Modes | 182–196 | commit modes, fsync, full page images, checksums, wal_level |
| [ch12](chapters/ch12-relation-level-locks.md) | Relation-Level Locks | 199–209 | eight modes and conflict matrix, fair queue, pg_blocking_pids |
| [ch13](chapters/ch13-row-level-locks.md) | Row-Level Locks | 210–230 | four modes and conflict matrix, multixacts, tuple lock, SKIP LOCKED, deadlocks |
| [ch14](chapters/ch14-miscellaneous-locks.md) | Miscellaneous Locks | 231–239 | extension locks, advisory locks, predicate locks |
| [ch15](chapters/ch15-locks-on-memory-structures.md) | Locks on Memory Structures | 240–247 | spinlocks, lightweight locks, wait events, sampling |
| [ch16](chapters/ch16-query-execution-stages.md) | Query Execution Stages | 251–270 | parse to execute, extended protocol, generic and custom plans |
| [ch17](chapters/ch17-statistics.md) | Statistics | 271–293 | reltuples, MCV, histograms, correlation, extended statistics |
| [ch18](chapters/ch18-table-access-methods.md) | Table Access Methods | 294–312 | sequential scan cost, parallel plans and limits |
| [ch19](chapters/ch19-index-access-methods.md) | Index Access Methods | 313–329 | operator classes, index properties, partial and covering indexes |
| [ch20](chapters/ch20-index-scans.md) | Index Scans | 330–349 | index, index-only and bitmap scans, correlation |
| [ch21](chapters/ch21-nested-loop.md) | Nested Loop | 350–366 | parameterized joins, Memoize, semi and anti joins |
| [ch22](chapters/ch22-hashing.md) | Hashing | 367–386 | hash join batches, parallel hash, HashAggregate |
| [ch23](chapters/ch23-sorting-and-merging.md) | Sorting and Merging | 387–407 | merge join, sort methods, incremental sort, Gather Merge |
| [ch24](chapters/ch24-hash.md) | Hash | 411–420 | buckets, overflow pages, recheck |
| [ch25](chapters/ch25-btree.md) | B-tree | 421–443 | page splits, deduplication, suffix truncation, column order |
| [ch26](chapters/ch26-gist.md) | GiST | 444–471 | consistency and penalty functions, k-NN, exclusion constraints |
| [ch27](chapters/ch27-sp-gist.md) | SP-GiST | 472–491 | space partitioning, radix trees, prefix search |
| [ch28](chapters/ch28-gin.md) | GIN | 492–516 | posting lists, pending list and fastupdate |
| [ch29](chapters/ch29-brin.md) | BRIN | 517–539 | block ranges, summarization, operator classes |

## Topic Index

- **advisory locks** → ch14
- **anti join, semi join, EXISTS** → ch21
- **asynchronous commit, synchronous_commit** → ch11
- **autovacuum trigger formulas, throttling** → ch06
- **backend_xmin, idle in transaction** → ch04, ch06
- **background writer, pg_stat_bgwriter** → ch10 (since v. 17 the checkpoint counters are in `pg_stat_checkpointer`, and `pg_stat_io` replaces `buffers_backend`)
- **bitmap scan, lossy bitmap** → ch20
- **bloat, pgstattuple, pg_repack** → ch08
- **B-tree page split, deduplication** → ch25
- **bottom-up deletion** → ch05
- **BRIN** → ch29
- **buffer pin, usage count, clock sweep** → ch09
- **buffer ring** → ch09, ch18
- **checkpoint, max_wal_size, checkpoint_timeout** → ch10
- **CLOG, hint bits, infomask** → ch03
- **commit_delay, group commit** → ch11
- **COPY FREEZE** → ch07
- **correlation** → ch17, ch20
- **cost parameters (seq_page_cost, random_page_cost, cpu_*)** → ch18, ch20
- **covering index, INCLUDE** → ch19, ch20, ch25
- **deadlock detection, deadlock_timeout** → ch13
- **extended statistics, CREATE STATISTICS** → ch17
- **fillfactor** → ch05
- **FOR KEY SHARE, FOR NO KEY UPDATE, FOR SHARE, FOR UPDATE** → ch13
- **forks, free space map, visibility map** → ch01
- **freezing, relfrozenxid, wraparound** → ch07
- **full page images, wal_compression** → ch11
- **generic and custom plans, plan_cache_mode** → ch16
- **GIN, fastupdate, pending list** → ch28
- **GiST, exclusion constraints** → ch26
- **hash index** → ch24
- **hash join, hash_mem_multiplier, batches** → ch22
- **horizon** → ch04, ch06
- **HOT update, HOT chain, redirect pointer** → ch05
- **index-only scan, Heap Fetches** → ch20
- **isolation levels, anomalies, serialization failure** → ch02
- **lightweight locks, spinlocks, wait events** → ch15
- **lock_timeout, NOWAIT** → ch13
- **LSN, pg_waldump, WAL volume** → ch10, ch11
- **maintenance_work_mem, tid array** → ch06
- **Memoize, Materialize** → ch21
- **merge join, sort methods, incremental sort** → ch23
- **multicolumn index column order, NULL ordering** → ch25
- **multixact** → ch13
- **operator class, operator family** → ch19
- **page layout, item pointers, TID** → ch03
- **page pruning** → ch05
- **parallel query, Gather, Gather Merge** → ch18, ch23
- **partial index, expression index** → ch19
- **pg_locks, pg_blocking_pids** → ch12
- **pgrowlocks, pageinspect** → ch03, ch13
- **predicate locks, SSI** → ch02, ch14
- **prepared statements, extended query protocol** → ch16
- **recovery, pg_control** → ch10
- **relation extension lock** → ch14
- **relation lock modes, lock queue** → ch12
- **reltuples, MCV, histogram, n_distinct** → ch17
- **sequential scan cost** → ch18
- **shared_buffers, pg_buffercache, pg_prewarm** → ch09
- **SKIP LOCKED** → ch08, ch13
- **snapshot, xip_list, snapshot export** → ch04
- **SP-GiST** → ch27
- **subtransactions, savepoints** → ch03
- **TOAST** → ch01
- **tuple header, xmin, xmax, ctid** → ch03
- **tuple lock, lock starvation** → ch13
- **vacuum phases, truncation** → ch06
- **VACUUM FULL, REINDEX, CLUSTER** → ch08
- **virtual transaction id** → ch03, ch12
- **wal_level, fsync, data checksums** → ch11
- **work_mem** → ch16, ch20, ch22, ch23

## Supporting Files

- [cheatsheet.md](cheatsheet.md): decision rules and default thresholds
- [patterns.md](patterns.md): techniques with when, how and trade-offs
- [glossary.md](glossary.md): terms with definitions and chapter numbers

---

## Scope & Limits

- The content describes PostgreSQL 14. Notes of the form "v. 13" mean "since version 13". For later versions, check the target release's documentation and release notes.
- The source PDF's diagrams were not read; the chapter files rely on the surrounding prose. The two lock conflict matrices (ch12, ch13) were checked against the PDF's glyph positions.
- Sections titled "Applies to Queue Tables" are inferences for outbox and queue workloads. They are not the author's claims; treat them as hypotheses to measure.
- A few defaults are implied rather than stated by the book and are marked so in the chapter files.
- Source: https://edu.postgrespro.com/postgresql_internals-14_en.pdf. The chapter files are syntheses, not the book's text.
