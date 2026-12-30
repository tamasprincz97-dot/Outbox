# Chapter 12: Transactions
*Understanding Distributed Systems, 2nd ed., pages 129–143*

## Core Idea
A transaction makes a group of operations look like one atomic operation; inside one database this rests on an isolation level (chosen consciously, because the default is weak) and a write-ahead log, while across data stores atomicity needs two-phase commit, which is slow, blocking and requires every participant to speak the protocol.

## Frameworks and Mechanisms

### ACID
- **Atomicity**: no partial failures; if the transaction fails, whether by its own error (divide by zero) or a database crash midway, all its changes are undone.
- **Consistency**: application invariants hold (a transfer neither creates nor destroys money). The application's job, unrelated to replication consistency models; safe to ignore.
- **Isolation**: concurrent transactions behave as if each ran alone; no race conditions.
- **Durability**: committed changes survive a crash. Persisting to one disk is not enough against storage failure; durability needs replication.

### Race conditions
- **Dirty write**: overwriting a value written by a transaction that has not committed.
- **Dirty read**: observing a write of a transaction that has not completed.
- **Fuzzy read**: reading an object twice and seeing two values because another transaction updated it in between.
- **Phantom read**: reading a set matching a condition while another transaction adds, updates or deletes matching objects (summing salaries while employees are deleted gives a wrong sum at commit).

### Isolation levels
An isolation level is defined by the race conditions it forbids. Stronger = more protection, less performance.
- **Serializability**: the only level that forbids all races; the effect equals some serial order, which need not match commit order (Y may appear before X even if X committed first).
- **Strict serializability**: serializability plus linearizability's real-time guarantee; a completed transaction's effects are immediately visible to all later transactions.
- Both are slow because they need coordination: transactions wait, and may be aborted when they no longer fit a serializable execution.
- Rule: choose the isolation level consciously, or the store chooses for you; PostgreSQL's default is read committed. If in doubt, choose strict serializability.
- Vendor documentation of isolation levels does not always match the formal definitions (Jepsen is the formal reference).

### Concurrency control protocols
**Pessimistic: two-phase locking (2PL)**
- Read locks are shared and block writers; a write lock is exclusive and blocks readers and writers. A lock manager tracks granted locks, holders and waiters.
- **Expanding phase**: only acquire locks. **Shrinking phase**: only release. Obeying this provably gives strict serializability.
- **Strict 2PL**: release locks only at transaction completion, so another transaction cannot read uncommitted data and then be forced into a **cascading abort** (wasted work) if the writer aborts.
- **Deadlocks**: X waits on Y's lock and Y on X's. Detect after the fact, abort a "victim", restart it.

**Optimistic: optimistic concurrency control (OCC)**
- Assumes conflicts are rare and transactions short. A transaction writes to a local workspace; at commit the store validates it against other running transactions' workspaces, using per-transaction timestamps that fix the serialization order. Success copies the workspace into the store; failure aborts and restarts.
- Uses short-held physical locks (**latches**) on internal structures during validation; these are not logical locks.
- Fits read-heavy workloads or rarely conflicting writes. Pessimistic is better for conflict-heavy workloads because it avoids wasted work.

**Read-only transactions** can wait on shared locks under 2PL or fail validation under OCC. Serving common reads from a snapshot reduces these costs.

**Multi-version concurrency control (MVCC)**
- In this model, a write creates a new version and read-only transactions read an immutable snapshot without waiting on row writers. Snapshot timing and abort behavior depend on the implementation and isolation level.
- PostgreSQL example: `SERIALIZABLE READ ONLY` can receive a serialization failure. `SERIALIZABLE READ ONLY DEFERRABLE` can wait at the start for a safe snapshot. See [PostgreSQL transaction isolation](https://www.postgresql.org/docs/current/transaction-iso.html#XACT-SERIALIZABLE).
- Write transactions still use 2PL or OCC. Because most transactions are read-only, MVCC is the most widely used scheme.
- MVCC + 2PL: writers lock what they read and write. At commit the transaction manager assigns a unique commit timestamp TCi to all new versions; one transaction commits at a time. A read-only transaction with start timestamp TSj reads the newest committed version with timestamp ≤ TSj, so if TSj≥TCi it sees everything that transaction wrote.

### Per-object OCC with a version number (implement this yourself)
Each object has a version incremented on every update. Read value and version, compute locally, write conditional on the version being unchanged, atomically via compare-and-swap. Example: read version 42; update succeeds only if still 42, and sets 43 atomically; otherwise abort and restart. Same mechanism as fencing a lease holder (Ch 9).

### Write-ahead log (WAL)
Atomicity and durability within one store: every change is logged to disk before it is applied, each entry holding transaction id, object id, old value and new value. Normally unread; after an abort or crash it has enough information to redo committed changes and undo those of a failed transaction. Only works within a single data store: two separate transactions in two banks' stores cannot give an atomic transfer.

### Two-phase commit (2PC)
- Roles: a **coordinator** (e.g. the client that starts the transaction) and **participants**.
- **Prepare**: the coordinator asks each participant whether it is prepared to commit. **Commit**: if all say yes, it orders commit; if any says no or does not respond promptly, it orders abort.
- **Two points of no return**:
  1. A participant that voted "ready" must commit later no matter what, and cannot progress until the coordinator decides. If the coordinator crashes, the participant is stuck.
  2. Once the coordinator decides after hearing all votes, it cannot change its mind; it retries a temporarily down participant until the request succeeds.
- Costs: multiple round trips; if coordinator or a participant fails, every process in the transaction blocks until it returns; every participant must implement the protocol, so two arbitrary data stores cannot simply be combined.
- Hardening: replicate the coordinator (and participants) with consensus (e.g. Raft) to survive coordinator failure.
- Atomic commit is **uniform consensus**: all processes, faulty ones included, must agree. That is harder than general consensus, which binds only non-faulty processes. General consensus can still replicate each process's state to make 2PC robust.

### NewSQL: Spanner
- Data is split into key-value partitions; each partition is replicated across data centers with Paxos. The group leader replicates a write transaction to a majority, then applies it, and acts as **lock manager** running 2PL for that partition.
- Cross-partition transactions use **2PC**: the client initiates, one involved group leader coordinates, the other leaders participate. Coordinator and participants log transaction state into WALs replicated in their groups, so a new elected leader resumes the transaction after a crash.
- Isolation: **MVCC + 2PL**. Read-only transactions are lock-free on a consistent snapshot; write transactions use 2PL to create new versions, giving strict serializability.
- Timestamps without a central timestamp service (which would bottleneck): clocks return **uncertainty intervals** [tearliest, tlatest] with tearliest≤treal≤tlatest with very high probability. A committing transaction takes tlatest as its timestamp, then waits the uncertainty period before committing and releasing locks, so any transaction that starts afterward sees its changes. GPS and atomic clocks in every data center keep the interval small.
- CockroachDB instead uses **hybrid-logical clocks** (physical plus logical timestamp).

## Key Concepts
- **Isolation level**: an abstraction defined by the race conditions it forbids.
- **Cascading abort**: a reader of uncommitted data must abort when the writer aborts; strict 2PL prevents it.
- **Latch**: a short physical lock on internal structures, distinct from a logical lock.
- **Point of no return**: a 2PC state after which a vote or decision cannot be revoked.
- **Uniform consensus**: agreement binding faulty processes too; what atomic commit needs.
- **Commit-wait**: Spanner's wait of the clock uncertainty before releasing locks.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| PostgreSQL default isolation | read committed | 133 |
| Default choice when unsure | choose strict serializability | 133 |
| MVCC visibility rule | TSj≥TCi | 136 |
| Version-number OCC example | version 42 | 137 |
| Version after successful CAS | 43 (atomically) | 137 |
| Spanner commit wait | (tlatest−tearliest) | 142 |
| Spanner clock uncertainty | less than 10ms | 143 |

## Diagnostics and Procedures
**Choosing concurrency control**
1. Mostly read-only transactions: use MVCC snapshots to reduce contention and check the engine's isolation behavior.
2. Writes that rarely conflict, short transactions: optimistic (OCC or per-object version CAS).
3. Conflict-heavy writes: pessimistic 2PL; plan for deadlock detection and victim restarts.
4. Name the isolation level explicitly; check the vendor's level against the formal definition.

**2PC failure handling**
1. Participant down after decision: coordinator retries until success.
2. Coordinator down after a participant voted yes: participant blocks, holding its state, until the coordinator returns; replicate the coordinator to remove this.

## Worked Example
Bank transfer between two banks with separate data stores: running a withdrawal transaction and a deposit transaction independently leaves money missing if the second fails, because each WAL only guarantees atomicity locally. 2PC makes both commit or both abort, but only if both stores implement it, and both block on any failure.

## Anti-patterns
- **Accepting the default isolation level**: PostgreSQL silently gives read committed.
- **Trusting vendor isolation names**: they don't always match the formal definitions.
- **Releasing locks before commit**: allows reads of uncommitted data and cascading aborts.
- **OCC under heavy conflict**: aborted transactions waste work.
- **2PC across stores you don't control or that don't implement it**: it cannot work, and it blocks on any failure.
- **Treating a disk write as durability**: storage fails; replicate.

## Key Takeaways
1. Pick the isolation level deliberately; default to strict serializability when unsure.
2. Use MVCC to reduce read/write blocking and handle aborts required by the selected isolation level.
3. Use a version-number compare-and-swap for read-compute-write on a single object.
4. Keep atomicity within one store's transaction whenever possible; the WAL guarantees only local atomicity.
5. Use 2PC only with short transactions, cooperative participants and a replicated coordinator; otherwise go asynchronous (Ch 13).

## Connects To
- **Ch 9**: version-number CAS fences stale lease holders.
- **Ch 10**: replication supplies durability; Paxos/Raft replicate 2PC coordinator and participants; linearizability underlies strict serializability.
- **Ch 11**: quorum writes need transactions to avoid partial application.
- **Ch 13**: asynchronous transactions replace blocking 2PC with persistent messages, outbox and sagas.
