# Chapter 10: Write-Ahead Log
*PostgreSQL 14 Internals, pages 164–181*

## Core Idea
Every change made in RAM is first recorded as a WAL entry, and that entry must reach disk before the modified page does; checkpoints bound how much WAL recovery must replay, and bgwriter keeps dirty pages away from backends that need free buffers.

## Mechanisms

### What is logged
- Logged: page modifications in the buffer cache (writes are deferred); transaction commits and rollbacks (status lives in CLOG buffers, not yet on disk); file operations such as creating and deleting files and directories (must stay in sync with data).
- Not logged: UNLOGGED tables; temporary tables.
- Besides crash recovery, WAL serves point-in-time recovery from backup and replication.
- Why it pays: WAL is a sequential stream (even HDDs handle it), and entries are often smaller than a page, unlike random page writes.

### Logical structure: entries and LSN
- WAL is one stream of variable-length entries for the whole cluster. Each entry has a standard header with: transaction ID, resource manager, checksum, entry length, reference to the previous entry.
- A resource manager (Heap, Heap2, Btree, Transaction, XLOG, Standby, Storage, CLOG, ...) knows how to interpret and replay its entries; payload can be, for example, a page fragment to place at an offset.
- **LSN** (pg_lsn type): 64-bit byte offset from WAL start, shown as two hex 32-bit halves `0/3DF708D8`. Subtracting two LSNs gives bytes of WAL between them.
- **WAL-before-data rule for data pages**: each page header stores the LSN of the latest WAL entry that touched it (`page_header(get_raw_page(...)).lsn`). Before the page is flushed, WAL up to that LSN is forced to disk (FlushBuffer).
- **For CLOG pages** the latest LSN is tracked in RAM, not in the page; same rule applies (CLOG cache is usually 128 pages).
- If a page or CLOG buffer must be evicted before its WAL is on disk, the WAL is forced to disk first.

### WAL buffers
- WAL entries are first written into WAL buffers in shared memory (size wal_buffers; default −1 means 1/32 of the buffer cache).
- They work as a ring: new entries at the head, older ones saved to disk from the tail. Too small a WAL cache means disk syncs happen more often than necessary.
- `pg_current_wal_insert_lsn()` is the head; `pg_current_wal_lsn()` is the tail already written. Under low load they nearly coincide.

### Physical structure
- On disk: files (segments) in `PGDATA/pg_wal`, size wal_segment_size (16MB). Entries fill the current segment, then a new one starts.
- Segment size can be raised for high-load systems to reduce overhead, but only at `initdb --wal-segsize` (v. 11).
- File name: first 8 hex digits = timeline, rest = high LSN bits; low bits are the offset in the file (`pg_walfile_name_offset(lsn)`).

### Checkpoint
Recovery replays WAL forward from some start point. Starting too late corrupts pages; starting from the beginning is impossible. The checkpoint moves that start point forward. Stopping everything to flush all dirty pages would hang the system, so the checkpoint is spread over time by the **checkpointer** process.
1. **Start**: flushes what is instant: CLOG status, subtransaction metadata, a few other structures. Nothing is written to WAL at start; the current insert LSN becomes the checkpoint's REDO point.
2. **Execution**: tags every buffer dirty at checkpoint start (no I/O, fast). Then walks all buffers and writes the tagged ones. Pages are not evicted, so usage and pin counts are ignored. Pages go in buffer-ID order to limit random writes, alternating between tablespaces (v. 9.6). A backend that reaches a tagged buffer first may write it; tags are cleared either way, so each buffer is written once per checkpoint. Buffers dirtied after start are untagged and ignored.
3. **Completion**: when all tagged buffers are written, the checkpoint is complete. Only now does its start become the new recovery start point; earlier WAL is no longer needed. The checkpointer writes a CHECKPOINT_ONLINE (or CHECKPOINT_SHUTDOWN) WAL entry naming the REDO LSN, and updates `PGDATA/global/pg_control` ("Latest checkpoint location", "Latest checkpoint's REDO location"). Until then pg_control points at the previous checkpoint.

### Recovery
1. Postmaster starts the startup process, which reads pg_control. "shut down" means clean stop; "in production" on a non-running server means a crash.
2. Replay starts at the REDO LSN of the latest completed checkpoint (or from backup_label if present).
3. Each entry is applied to a page only if the page LSN is smaller than the entry LSN. Entries must be replayed strictly in order, so a newer page is never touched.
4. Full page images (FPI) are idempotent and applied regardless of page state; CLOG status bits are idempotent too, so CLOG pages need no LSN.
5. Replay goes through the buffer cache like normal updates. Missing files a WAL entry expects are recreated.
6. Unlogged relations are overwritten by their init forks.
7. A checkpoint secures the recovered state.
- No roll-back phase: an unfinished transaction has neither commit nor abort bits in CLOG but is known not to be running, so it counts as aborted.
- Clean shutdown: postmaster disconnects clients and runs a final checkpoint (CHECKPOINT_SHUTDOWN), so the next start needs no replay.

### Background writing (bgwriter)
- A backend evicting a dirty buffer must write it itself and wait. Checkpointer writes help but are not enough.
- bgwriter uses the eviction clock algorithm with two differences: its own clock hand that never lags the eviction hand and usually leads it; it does not decrement usage counts.
- It writes a dirty buffer that is unpinned and has usage count 0, i.e. likely to be evicted soon, so eviction victims are more often clean.
- Each round: write (moving average of buffers recently requested by backends) × bgwriter_lru_multiplier, capped at bgwriter_lru_maxpages, then sleep bgwriter_delay. With nothing dirty it sleeps until a backend accesses a buffer.

### Checkpoint pacing
- checkpointer compares actual progress (fraction of tagged pages written) with expected progress by time (elapsed fraction of checkpoint_timeout × checkpoint_completion_target) and by size (fraction of max_wal_size × checkpoint_completion_target already filled). Ahead of schedule it pauses; behind on either it catches up as fast as possible. Scheduled and size-triggered checkpoints use the same logic.
- After completion, WAL no longer needed is deleted, except files up to min_wal_size kept and renamed for reuse (v. 12, wal_recycle).

## Key Concepts
- **WAL**: write-ahead log; the log entry for a change must be on disk before the changed page.
- **LSN**: log sequence number, a 64-bit byte position in WAL.
- **Resource manager**: the component that interprets and replays one family of WAL entries.
- **Segment**: one WAL file in pg_wal, wal_segment_size bytes.
- **Checkpoint REDO location**: the insert LSN at checkpoint start; recovery begins there.
- **Checkpointer**: background process that executes checkpoints.
- **bgwriter**: background process that pre-writes buffers likely to be evicted.
- **Startup process**: process that performs recovery at server start.
- **Full page image (FPI)**: a WAL entry carrying a whole page, applicable to any page state.
- **Idempotent operation**: one that can be replayed regardless of the target's current state.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| wal_buffers | −1 (= 1/32 of buffer cache) | WAL cache size in shared memory |
| wal_segment_size | 16MB (read-only) | WAL file size; set only at initdb (v. 11) |
| checkpoint_completion_target | 0.9 (v. 14) | Fraction of the interval between checkpoint starts spent writing; never set to 1 |
| checkpoint_timeout | 5min | Scheduled checkpoint interval; usually raised, e.g. to 30 minutes |
| max_wal_size | 1GB | WAL volume that triggers an extra checkpoint; a target, not a hard limit |
| min_wal_size | 80MB | WAL kept for reuse after a checkpoint |
| wal_recycle | on | Rename old segments for reuse instead of delete/create (v. 12) |
| wal_keep_size | 0MB | Reserve WAL space (v. 12) |
| bgwriter_delay | 200ms | bgwriter sleep between rounds |
| bgwriter_lru_multiplier | 2 | Multiplier on recent buffer demand per round |
| bgwriter_lru_maxpages | 100 | Max pages written per bgwriter round |
| checkpoint_warning | 30s | Warn if size-triggered checkpoints come more often than this |
| log_checkpoints | off | Log each checkpoint's buffers, timing, distance |

Sizing rule: WAL needed for recovery covers the last completed checkpoint and the current one, so expected on-disk WAL ≈ (WAL generated per checkpoint interval) × (1 + checkpoint_completion_target). Before v. 11 it was 2 + checkpoint_completion_target.

## Diagnostics
- `SELECT pg_current_wal_insert_lsn();` before and after a workload, then `SELECT '<end>'::pg_lsn - '<start>'::pg_lsn;` gives WAL bytes. Repeat over time for WAL per unit of time (input to checkpoint sizing).
- `pg_current_wal_lsn()` vs `pg_current_wal_insert_lsn()`: written vs inserted position.
- `SELECT lsn FROM page_header(get_raw_page('t',0));` (pageinspect): latest WAL entry for a page.
- `pg_walfile_name_offset(lsn)`, `pg_ls_waldir()` (v. 10): segment file and size.
- `pg_waldump -p $PGDATA/pg_wal -s <lsn> -e <lsn>`: entry headers (rmgr, len, tx, lsn, prev, desc, blkref). Can also filter by transaction ID. Run as the postgres OS user.
- `pg_controldata -D $PGDATA`: cluster state, latest checkpoint and REDO location.
- log_checkpoints output: `wrote N buffers (x%)`, WAL files added/removed/recycled, write/sync/total time, `distance` and `estimate` (bytes between consecutive checkpoint starts).
- `pg_stat_bgwriter`:
  - `checkpoints_timed` (by checkpoint_timeout) vs `checkpoints_req` (on demand, including max_wal_size). High `checkpoints_req` relative to `checkpoints_timed` means checkpoints run more often than planned.
  - `buffers_checkpoint`, `buffers_clean` (bgwriter), `buffers_backend`. Healthy: `buffers_backend` well below `buffers_checkpoint + buffers_clean`.
  - `maxwritten_clean`: times bgwriter stopped at bgwriter_lru_maxpages.
  - Reset: `SELECT pg_stat_reset_shared('bgwriter');`

## Worked Example
An UPDATE of one row in table `wal` inside a transaction moves the insert LSN from 0/3DF708D8 to 0/3DF70920; the page header LSN becomes 0/3DF70920. COMMIT moves it to 0/3DF70948. The difference is 112 bytes for UPDATE plus COMMIT. pg_waldump shows a 69-byte Heap HOT_UPDATE entry with blkref to the table file and a 34-byte Transaction COMMIT entry.
Checkpoint: after `UPDATE big` leaves 4,119 dirty buffers at insert LSN 0/3E7EF7E0, `CHECKPOINT` brings dirty buffers to 0. WAL then holds a Standby RUNNING_XACTS entry at 0/3E7EF7E0 and an XLOG CHECKPOINT_ONLINE entry at 0/3E7EF818 with `redo 0/3E7EF7E0`; pg_control shows the same two locations. After `pg_ctl stop -m immediate` the state stays "in production", and the next start logs "redo starts at 0/3E7EF7E0".

## Anti-patterns
- **checkpoint_completion_target = 1**: the next checkpoint may become due before the previous one finishes, disrupting normal operation.
- **Leaving checkpoint_timeout at 5min without measuring WAL rate**: the default is likely too small.
- **Treating max_wal_size as a hard cap**: load spikes, unreplicated WAL and unarchived WAL can exceed it; replication and archiving must be monitored or the disk fills.
- **Letting backends write dirty buffers**: a high `buffers_backend` means backends wait on writes during eviction.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- Each insert, claim-update and delete on an outbox row produces Heap WAL entries plus a COMMIT entry; measure bytes per batch with `pg_current_wal_insert_lsn()` deltas around one dispatch cycle.
- A high-churn queue keeps many pages dirty; watch `buffers_backend` vs `buffers_clean` in `pg_stat_bgwriter` to see if claim and insert backends are paying for evictions.
- Size-triggered checkpoints under bursty producers show up as rising `checkpoints_req`; set max_wal_size from the measured WAL rate × (1 + checkpoint_completion_target).
- An UNLOGGED queue table writes no WAL but is reset from its init fork after a crash, losing every pending message: unacceptable for an outbox.
- A replication slot or archiver that lags keeps WAL on disk regardless of max_wal_size.

## Key Takeaways
1. Measure WAL volume by LSN subtraction; use it to set checkpoint_timeout and max_wal_size.
2. Aim for mostly timed checkpoints; use `checkpoints_req` and checkpoint_warning to detect size-triggered ones.
3. Keep checkpoint_completion_target below 1 (default 0.9).
4. Tune bgwriter until `buffers_backend` is small relative to `buffers_checkpoint + buffers_clean`; check `maxwritten_clean` for the maxpages cap.
5. Turn on log_checkpoints to see write/sync time and checkpoint distance.
6. Recovery time grows with WAL since the last checkpoint REDO point; longer intervals trade recovery time for less write overhead.

## Connects To
- **Ch 9**: dirty buffers, eviction and the clock hand that bgwriter shadows.
- **Ch 11**: commit durability modes, WAL writer, FPIs, wal_level and WAL compression.
- **Part I, CLOG and hint bits (pp. 70–71)**: commit status pages that the WAL protects.
