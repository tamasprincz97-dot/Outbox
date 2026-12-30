# Chapter 14: Miscellaneous Locks
*PostgreSQL 14 Internals, pages 231–239*

## Core Idea
Besides relation and row locks, the heavyweight lock manager also protects catalog objects, relation extension, GIN pending-list cleanup and user-defined advisory resources; predicate locks share the `pg_locks` view but lock nothing — they track read/write dependencies for Serializable Snapshot Isolation.

## Mechanisms

### Non-object locks (`locktype = 'object'`)
- Anything stored in the system catalog that is not a relation (tablespaces, subscriptions, schemas, roles, policies, enum types, ...) is locked with an `object` heavyweight lock.
- Identified by three values: `database` (oid of the database, 0 for cluster-wide objects), `classid` (oid in `pg_class` of the catalog table that defines the object type, e.g. `pg_namespace`), `objid` (oid of the row in that catalog).
- `CREATE TABLE` takes an `AccessShareLock` on its schema (e.g. `public`) so nobody can drop it during the transaction. Dropping an object takes exclusive locks on the object and on everything it depends on.

### Relation extension locks (`locktype = 'extend'`)
- Adding pages to the end of a relation file is serialized by an `extend` heavyweight lock. Index vacuuming also uses it to forbid adding pages during an index scan.
- Differences from other heavyweight locks: released as soon as the extension is done, not at transaction end; cannot cause a deadlock, so they are not in the wait-for graph.
- Still, if an extension waits longer than `deadlock_timeout`, a deadlock check runs. With many processes inserting concurrently this can happen repeatedly and nearly paralyze the system (the check freezes heavyweight lock processing, Ch 13).
- Mitigation (since 9.6): heap files are extended by several pages at once, in proportion to the number of processes waiting for the lock, at most 512 pages per operation. B-tree index files are still extended one page at a time.

### Page locks (`locktype = 'page'`)
- Used only by GIN indexes, for the deferred-insertion pending list (`fastupdate` storage parameter, default on): new entries go to an unordered pending list and are later moved into the main structure.
- While entries are moved, the index metapage is locked exclusively so only one process moves them; regular index use is not blocked.
- Released when the task completes, not at transaction end; never cause deadlocks.

### Advisory locks (`locktype = 'advisory'`)
- Never acquired automatically; the application defines what they protect. Use them for resources that are not database objects (otherwise use `SELECT ... FOR` or `LOCK TABLE`).
- The resource needs a numeric ID; for a uniquely named resource, hash the name: `hashtext('resource1')`.
- Functions start with `pg_advisory` and combine words: `lock` (acquire), `try` (acquire only without waiting), `unlock` (release), `share` (shared mode; default exclusive), `xact` (hold until transaction end; default is until session end).
- A session-level lock survives `COMMIT` and must be released explicitly with `pg_advisory_unlock`.
- They work only if every process follows the same protocol.

### Predicate locks (SSI)
- Classic predicate locks locked conditions to prevent phantoms, but deciding whether two predicates overlap is unsolvable in general. PostgreSQL implements Serializable with Serializable Snapshot Isolation (SSI); predicate locks there lock nothing and only track dependencies.
- Snapshot isolation at Repeatable Read allows only write skew and the read-only transaction anomaly, both detectable as patterns in the dependency graph. WR dependencies are visible through regular locks; RW dependencies (T1 reads a row later changed by T2) need predicate locks.
- Tracking is on only at Serializable. A transaction at another level neither sets nor checks predicate locks, degrading the guarantee to Repeatable Read, so run all interrelated transactions at Serializable.
- On commit, a transaction is checked for dangerous dependencies and aborted if an anomaly is suspected.
- Mode is always `SIReadLock`; shown in `pg_locks` though they have their own infrastructure; may outlive the transaction.
- Granularity by access path: a sequential scan locks the whole relation (even rows the filter rejects); a B-tree index scan locks the read heap tuples and the scanned leaf index pages, covering the whole read range. Newly split leaf pages are locked too.
- Pool: `max_pred_locks_per_transaction` x `max_connections`, allocated at server start (not actually per transaction).
- Escalation (since v10): more than `max_pred_locks_per_page` tuple locks on one page become one page lock; more than the per-relation threshold of page locks become one relation lock. If `max_pred_locks_per_relation` is negative, the threshold is `max_pred_locks_per_transaction / abs(max_pred_locks_per_relation)` = 32 by default. Escalation causes false-positive serialization failures.
- Index support: B-tree; hash, GiST and GIN since v11. An index scan on an unsupported index locks the whole index, raising spurious aborts.
- Declare read-only transactions `READ ONLY`: if the lock manager sees no possible conflict, it releases their predicate locks and takes no new ones. `READ ONLY DEFERRABLE` also avoids the read-only transaction anomaly.

## Key Concepts
- **Object lock**: heavyweight lock on a non-relation catalog object, identified by `database`, `classid`, `objid`.
- **Relation extension lock**: `extend` lock serializing file growth; released immediately, no deadlocks.
- **Page lock**: `page` lock on a GIN metapage during pending-list cleanup.
- **Advisory lock**: application-defined lock on a numeric ID, session- or transaction-scoped.
- **SSI**: Serializable Snapshot Isolation, detecting anomalies from dependency patterns at commit.
- **SIReadLock**: the only mode of predicate locks; records reads, blocks nothing.
- **RW dependency**: one transaction reads a row that another later modifies; tracked by predicate locks.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `fastupdate` (GIN storage parameter) | on | GIN deferred insertion via pending list |
| `max_pred_locks_per_transaction` | 64 | x `max_connections` = predicate lock pool |
| `max_pred_locks_per_page` | 2 | Tuple predicate locks on a page before escalation to a page lock (v10) |
| `max_pred_locks_per_relation` | -2 | Page locks before relation lock; negative means `max_pred_locks_per_transaction / abs(value)` = 32 (v10) |
| `deadlock_timeout` | 1s | Also triggers deadlock checks for long relation extension waits |

## Diagnostics
- Object locks of the current backend:
  ```sql
  SELECT database, classid::regclass, objid, mode, granted
  FROM pg_locks WHERE locktype = 'object' AND pid = pg_backend_pid();
  ```
  (The author resolves `classid` via a subquery on `pg_class`.)
- Advisory locks:
  ```sql
  SELECT locktype, objid, mode, granted
  FROM pg_locks WHERE locktype = 'advisory' AND pid = pg_backend_pid();
  ```
- Predicate locks and their granularity:
  ```sql
  SELECT relation::regclass, locktype, page, tuple
  FROM pg_locks WHERE mode = 'SIReadLock' AND pid = 34753
  ORDER BY 1, 2, 3, 4;
  ```
  `locktype = relation` on a table means a seq scan or escalation; many `tuple` rows mean fine-grained tracking.

## Worked Example
Table `pred(n)` of 10,000 rows with index `pred_n_idx` at `fillfactor = 10`. At Serializable, `SELECT * FROM pred WHERE n > 100` uses a seq scan: one `relation` SIReadLock on `pred`. `WHERE n BETWEEN 1000 AND 1001` uses the index: two `tuple` locks on heap page 4 and one `page` lock on index page 28. Inserting 999 rows into that range splits leaf pages and adds `page` locks 266–269. `BETWEEN 1000 AND 1002` reads three tuples on one heap page, exceeding `max_pred_locks_per_page = 2`: they are replaced by one `page` lock on heap page 4.

## Anti-patterns
- **Mixing isolation levels among interrelated transactions while relying on Serializable**: non-Serializable transactions do not set or check predicate locks.
- **Sequential scans or unsupported indexes at Serializable**: lock the whole relation or index and increase false serialization failures.
- **Forgetting to unlock session-level advisory locks**: they persist after commit.
- **Heavy concurrent inserts that keep processes waiting for the extension lock beyond `deadlock_timeout`**: repeated deadlock checks can paralyze the system.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- High-rate concurrent `INSERT`s into an outbox table contend on the `extend` lock; bulk extension (up to 512 pages) mitigates heap growth, but each B-tree index still extends one page at a time. Watch for `Lock / extend` waits.
- Use `pg_advisory_xact_lock` (transaction-scoped) rather than session locks for a single-leader dispatcher or partition-maintenance job, so a crashed or returned connection cannot leak the lock past the transaction.
- Run outbox and inbox transactions at Read Committed unless Serializable is required; at Serializable, every claim scan adds SIRead locks and escalation can produce spurious serialization failures.

## Key Takeaways
1. Every catalog object a statement uses is protected by an `object` lock; drops lock dependencies too.
2. Extension and GIN page locks are released immediately and never deadlock, but long extension waits still trigger deadlock checks.
3. Use advisory locks for non-database resources; prefer the `xact` variants unless the lock must outlive the transaction.
4. Predicate locks only track dependencies; keep all related transactions at Serializable and use index scans on supported indexes.
5. Declare Serializable read-only transactions `READ ONLY` (and `DEFERRABLE` where waiting is acceptable).

## Connects To
- **Ch 12**: heavyweight lock infrastructure and `pg_locks`.
- **Ch 13**: deadlock detection and `deadlock_timeout`.
- **Ch 15**: `Lock` wait events, sampling waits.
