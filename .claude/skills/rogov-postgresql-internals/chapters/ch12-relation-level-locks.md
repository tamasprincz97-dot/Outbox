# Chapter 12: Relation-Level Locks
*PostgreSQL 14 Internals, pages 199–209*

## Core Idea
Heavyweight locks are long-term, shared-memory locks with modes, a fair wait queue, deadlock detection and instrumentation (`pg_locks`); relations are locked in one of eight modes, and a single strong request in the queue blocks every later request, even compatible ones.

## Mechanisms

### Lock classification
- **Granularity**: coarse locks (table) forbid concurrent access to unrelated pages and rows; fine locks (row) allow it but multiply the number of locks. Lock escalation (replace many fine locks by one coarse lock above a threshold) is one way to cap memory; PostgreSQL uses it for predicate locks (Ch 14), not for row locks (Ch 13).
- **Modes**: what matters is the compatibility matrix, not the names. More compatible modes and finer grain give more concurrency.
- **Duration**: long-term locks (heavyweight locks on relations and other objects, row-level locks) are held usually until the end of the transaction and have queues, deadlock detection and instrumentation, because their upkeep is cheap compared with the protected work. Short-term locks (locks on memory structures, Ch 15) last a few CPU instructions, have few modes and little or no instrumentation. Predicate locks (Ch 14) are not locks at all.

### Heavyweight locks
- Live in server shared memory and are visible in `pg_locks`.
- Total capacity = `max_locks_per_transaction` x `max_connections`. The pool is shared by all transactions, so one transaction may hold more than `max_locks_per_transaction` locks; only the total is limited. The pool is allocated at server start, so changing either parameter needs a restart.
- A process that cannot get a lock joins a queue and sleeps; it burns no CPU and is woken by the OS when the lock is released.
- Almost all are acquired and released automatically at transaction end. Exceptions: relation locks can be taken explicitly (`LOCK TABLE`), advisory locks are always user-managed.
- Lock types in `pg_locks.locktype`: `transactionid`, `virtualxid`, `relation`, `tuple`, `object`, `extend`, `page`, `advisory`.

### Locks on transaction IDs
- Every transaction holds an `ExclusiveLock` on its own virtual ID and, once it has one, on its real xid.
- Two modes: shared (compatible with itself) and exclusive (compatible with nothing).
- Waiting for a transaction to finish = requesting a lock on its ID in any mode. The request cannot be granted while the owner runs; when the owner ends, its lock disappears and the waiter wakes. This is how row-lock waits are queued (Ch 13): the number of heavyweight locks scales with concurrent processes, not with locked rows.

### Relation-level lock modes
Eight modes; X = conflict.

| Requested \ Held | AS | RS | RE | SUE | S | SRE | E | AE | Typical command |
|---|---|---|---|---|---|---|---|---|---|
| Access Share (AS) | | | | | | | | X | `SELECT` |
| Row Share (RS) | | | | | | | X | X | `SELECT FOR UPDATE/SHARE` |
| Row Exclusive (RE) | | | | | X | X | X | X | `INSERT`, `UPDATE`, `DELETE` |
| Share Update Exclusive (SUE) | | | | X | X | X | X | X | `VACUUM`, `CREATE INDEX CONCURRENTLY` |
| Share (S) | | | X | X | | X | X | X | `CREATE INDEX` |
| Share Row Exclusive (SRE) | | | X | X | X | X | X | X | `CREATE TRIGGER` |
| Exclusive (E) | | X | X | X | X | X | X | X | `REFRESH MAT. VIEW CONCURRENTLY` |
| Access Exclusive (AE) | X | X | X | X | X | X | X | X | `DROP`, `TRUNCATE`, `VACUUM FULL`, `LOCK TABLE`, `REFRESH MAT. VIEW` |

Conclusions:
- Access Share conflicts only with Access Exclusive: a `SELECT` runs alongside almost anything but blocks `DROP`.
- The first four modes allow concurrent heap modification; the last four do not.
- `CREATE INDEX` takes Share: compatible with itself (several indexes can be built at once) and with readers, but blocks `INSERT`/`UPDATE`/`DELETE`, and is blocked by unfinished writers. `CREATE INDEX CONCURRENTLY` takes the weaker Share Update Exclusive: slower, can fail, but writes continue.
- `ALTER TABLE` variants use Share Update Exclusive, Share Row Exclusive or Access Exclusive depending on the subcommand.
- An `UPDATE` takes Row Exclusive on the table and on each of its indexes.

### Wait queue (fair queue)
A process joins the queue if its request conflicts with a held lock **or with any lock requested by a process already queued**. Consequence: once a strong request (e.g. Access Exclusive for `VACUUM FULL`) waits, every later request queues behind it, even an Access Share `SELECT` that is compatible with everything currently granted. When the holder ends (commit or abort), all its locks are released and the first queued process gets its lock and wakes; the rest proceed in order.

## Key Concepts
- **Heavyweight lock**: a long-term lock in shared memory with modes, a queue, deadlock detection and `pg_locks` visibility; "lock" without qualifier means this.
- **Virtual transaction ID (virtualxid)**: the ID every transaction locks exclusively from its start, before (or without) getting a real xid.
- **Fair wait queue**: a request waits if it conflicts with held locks or with earlier queued requests.
- **Lock escalation**: replacing many fine-grained locks with one coarse lock above a threshold.
- **`pg_blocking_pids(pid)`**: returns the PIDs queued before or holding a lock incompatible with what `pid` wants.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `max_locks_per_transaction` | 64 | Multiplied by `max_connections` gives the shared heavyweight-lock pool; restart required |
| `max_connections` | 100 | Second factor of the lock pool size |

## Diagnostics
- Locks held by a backend:
  ```sql
  SELECT locktype, virtualxid, transactionid AS xid, mode, granted
  FROM pg_locks WHERE pid = 28980;
  ```
  `granted = f` marks the waiting request.
- Compact helper view used throughout Part III:
  ```sql
  CREATE VIEW locks AS
  SELECT pid, locktype,
    CASE locktype
      WHEN 'relation' THEN relation::regclass::text
      WHEN 'transactionid' THEN transactionid::text
      WHEN 'virtualxid' THEN virtualxid
    END AS lockid, mode, granted
  FROM pg_locks ORDER BY 1, 2, 3;
  ```
- Who blocks whom (since 9.6):
  ```sql
  SELECT pid, pg_blocking_pids(pid), wait_event_type, state, left(query,50)
  FROM pg_stat_activity WHERE pid IN (...);
  ```
  A holder that is `idle in transaction` with an empty blocker list and `wait_event_type = Client` is the root of the chain; waiters show `wait_event_type = Lock`.

## Worked Example
Session 1 runs `UPDATE accounts ... WHERE id = 1` and stays open (Row Exclusive on `accounts` and `accounts_pkey`). Session 2 runs `CREATE INDEX ON accounts(client)`: `ShareLock`, `granted = f`, blocked by session 1. Session 3 runs `VACUUM FULL accounts`: `AccessExclusiveLock`, not granted, `pg_blocking_pids = {s1, s2}`. Session 4 runs `SELECT * FROM accounts`: `AccessShareLock`, not granted, `pg_blocking_pids = {s3}` — it is compatible with session 1's lock but queues behind `VACUUM FULL`. After session 1 rolls back, `CREATE INDEX`, `VACUUM` and the `SELECT` complete one after another.

## Anti-patterns
- **Running a strong-lock command (`VACUUM FULL`, `ALTER TABLE`, `CREATE INDEX`) on a busy table while a long transaction is open**: it queues behind the transaction and every later reader and writer queues behind it.
- **Leaving transactions idle in transaction after a write**: the Row Exclusive lock blocks Share-and-stronger requests and becomes the head of a lock chain.
- **Plain `CREATE INDEX` on a table under write load**: Share blocks all writers; use `CREATE INDEX CONCURRENTLY`.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- Producers (`INSERT`) and the dispatcher (`SELECT ... FOR NO KEY UPDATE`, `UPDATE`, `DELETE`) take only Row Share and Row Exclusive, which are mutually compatible; contention between them is row-level, not relation-level.
- `VACUUM` (Share Update Exclusive) coexists with queue traffic; `VACUUM FULL`, `TRUNCATE`, `DROP` or detaching/attaching partitions via Access Exclusive stalls the whole queue and everything that arrives after them.
- Run DDL on queue tables with `lock_timeout` (Ch 13) so a waiting DDL does not freeze the producer path.
- Many partitions and indexes each cost one relation lock per statement in the shared pool; size `max_locks_per_transaction` accordingly.

## Key Takeaways
1. Read the conflict matrix by row: the first four modes allow concurrent writes, the last four do not.
2. Expect a queued strong lock to block compatible newcomers; the queue is fair, not greedy.
3. Use `pg_blocking_pids` with `pg_stat_activity` to find the root of a lock chain.
4. Prefer `CREATE INDEX CONCURRENTLY` on tables under write load.
5. The lock pool is `max_locks_per_transaction` x `max_connections` and is fixed at server start.

## Connects To
- **Ch 13**: row-lock waits are implemented as waits on `transactionid` and `tuple` heavyweight locks; deadlock detection.
- **Ch 14**: other heavyweight lock types (`object`, `extend`, `page`, `advisory`) and predicate locks.
- **Ch 15**: short-term locks and wait events (`Lock` wait type).
