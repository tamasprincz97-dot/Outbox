# Chapter 4: Snapshots
*PostgreSQL 14 Internals, pages 80–91*

## Core Idea
A snapshot is three numbers (xmin, xmax, xip_list), not a copy of data; tuple visibility is computed from them against each tuple's xmin and xmax. The oldest snapshot xmin across a database is its horizon, and anything that holds it back stops vacuum from removing dead tuples anywhere in that database.

## Mechanisms

### When snapshots are taken
- **Read Committed**: a new snapshot at the start of each statement, active only for that statement.
- **Repeatable Read, Serializable**: one snapshot at the first statement of the transaction, active until the transaction ends.

### Visibility rule (rough form)
- A tuple is visible if the snapshot includes its xmin transaction's changes and excludes its xmax transaction's changes. A transaction's changes are included if it committed before the snapshot was taken; a transaction sees its own uncommitted changes; aborted changes are never visible. xmin–xmax intervals of one row's versions do not overlap, so each row shows at most one version. Exact rules: `heapam_visibility.c`.

### Snapshot structure
- PostgreSQL does not record commit times for visibility (only start order via xid, and current status in ProcArray), so it must capture the status of all transactions at snapshot time (`GetSnapshotData`):
  - **xmin**: oldest active xid; every xid below it is finished (committed or aborted).
  - **xmax**: latest committed xid + 1; xids at or above it are running or do not exist yet.
  - **xip_list**: active xids (virtual xids excluded).
- Test for a committed xid: if `xid < xmin`, visible; if `xmin <= xid < xmax`, visible only if not in xip_list; if `xid >= xmax`, invisible.
- Consequence: no snapshot of an arbitrary past moment, hence no flashback/temporal queries, even though old tuples exist.
- `track_commit_timestamp` (off) records commit times but is not used for visibility; WAL commit times are used only for point-in-time recovery.

### Own changes: cmin/cmax
- A tuple header field holds the command number within the transaction: `cmin` for insertion, `cmax` for deletion, shared in one field. If a row is inserted and deleted in the same transaction, a **combo** identifier is stored and the backend keeps the real pair (`combocid.c`).
- The snapshot also stores the current command number, so a cursor opened earlier does not see rows its own transaction inserted later, at any isolation level.

### Transaction horizon
- A transaction's horizon is its snapshot's xmin; with no active snapshot (RC between statements) it is its own xid, if assigned. All xids beyond the horizon are finished, so it can only see current versions there.
- Visible as `pg_stat_activity.backend_xmin`.
- Virtual transactions use snapshots and have horizons; a virtual transaction with no active snapshot is transparent (though `backend_xmin` may still show an old value).
- **Database horizon** = oldest xmin among all transactions in the database (`ComputeXidHorizons`). Dead tuples older than it are invisible to everyone and can be vacuumed; newer ones cannot.
- What holds the horizon:
  - a long RR or Serializable transaction, real or virtual;
  - a real (xid-assigned) RC transaction, even while **idle in transaction**;
  - a virtual RC transaction only while it is executing a statement.
- One horizon per database: a long transaction blocks cleanup of all tables, including ones it never touched. Shared catalog tables use a cluster-wide horizon over all databases; temporary tables consider only the owning process.

### System catalog snapshots
- Catalog reads do not use the transaction snapshot; the server behaves as if each catalog query gets a fresh one (`GetCatalogSnapshot`, with caching). Example: at RR, a `NOT NULL` added after the snapshot is still enforced on the next `INSERT`. Isolation holds because the `ALTER TABLE` would have blocked had the transaction touched the table first.

### Exporting snapshots
- `pg_export_snapshot()` returns an ID (e.g., `00000004-0000006E-1`); another transaction at RR or Serializable runs `SET TRANSACTION SNAPSHOT '<id>'` before its first statement and sees exactly the same data (used by parallel `pg_dump`). Valid only while the exporting transaction lives. Normal visibility rules apply to later changes on both sides.

## Key Concepts
- **Snapshot**: the set of visible versions of all rows, defined by xmin, xmax, xip_list (and a command number).
- **Snapshot xmin**: oldest xid active at snapshot creation; lower boundary.
- **Snapshot xmax**: last committed xid + 1; upper boundary.
- **xip_list**: xids active at snapshot creation.
- **cmin / cmax**: command numbers of insertion and deletion within the creating/deleting transaction.
- **Combo CID**: stand-in value when a tuple has both cmin and cmax.
- **Transaction horizon**: the xmin of a transaction's snapshot (or its own xid).
- **Database horizon**: the oldest transaction horizon in the database; the vacuum cutoff.
- **Exported snapshot**: a snapshot shared between sessions by ID.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `track_commit_timestamp` | off | Records commit times; not used for visibility |

## Diagnostics
- `SELECT pg_current_snapshot();` (`txid_current_snapshot()` before v. 13) returns `xmin:xmax:xip_list`, e.g. `790:792:790`.
- `SELECT backend_xmin FROM pg_stat_activity WHERE pid = pg_backend_pid();` shows a session's horizon; the oldest `backend_xmin` across sessions is what holds the database horizon.
- Look for sessions idle in transaction with an assigned xid, and long RR/Serializable transactions.
- Pseudocolumns `xmin`, `cmin` on rows inserted by the current transaction show command numbers.

## Worked Example
xid 790 inserts Alice and stays open; 791 inserts Bob and commits. An RR session takes `790:792:790`. Then 790 commits, and 792 updates Bob and commits. The page holds `(0,1) 790 c`, `(0,2) 791 c | 792 c`, `(0,3) 792 c`. The snapshot returns only `(0,2)`: 790 is in xip_list, so Alice is invisible; 791 is in range and not active, so Bob's first version is visible; 792 >= xmax, so its delete and new version are invisible. Later, a session whose transaction has xid assigned keeps `backend_xmin = 793` while the xid counter advances to 794; after `COMMIT` it moves to 795 and the dead tuples become vacuumable.

## Anti-patterns
- **Long transactions combined with frequent updates**: the held horizon blocks vacuum and bloats tables and indexes.
- **Idle in transaction after a write**: a real xid at RC holds the horizon even when doing nothing.
- **Assuming "simultaneous" transactions see the same data**: use snapshot export.
- **Expecting flashback queries**: PostgreSQL cannot reconstruct past snapshots.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- Every published-and-updated or deleted outbox row stays as a dead tuple until no snapshot in the database could see it; one long report, migration or idle-in-transaction session anywhere in the database blocks that cleanup.
- Keep claim-publish-commit transactions short: while a batch transaction holds its xid (and RC statement snapshots), it is itself part of the horizon.
- Monitor `min(backend_xmin)` in `pg_stat_activity` against the current xid to see how far the horizon lags.
- Putting the queue in a separate database from long analytic sessions isolates its horizon, since the horizon is per database (shared catalogs excepted).

## Key Takeaways
1. Read a snapshot as `xmin:xmax:xip_list` and apply the three-range rule to explain any visibility result.
2. Use `backend_xmin` in `pg_stat_activity` to find the session holding the horizon.
3. End transactions promptly; never leave a writing session idle in transaction.
4. Use RR for consistent multi-statement reads, knowing it holds the horizon for its whole duration.
5. Use `pg_export_snapshot` / `SET TRANSACTION SNAPSHOT` when several sessions must read the same state.

## Connects To
- **Ch 3**: xmin, xmax, hint bits and cmin/cmax in the tuple header.
- **Ch 2**: per-statement versus per-transaction snapshots define RC and RR behavior.
- **Ch 1**: ProcArray in shared memory; visibility map as a shortcut around visibility checks.
