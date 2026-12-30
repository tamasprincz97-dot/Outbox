# Chapter 13: Row-Level Locks
*PostgreSQL 14 Internals, pages 210–230*

## Core Idea
A row lock is not an entry in shared memory but an attribute of the current heap tuple (its `xmax` plus infomask bits), so locking any number of rows is free; queuing is borrowed from heavyweight locks on transaction IDs and a short-lived `tuple` lock, which keeps waiters ordered only in the simple case and lets them be overtaken otherwise.

## Mechanisms

### Lock design: locks live in the tuple header
- Reads never lock rows (snapshot isolation). Writers must not modify the same row at once.
- Heavyweight locks are unsuitable per row: each costs hundreds of bytes of shared memory plus infrastructure, and the lock manager is not built for huge numbers of them. PostgreSQL also does not escalate row locks to page or table locks.
- Instead, the locker writes its transaction ID into `xmax` of the current tuple version and sets hint bits in `t_infomask`/`t_infomask2`. `UPDATE` and `DELETE` do this as part of marking the old version deleted; `SELECT ... FOR ...` does it without deleting.
- A transaction that wants the row and sees an active xid in `xmax` waits for that transaction to finish by requesting a `ShareLock` on its `transactionid` (Ch 12). Cost: the number of heavyweight locks is proportional to the number of concurrent processes, not to the number of locked rows.
- Downside: RAM holds no record of row locks, so waiters cannot form a queue on the row itself; that is what the tuple lock below is for. Another consequence: locking a row writes to the heap page.

### Four row-locking modes
Two exclusive (one holder) and two shared (many holders). X = conflict.

| Requested \ Held | FOR KEY SHARE | FOR SHARE | FOR NO KEY UPDATE | FOR UPDATE |
|---|---|---|---|---|
| **FOR KEY SHARE** | | | | X |
| **FOR SHARE** | | | X | X |
| **FOR NO KEY UPDATE** | | X | X | X |
| **FOR UPDATE** | X | X | X | X |

- **Update** (`FOR UPDATE`): may change any column and delete the tuple.
- **No Key Update** (`FOR NO KEY UPDATE`): may change only columns that are not part of a unique index, so foreign keys are not affected. `UPDATE` automatically picks the weakest sufficient mode; since keys usually stay unchanged, ordinary updates lock in No Key Update. An `UPDATE` that changes a key column uses Update (the `keys_updated` bit is set).
- **Share** (`FOR SHARE`): read the row and forbid any modification by others.
- **Key Share** (`FOR KEY SHARE`): forbid changing key columns (and deleting); any other column may change. The core uses only Key Share, for foreign key checks. Because Key Share is compatible with No Key Update, FK checks do not block concurrent updates of non-key columns.

### How the mode is encoded (pageinspect)
Bits read by the author's `row_locks()` function over `heap_page_items(get_raw_page(...))`:

| Column | Bit | Meaning |
|---|---|---|
| `lock_only` | `t_infomask & 128` | xmax_lock_only: tuple locked, not deleted, still current |
| `is_multi` | `t_infomask & 4096` | xmax_is_multi: `xmax` is a multixact ID |
| `keys_upd` | `t_infomask2 & 8192` | keys_updated: exclusive lock is Update, not No Key Update |
| `keyshr` | `t_infomask & 16` | xmax_keyshr_lock: shared lock |
| `shr` | `t_infomask & (16+64)` both set | Share rather than Key Share |

Observed combinations:
- `UPDATE` of a non-key column: `xmax` = xid, no bits (No Key Update, tuple deleted).
- `UPDATE` of the key: `xmax` = xid, `keys_upd`.
- `SELECT FOR NO KEY UPDATE`: `lock_only`.
- `SELECT FOR UPDATE`: `lock_only`, `keys_upd`.
- `SELECT FOR KEY SHARE`: `lock_only`, `keyshr`.
- `SELECT FOR SHARE`: `lock_only`, `keyshr`, `shr`.

### Multitransactions (multixacts)
- A single `xmax` cannot name several lockers, so a shared lock held by more than one transaction, or a shared lock combined with a compatible exclusive one (Key Share + No Key Update), is recorded as a **multixact**: a group of transactions with its own ID.
- Members and their modes live in files under `PGDATA/pg_multixact`; accessed pages are cached in shared memory (SLRU) and all changes are WAL-logged.
- Multixact IDs are 32-bit and issued independently of xids, so the same number can be both; `xmax_is_multi` disambiguates.
- Wraparound: multixacts must be "frozen" like xids: old multixact IDs are replaced by new ones, or by a plain xid if only one locker remains. Unlike regular xids (frozen in `xmin`), multixacts are frozen in `xmax`, because a current row can be share-locked again and again.
- Controlled by `vacuum_multixact_freeze_min_age`, `vacuum_multixact_freeze_table_age`, `autovacuum_multixact_freeze_max_age` and, since v14, `vacuum_multixact_failsafe_age`.

### Wait queue for exclusive modes (the tuple lock)
A transaction that is about to modify (or lock) a row:
1. If `xmax` and hint bits show an incompatible lock, acquire an exclusive heavyweight lock of type `tuple` on that tuple.
2. If needed, wait until incompatible lockers finish by requesting a lock on the `xmax` transaction ID (on every member if `xmax` is a multixact).
3. Write its own xid into `xmax` and set the hint bits.
4. Release the tuple lock if step 1 took it.

Why steps 1 and 4 exist: if all contenders simply waited on the holder's xid, they would race when it finishes and some could starve indefinitely (resource starvation). The tuple lock marks the first in line and guarantees it is next.

What `pg_locks` shows with four sessions updating the same row:
- T1 (holder): `relation` RowExclusiveLock, own `transactionid` ExclusiveLock.
- T2 (first waiter): additionally `tuple accounts(0,1)` ExclusiveLock **granted**, and `transactionid <T1>` ShareLock **not granted**. Wait event `Lock / transactionid`.
- T3, T4, ...: `tuple accounts(0,1)` ExclusiveLock **not granted**. Wait event `Lock / tuple`.

### Why waiters get overtaken
- If T1 aborts, each waiter moves up one step in order.
- If T1 commits: under Repeatable Read or Serializable, T2 gets a serialization failure and aborts, and so do the transactions behind it. Under Read Committed, T2 re-reads the new version and retries its update; it completes steps 3 and 4 and releases the tuple lock.
- T3 then wakes, sees a different xid in the new version's `xmax`, and the four-step workflow is over. The Read Committed retry (`heapam_tuple_lock`) waits directly on T2's `transactionid` **without taking the tuple lock**. T4 does the same. T3 and T4 now race for the row: the queue has fallen apart, and anyone who had joined it is dragged into the race.
- Conclusion: concurrent updates of the same row by many processes form a hotspot that becomes a bottleneck under load.

### Wait queue for shared modes
- Step 1 takes the tuple lock only when the row is locked in an exclusive mode; step 2 waits only for incompatible locks. So a request compatible with the current holders **jumps the queue**.
- Example: T1 holds `FOR SHARE`. T2 wants `UPDATE` (No Key Update conflicts with Share): it holds the tuple lock and waits on T1's xid. T3 asks `FOR SHARE`: compatible with T1, so it is granted immediately and `xmax` becomes a multixact {T1, T3}. When T1 commits, T2 wakes, sees the row still locked, and waits again, now on T3. T2 proceeds only when no shared lockers remain, which may never happen while new ones keep arriving.
- PostgreSQL uses shared row locks only for referential integrity, and FK checks rarely hurt because Key Share is compatible with No Key Update. Applications should usually avoid shared row locks.

### No-wait locks: NOWAIT, SKIP LOCKED, lock_timeout
- `NOWAIT` (on `SELECT ... FOR`, `LOCK`, `ALTER`) fails immediately instead of waiting: `ERROR: could not obtain lock on row in relation "accounts"`. Catch and handle it in the application.
- `UPDATE` and `DELETE` have no `NOWAIT`; lock the row first with `SELECT ... FOR UPDATE NOWAIT`, then modify it.
- `SKIP LOCKED` on `SELECT ... FOR` skips rows that are already locked and returns the available ones:
  ```sql
  SELECT * FROM accounts ORDER BY id FOR UPDATE SKIP LOCKED LIMIT 1;
  ```
  returns row 2 when row 1 is locked. Intended use: processing rows in batches and parallel processing of event queues; the author warns against inventing other uses.
- `lock_timeout` bounds the time spent waiting for a lock (unlike `statement_timeout`, which bounds total execution): `ERROR: canceling statement due to lock timeout`. Settable per session or lower (e.g. per transaction). Use it for DDL needing an exclusive lock under load and retry later.

### Deadlocks and their detection
- A deadlock is a cycle in the wait-for graph (edges from waiting process to holding process). Without a timeout the participants would wait forever, so the lock manager detects deadlocks.
- Detection is deferred: when a process fails to get a lock and sleeps, a timer of `deadlock_timeout` (1s) is set. If the lock arrives first, no check runs. Otherwise the process wakes and builds the wait-for graph and searches for cycles. **During the check, all heavyweight lock processing is stopped** to freeze the graph.
- No cycle: the process sleeps again. Cycle: one transaction is terminated, usually the one that ran the check; if the cycle contains an autovacuum process that is not freezing to prevent wraparound, autovacuum is terminated instead as lower priority.
- Most deadlocks come from row locks taken in different orders, even though the cycle is formally among heavyweight `transactionid` locks. Error shape:
  ```
  ERROR: deadlock detected
  DETAIL: Process 30423 waits for ShareLock on transaction 122877; blocked by process 30723.
          Process 30723 waits for ShareLock on transaction 122876; blocked by process 30423.
  CONTEXT: while updating tuple (0,2) in relation "accounts"
  ```
- Fix: acquire resources in the same order everywhere (e.g. ascending key).
- **A single `UPDATE` is not atomic with respect to locking**: it locks rows one by one as it updates them. Two multi-row `UPDATE`s that visit the same rows in different orders (one via seq scan, one via a descending index scan) can deadlock. This occurs in high-load systems with batch updates.
- Deadlocks indicate bad application design. Watch the server log and the `deadlocks` counter in `pg_stat_database`.

## Key Concepts
- **Row-level lock**: an `xmax` value plus infomask hint bits in the current tuple header; not represented in RAM.
- **xmax_lock_only**: hint bit saying `xmax` is a lock, not a deletion; the tuple is still current.
- **keys_updated**: hint bit distinguishing Update from No Key Update.
- **Multixact**: a separately numbered group of transactions sharing a row lock, stored in `pg_multixact`.
- **Tuple lock**: a heavyweight lock of type `tuple`, held only while queuing for a row, that orders the first waiter.
- **Resource starvation**: a waiter repeatedly losing the race for a resource and waiting indefinitely.
- **Wait-for graph**: processes as nodes, edges from waiter to holder; a cycle is a deadlock.
- **`deadlock_timeout`**: how long a waiter sleeps before running the deadlock check.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `deadlock_timeout` | 1s | Wait before a sleeping lock waiter runs deadlock detection |
| `lock_timeout` | not stated in this chapter | Maximum time to wait for a lock; error on expiry |
| `statement_timeout` | not stated in this chapter | Maximum total statement execution time |
| `vacuum_multixact_freeze_min_age` | not stated | Multixact freezing, analogous to xid freezing |
| `vacuum_multixact_freeze_table_age` | not stated | Multixact freezing, analogous to xid freezing |
| `autovacuum_multixact_freeze_max_age` | not stated | Forced anti-wraparound for multixacts |
| `vacuum_multixact_failsafe_age` | not stated (new in v14) | Multixact failsafe threshold |

## Diagnostics
- Hint bits of a page (requires `pageinspect`):
  ```sql
  SELECT lp, t_xmax, t_infomask, t_infomask2
  FROM heap_page_items(get_raw_page('accounts', 0));
  ```
  Decode with the bit table above.
- All row locks in a table (`pgrowlocks` reads heap pages, since RAM has nothing):
  ```sql
  CREATE EXTENSION pgrowlocks;
  SELECT locked_row, locker, multi, xids, modes, pids FROM pgrowlocks('accounts');
  ```
  `multi = t` means `locker` is a multixact ID; `modes` lists e.g. `{"Key Share","No Key Update"}`.
- Waits on a row:
  ```sql
  SELECT pid, wait_event_type, wait_event, pg_blocking_pids(pid)
  FROM pg_stat_activity WHERE pid IN (...);
  ```
  `Lock / transactionid` = the head waiter (holds the tuple lock); `Lock / tuple` = waiters behind it.
- Helper view `locks_accounts` over `pg_locks` showing `tuple` locks as `relation(page,tuple)`; look for `tuple ... ExclusiveLock granted = f` to count queued waiters.
- Deadlocks: server log messages and `pg_stat_database.deadlocks`.

## Worked Example
Overtaking in the exclusive queue. T1 updates `accounts id=1`. T2 updates the same row: holds `tuple accounts(0,1)` ExclusiveLock, waits for ShareLock on T1's xid. T3 and T4 update it too: each waits for the tuple lock (`Lock / tuple`, `pg_blocking_pids` = {T2} and {T2, T3}). T1 commits. Under Read Committed T2 re-reads, updates the new version and releases the tuple lock. T3 wakes, finds T2's xid in the new `xmax`, and retries by waiting for ShareLock on T2's xid directly, without a tuple lock; T4 does the same. T3 and T4 now race. Conclusion: avoid hot rows updated concurrently.

## Anti-patterns
- **Many processes updating the same row**: the tuple-lock queue collapses after the first commit and waiters race; a hotspot becomes a bottleneck.
- **Shared row locks (`FOR SHARE`) in high-load application code**: compatible newcomers jump the queue and starve exclusive waiters.
- **Taking row locks in inconsistent order**: the main source of deadlocks.
- **Assuming a multi-row `UPDATE` locks atomically**: rows are locked one by one in plan order; two plans with different orders can deadlock.
- **Inventing uses for `SKIP LOCKED` beyond batches and queues**: most tasks have simpler solutions.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- `SELECT ... FOR NO KEY UPDATE SKIP LOCKED` is the pattern the author endorses for event queues; it takes the No Key Update mode, which stays compatible with Key Share FK checks from referencing tables and avoids the tuple-lock queue entirely because locked rows are skipped, not waited for.
- Each claim writes `xmax` and hint bits into the heap page, so claiming rows dirties pages and generates WAL even before the publish-time `UPDATE`/`DELETE`.
- Workers that claim overlapping rows with plain `FOR UPDATE` (no `SKIP LOCKED`) recreate the hot-row race; and if two claim queries scan in different orders, the per-row locking of a single statement can deadlock.
- Avoid `FOR SHARE`/`FOR KEY SHARE` on outbox rows: concurrent shared lockers turn `xmax` into multixacts, adding `pg_multixact` traffic and multixact freezing work.
- Keep claim transactions short: each blocked worker waits on the claimer's xid, and only after `deadlock_timeout` (1s) does a deadlock check run.

## Key Takeaways
1. Row locks cost nothing in memory but write to the heap tuple; reads never take them.
2. Plain `UPDATE` locks No Key Update; changing a unique-index column takes Update.
3. Use `FOR NO KEY UPDATE` rather than `FOR UPDATE` when keys are not changed, so FK checks (Key Share) are not blocked.
4. The tuple lock orders only the first waiter; after a Read Committed retry waiters race. Design away hot rows.
5. Use `SKIP LOCKED` for batch and queue processing, `NOWAIT` to fail fast, `lock_timeout` to bound DDL waits.
6. Lock rows in a consistent order; a multi-row `UPDATE` locks in plan order.
7. Monitor `pg_stat_database.deadlocks` and the server log; a deadlock check freezes all heavyweight lock processing.

## Connects To
- **Ch 12**: `transactionid` and `tuple` heavyweight locks implement row-lock waiting; `pg_blocking_pids`.
- **Ch 14**: other heavyweight lock types; predicate locks at Serializable.
- **Ch 15**: `Lock` wait events and sampling them.
