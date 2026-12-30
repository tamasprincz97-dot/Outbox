# Chapter 11: WAL Modes
*PostgreSQL 14 Internals, pages 182–196*

## Core Idea
Commit cost is set by when WAL is synced to disk (synchronous_commit), WAL volume is dominated by full page images after each checkpoint, and wal_level decides how much beyond crash recovery the WAL carries.

## Mechanisms

### WAL I/O profile
- WAL writes are sequential, unlike data file access, so a separate physical device for WAL (pg_wal as a symlink to a mounted file system) can pay off.
- WAL is also read during crash recovery and by walsender for streaming replication; walsender reads from files, so a lagging replica causes disk reads on the primary (still sequential).

### Synchronous commit (synchronous_commit = on, default)
1. The committing backend may pause commit_delay, but only if at least commit_siblings transactions are active, so others can finish and share one flush (group commit; "holding the elevator door").
2. It flushes all accumulated WAL and syncs to disk. It must persist the commit entry and all earlier entries of the transaction; the rest is written too because it costs nothing extra.
3. Only then is the transaction durable and COMMIT returns.
- Cost: higher commit latency and lower throughput, especially for short OLTP transactions.
- Change commit_delay only for systems with many short OLTP transactions.

### Asynchronous commit (synchronous_commit = off)
- COMMIT returns immediately; the walwriter process writes WAL in the background.
- walwriter cycle: sleep wal_writer_delay; on waking, write any newly completed full WAL pages, skipping the current partial page; if there are none, write the current half-empty page. This avoids flushing the same page repeatedly under heavy writes.
- It stops at the end of the WAL ring and restarts at the first page after a pause, so reaching a given entry takes at most three runs, usually one or two.
- Sync happens every wal_writer_flush_after bytes written and at the end of each cycle.
- Risk: commits from the last 3 × wal_writer_delay (0.6 s by default) can be lost on failure. Recovery still reaches a consistent state.
- Modes mix: in synchronous mode, WAL of a long transaction may be written asynchronously to free WAL buffers; in asynchronous mode, WAL for a page about to be evicted is flushed immediately.
- synchronous_commit can be set per transaction: keep critical transactions synchronous, make non-critical ones asynchronous.

### fsync and OS caching
- A write only places data in the OS cache; then device and RAID controller caches may defer it further. WAL entries must be reliably on disk right away, in both commit modes, or WAL-before-data cannot be guaranteed.
- Checkpointer must also force dirty pages out of the OS cache and sync file operations done by other processes (page writes, deletions) before the checkpoint completes. Unlogged operations at the minimal level also need fail-safe writes.
- OS methods: a separate sync call after write (fsync, fdatasync), or a sync/direct-write flag at open or write time. Pick the WAL method with pg_test_fsync and set wal_sync_method; other operations choose automatically.
- A controller with a backup battery makes its cache safe to use.
- **fsync = off is not asynchronous commit**: it speeds the system up, but any failure causes fatal data loss. Asynchronous commit loses only the latest commits and stays consistent.

### Checksums
- WAL entries are always checksummed.
- Data page checksums: enabled at initdb or by pg_checksums on a stopped server (v. 12). Recommended for production despite minor overhead.
- Limits: verified only on page access (corruption can spread into all backups unnoticed); an all-zero page counts as valid; only the main fork is covered (other forks, CLOG unprotected).
- On mismatch: `WARNING: page verification failed` then `ERROR: invalid page`. ignore_checksum_failure = on lets you read the damaged page anyway (output may be garbage).

### Full page images (non-atomic writes)
- An 8 kB page is written in smaller device blocks (often 512 bytes or 4 kB), so a crash can leave a torn page that normal WAL cannot fix.
- Hence the first modification of a page after checkpoint start logs an FPI (full_page_writes). Recovery writes an FPI unconditionally, then applies later entries on top. FPIs are checksummed like all WAL.
- Hint bits have no WAL entry of their own, but they change the page checksum, so with checksums enabled or wal_log_hints = on, hint-bit changes are logged as FPIs.
- Empty space is excluded from an FPI, yet FPIs still inflate WAL heavily. More modifications per page between checkpoints dilute them: one more reason for less frequent checkpoints.
- wal_compression compresses FPIs at some CPU cost; worthwhile whenever FPIs are numerous (checksums or full_page_writes on, i.e. almost always).

### WAL levels (wal_level, restart required)
- **minimal**: crash recovery only. For relations created or truncated in the current transaction, bulk data (CREATE TABLE AS SELECT, CREATE INDEX, inserts after TRUNCATE) is not logged; it is flushed to disk directly and becomes visible at commit. Applies when the written volume exceeds wal_skip_threshold (v. 13). Requires max_wal_senders = 0.
- **replica** (default since v. 10): adds everything needed for backup recovery (PITR spanning many checkpoints) and physical replication, plus hot-standby data: exclusive locks taken on the primary (Standby LOCK) and active transactions (RUNNING_XACTS) for snapshots. bgwriter writes this every 15 seconds (hard-coded).
- **logical**: almost the same as replica plus entries for replication origins and arbitrary application logical entries; enables logical decoding and replication; set on the publisher. Logical decoding relies mainly on RUNNING_XACTS to build snapshots tracking catalog changes.

## Key Concepts
- **Synchronous commit**: COMMIT waits until the transaction's WAL is synced to disk.
- **Asynchronous commit**: COMMIT returns at once; walwriter flushes later; recent commits can be lost but the database stays consistent.
- **walwriter**: background process that writes and syncs WAL in asynchronous mode.
- **Group commit (commit_delay)**: a short pause before flush so several commits share one sync.
- **Torn (partial) page**: a page written only partly because device blocks are smaller than the page.
- **FPI**: full page image logged on a page's first change after checkpoint start.
- **wal_level**: amount of information in WAL: minimal, replica, logical.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| synchronous_commit | on | Commit waits for WAL sync; off = asynchronous; settable per transaction |
| commit_delay | 0s | Pause before WAL flush at commit |
| commit_siblings | 5 | Min active transactions for commit_delay to apply |
| wal_writer_delay | 200ms | walwriter sleep; async loss window = 3 × this |
| wal_writer_flush_after | 1MB | walwriter syncs after this much written |
| wal_sync_method | (not stated in chapter) | How WAL is synced; choose with pg_test_fsync |
| fsync | on | Any sync at all; off risks fatal corruption |
| full_page_writes | on | Log FPIs; off can cause fatal corruption |
| wal_log_hints | off | Log hint-bit changes as FPIs without checksums |
| wal_compression | off | Compress FPIs |
| data_checksums | (read-only, set at initdb) | Page checksums enabled |
| ignore_checksum_failure | off | Read pages despite checksum failure |
| wal_level | replica | minimal / replica / logical; restart required |
| wal_skip_threshold | 2MB | Volume above which minimal level skips logging new-relation data (v. 13) |
| max_wal_senders | 10 | walsender processes; must be 0 at minimal |

## Diagnostics
- WAL volume of a workload: `CHECKPOINT;` then `pg_current_wal_insert_lsn()`, run the workload, read it again, `SELECT pg_size_pretty('<end>'::pg_lsn - '<start>'::pg_lsn);`. Starting right after a checkpoint shows the worst-case FPI share.
- WAL composition: `pg_waldump --stats -p $PGDATA/pg_wal -s <start> -e <end>` gives per resource manager the entry count N, Record size and FPI size with percentages, plus totals split into records vs FPI.
- `pg_waldump -s .. -e ..` on a single transaction to see which entries a level adds (Standby LOCK, RUNNING_XACTS, INSERT+INIT).
- pgbench `-T 30` for latency/TPS comparison between commit modes; `-t N` for a fixed amount of work when comparing WAL volume.
- `SHOW data_checksums;`, `pg_test_fsync` for sync method choice.

## Worked Example
Commit mode: pgbench TPC-B-like, scale 1, one client, 30 s. synchronous_commit = on: 670 TPS, 1.491 ms average latency. After `ALTER SYSTEM SET synchronous_commit = off` and reload: 2,060 TPS, 0.485 ms. Conclusion: asynchronous commit roughly triples throughput for short transactions on this test.
WAL compression: checkpoint, then `pgbench -t 20000`. Without compression, about 29 MB of WAL; `--stats` shows 28.46% records, 71.54% FPI (the XLOG resource manager alone holds 93.78% of FPI bytes). With wal_compression = on, same run: about 10 MB, 76.14% records, 23.86% FPI. Record bytes stay about the same (8.4 MB vs 7.8 MB); FPI bytes drop from 21.1 MB to 2.5 MB.
WAL levels: at minimal, `BEGIN; TRUNCATE wal; INSERT 100000 rows; COMMIT;` logs only a Storage CREATE, a pg_class update, three catalog index inserts and COMMIT; no data. At replica, even a one-row insert after TRUNCATE adds Standby LOCK entries, an INSERT+INIT heap entry and RUNNING_XACTS.

## Anti-patterns
- **fsync = off for speed**: any failure means fatal data loss; use asynchronous commit instead if losing the latest commits is acceptable.
- **full_page_writes = off**: torn pages after a crash cannot be repaired; fatal corruption.
- **Skipping data checksums in production**: corruption goes undetected; the overhead is minor.
- **commit_delay on non-OLTP systems**: it only helps many short concurrent transactions and adds latency otherwise.
- **Frequent checkpoints**: each one restarts FPI logging for every page touched next, inflating WAL.
- **minimal wal_level where backups or replicas are needed**: unlogged bulk operations cannot be replayed from an archive or on a replica.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- Per-batch commit cost on an outbox is mostly the WAL sync; batching many rows per transaction amortizes it, and commit_delay/commit_siblings only help when many producer transactions commit concurrently.
- `SET LOCAL synchronous_commit = off` on the dispatcher's "mark published" transaction risks only re-publishing (rows reappear as unpublished after a crash), which at-least-once delivery already tolerates; producer inserts should stay synchronous because losing them loses messages.
- Queue pages are rewritten constantly, so after each checkpoint the first touch of every page logs an FPI; with checksums, even hint-bit setting by claim scans logs FPIs. wal_compression and longer checkpoint intervals target exactly this.
- Measure WAL bytes per published message with `pg_waldump --stats` over one run started right after `CHECKPOINT`, and compare Heap vs FPI shares.
- The minimal level's skip-WAL optimization does not apply to rows inserted into an existing outbox table; it covers only relations created or truncated in the same transaction.

## Key Takeaways
1. Use synchronous_commit = off per transaction where losing the last ~0.6 s of commits is acceptable; never use fsync = off.
2. Expect FPIs to dominate WAL right after checkpoints; enable wal_compression when checksums or full_page_writes are on.
3. Measure WAL with LSN deltas and `pg_waldump --stats` rather than guessing.
4. Keep data checksums on; know they miss zeroed pages, non-main forks and CLOG.
5. Pick wal_sync_method with pg_test_fsync on the target hardware; consider a separate device for pg_wal.
6. Keep wal_level = replica unless you need logical decoding; minimal only for standalone servers without backups from WAL.

## Connects To
- **Ch 10**: WAL structure, checkpoints that trigger FPI logging, bgwriter writing standby snapshots.
- **Ch 9**: page eviction forcing WAL flush even under asynchronous commit.
- **Part I, hint bits (p. 71)** and **snapshots (p. 80)**: hint-bit FPIs and RUNNING_XACTS for replica snapshots.
- **Part III, locks (p. 204)**: exclusive locks logged for hot standby.
