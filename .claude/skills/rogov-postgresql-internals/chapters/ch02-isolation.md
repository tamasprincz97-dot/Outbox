# Chapter 2: Isolation
*PostgreSQL 14 Internals, pages 39–61*

## Core Idea
PostgreSQL implements isolation with multiversion snapshot isolation, not locks, so it is stricter than the SQL standard at each level, but Read Committed still allows lost updates and read skew, and Repeatable Read still allows write skew and the read-only transaction anomaly. Pick the level by which anomalies your code can tolerate and whether it can retry serialization failures.

## Mechanisms

### Consistency and transactions
- Integrity constraints (`NOT NULL`, `UNIQUE`) are enforced by the database; consistency rules beyond them belong to the application. A correct sequence of statements may break consistency temporarily (debit then credit); a transaction makes it atomic.
- Correct transactions run concurrently can produce **anomalies**. Isolation must make concurrent execution equivalent to some serial order.

### The standard's levels and anomalies
- **Lost update**: two transactions read a row; both write a value computed from the old read; one change disappears. Forbidden at all standard levels.
- **Dirty read**: reading uncommitted changes. Allowed only at Read Uncommitted.
- **Non-repeatable read**: a row re-read gives a different result because another transaction updated or deleted it and committed. Allowed at Read Uncommitted and Read Committed.
- **Phantom read**: a repeated predicate query returns a different row set because another transaction inserted matching rows. Allowed up to Repeatable Read.
- **Serializable**: no anomalies at all, which is more than banning the four listed ones.
- The levels map to lock-based 2PL: lock writes only (RU), reads and writes (RC), all rows read and written (RR); Serializable needs predicate locks because a row that does not exist yet cannot be locked.

### PostgreSQL levels (snapshot isolation, MVCC)
Each transaction reads a consistent snapshot of data committed before it was taken. A row is locked only by concurrent update attempts; writes never block reads, reads never block anything.

| Level | Lost update | Dirty | Non-repeatable | Phantom | Other |
|---|---|---|---|---|---|
| Read Committed | yes | — | yes | yes | yes |
| Repeatable Read | — | — | — | — | yes |
| Serializable | — | — | — | — | — |

Read Uncommitted is accepted but behaves as Read Committed.

### Read Committed
- Snapshot per statement: a statement sees data as of its start, even if it runs long (`pg_sleep` test).
- **Non-repeatable reads** between statements: never decide on a value read by a previous statement (`IF (SELECT ...) THEN UPDATE` is a classic anti-pattern).
- **Read skew**: summing two rows with two statements while a transfer commits in between gives a wrong total. Fix: one statement (`SELECT sum(amount) ... WHERE client = 'bob'`).
- **VOLATILE function trap**: a `VOLATILE` function that runs its own query inside a long statement takes a fresh snapshot per call, so its results are inconsistent with the outer query. Only at Read Committed and only for `VOLATILE`, which are both the defaults.
- **Re-read of a locked row**: an `UPDATE` first selects rows by its snapshot, then updates them one by one; if a row is locked by another transaction it waits, and after that commits it re-reads only that row and applies its change. Result: read skew instead of a lost update (interest computed on a $1,000 total but applied to the new $900 balance).
- **Lost update** still happens when the application reads a value in one statement and writes a value computed outside the database in another (`SET amount = 800.00 + 100`).
- Fixes for RC: replace procedural checks with declarative constraints (`CHECK`); use a single SQL statement (CTEs with `INSERT`/`UPDATE`/`DELETE`, `INSERT ... ON CONFLICT`); as last resort explicit locks (`SELECT FOR UPDATE`, `LOCK TABLE`), which serialize work and give up MVCC's benefits.

### Repeatable Read
- Snapshot taken at the first statement and kept for the whole transaction: no non-repeatable reads and no phantoms.
- If a row it wants to update was changed by a transaction that committed after its snapshot, it fails with `ERROR: could not serialize access due to concurrent update`, even if the updates touch different columns. This replaces both the RC read skew and the lost update.
- Write transactions must be ready to retry; read-only transactions never get this error.
- Snapshot isolation leaves exactly two anomalies:
  - **Write skew**: two transactions read the same total, each debits a different row; the combined result violates the rule (Bob ends at -400 + 100).
  - **Read-only transaction anomaly**: T1 reads a sum and updates row A; T2 updates row B and commits; T3 (read-only) starts and sees T2 but not T1; then T1 commits. T2 must logically follow T1, so T3's view is inconsistent.

### Serializable
- Built on snapshot isolation; detects write skew and read-only anomalies and aborts with `ERROR: could not serialize access due to read/write dependencies among transactions` (reason code e.g. "Canceled on identification as a pivot, during commit attempt"; hint: may succeed if retried).
- `BEGIN ISOLATION LEVEL SERIALIZABLE READ ONLY DEFERRABLE` blocks a read-only transaction until it is safe; the only case in which a `SELECT` can be blocked by row updates.
- False positives: safe transactions may be aborted; the rate depends on indexes and available RAM and is hard to predict.
- Must be used by all transactions; mixed with other levels it silently behaves as Repeatable Read. Set `default_transaction_isolation` accordingly. Not available on replicas (v. 12 note). Declaring `READ ONLY` lowers its overhead.

## Key Concepts
- **Anomaly (phenomenon)**: incorrect outcome of individually correct transactions run concurrently.
- **Read skew**: a transaction sees different rows as of different points in time.
- **Write skew**: two transactions read overlapping data and write disjoint rows, breaking a rule over both.
- **Read-only transaction anomaly**: a read-only transaction observes a state inconsistent with any serial order.
- **Snapshot isolation (SI)**: each transaction reads a consistent snapshot of committed data; PostgreSQL uses its multiversion flavor (MVCC).
- **Serialization failure**: abort used by RR and Serializable instead of permitting an anomaly; the client must retry.
- **Predicate lock**: a lock on a condition rather than rows; needed for full lock-based isolation.

## Parameters and Defaults
| Parameter | Default (PG14) | What it controls |
|---|---|---|
| `default_transaction_isolation` | `read committed` | Level for transactions that do not set one |
| `transaction_isolation` | from the default | Level of the current transaction (`SHOW transaction_isolation`) |

## Diagnostics
- `SHOW transaction_isolation;` and `SHOW default_transaction_isolation;`
- Error texts identify the cause: `could not serialize access due to concurrent update` (RR/Serializable row conflict) versus `... due to read/write dependencies among transactions` (Serializable SSI detection).
- Reproduce interleavings with two psql sessions and `pg_sleep` inside a statement to see per-statement snapshots.

## Worked Example
Interest accrual at Read Committed. Bob has 200 + 800. Session 1: `UPDATE accounts SET amount = amount - 100 WHERE id = 3` (uncommitted). Session 2: `UPDATE accounts SET amount = amount * 1.01 WHERE client IN (SELECT client ... HAVING sum(amount) >= 1000)`. Session 2 selects Bob (total 1000 in its snapshot), updates id 2, blocks on id 3. Session 1 commits; session 2 re-reads only row 3 (700) and updates it: 202 and 707. Bob earned interest on 900, below the threshold: read skew. At Repeatable Read the same run ends with `could not serialize access due to concurrent update` and the data stays 200 / 700.

## Anti-patterns
- **Check-then-act across statements at RC** (`IF (SELECT amount ...) >= 1000 THEN UPDATE ...`): another commit can land between them.
- **Read a value, compute in the app, write it back**: lost update at RC; the database cannot know the value came from the row.
- **VOLATILE functions issuing queries inside long RC statements**: they see newer data than the outer statement.
- **Mixing Serializable with other levels**: Serializable silently degrades to Repeatable Read.
- **Explicit `LOCK TABLE` as a default fix**: it serializes work and cancels MVCC concurrency.

## Applies to Queue Tables
Inference from the chapter, not the author's claim.
- At Read Committed, a single `UPDATE ... WHERE id IN (SELECT ... FOR ... SKIP LOCKED)` or a CTE is one statement with one snapshot; splitting claim and mark into separate statements without row locks invites check-then-act races.
- `INSERT ... ON CONFLICT DO NOTHING` is the single-statement form the chapter recommends for insert-if-absent; a separate `SELECT` then `INSERT` is a check-then-act race.
- An RC `UPDATE` that waits on a locked row re-evaluates only that row on the newer version; relying on other rows read in the same statement can give read skew.
- Running dispatchers at Repeatable Read would turn concurrent updates of the same row into serialization failures that need retries.

## Key Takeaways
1. Default to Read Committed and express each decision as a single statement, a constraint, or `INSERT ... ON CONFLICT`.
2. Use Repeatable Read for multi-query read-only reports; it never fails for read-only work.
3. Any write transaction at RR or Serializable needs retry logic for serialization failures.
4. Use Serializable only if every transaction uses it; add `READ ONLY` (and `DEFERRABLE` for long reads) to cut aborts.
5. Use explicit row locks only when a single statement cannot express the logic.

## Connects To
- **Ch 4**: snapshots implement per-statement versus per-transaction visibility.
- **Ch 3**: xmin/xmax on tuples are what snapshots evaluate; xmax acts as a row lock.
- **Ch 1**: catalog and process model under these transactions.
