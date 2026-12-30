# Chapter 13: Asynchronous transactions
*Understanding Distributed Systems, 2nd ed., pages 145–154*

## Core Idea
Replace blocking 2PC with persistent messages: a local ACID transaction records the intent (outbox) or each step (saga), a relay or coordinator delivers it with retries, and receivers deduplicate with an idempotency key. The result is atomic but not isolated: the system is temporarily inconsistent, and isolation must be recovered by hand (semantic locks).

## Frameworks and Mechanisms

### Why not 2PC
- 2PC is synchronous and blocking: a slow or unavailable coordinator or participant stops the transaction.
- Because of that it is usually paired with blocking concurrency control (2PL), so participants hold locks while waiting for the coordinator, blocking every other transaction on those objects.
- It assumes available participants and short transactions. Replication can fix availability; nothing fixes transactions that by nature take hours or days.
- Participants in different organizations may refuse to let each other block their systems.

### Asynchronous atomic transaction (cashier's check model)
The issuing bank debits the source account; the check travels; the destination bank deposits it. Requirements: the check is never lost and never deposited twice. Neither bank waits for the other, so the transfer is **atomic and non-blocking**, but both accounts are inconsistent while the check is in transit, so asynchronous transactions are **atomic but not isolated**. Generalize the check as a **persistent message**: a network message guaranteed to be processed exactly once.

### Outbox pattern
Problem: a catalog service on a relational database also maintains a full-text search index in a separate service (e.g. Elasticsearch). Updating the database and then the search service leaves them inconsistent if the service crashes in between. 2PC is out: the database supports X/Open XA but the search service does not, and the catalog must not block when search is down. Temporary inconsistency is acceptable, so eventual consistency suffices.

Mechanism:
1. In the same local transaction that changes the product catalog, append a message to a dedicated **outbox table**. ACID guarantees the message exists if and only if the business change commits.
2. A dedicated **relay process** monitors the outbox table and sends each new message to the destination.
3. The relay deletes the message from the table only after it receives an acknowledgment of successful delivery.
4. Duplicates are expected: a relay that crashes after sending but before deleting resends on restart. Assign each message an **idempotency key** so the destination deduplicates and processes it once.
5. In practice the relay forwards to a **message channel** (Kafka, Azure Event Hubs) that delivers to one or more destinations **in the order the messages were appended**. Debezium is an open-source relay that does this.

Interpretation: conceptually state machine replication. The state is the catalog, the replication log is the outbox table.

Cost: delivery is at least once and the receiver must deduplicate; the stores are only eventually consistent.

### Sagas
Use when a transaction spans several services and failure needs extra steps (undo), which the one-message outbox cannot express.
- A saga is a distributed transaction made of local transactions T1, T2, ..., Tn, each with a **compensating local transaction** Ci that undoes its changes. Either all Ti succeed, or compensations undo the partial execution: atomicity without blocking.
- Mental model: each Ti guesses that the others will succeed; when the guess is wrong, issue an **"apology"** (the compensation), like an airline handling an overbooked flight.
- **Orchestrator** form: a transaction coordinator drives the participants.

Travel booking workflow (coordinator = travel service; participants = flight and hotel services; T1 book flight, T2 book hotel, C1 cancel flight):
1. Send T1 to the flight service. If it fails, no harm; mark the transaction aborted.
2. If T1 succeeds, send T2 to the hotel service. If it succeeds, mark the transaction successful.
3. If T2 fails, send C1 to cancel the flight; without it the transaction is left inconsistent and atomicity is broken.

Implementation rules:
- Communicate with participants asynchronously over **message channels** to tolerate temporary failures.
- Model the transaction as a **state machine** and **durably checkpoint** its state to a data store at every transition, so a restarted coordinator, or another process elected as coordinator, resumes from the last checkpoint.
- Duplicates are inevitable: a coordinator that crashes after sending a request but before checkpointing resends it; a timed-out request is retried. **Participants must deduplicate** incoming messages to be idempotent.
- Don't build the orchestration engine yourself: managed workflow services (AWS Step Functions, Azure Durable Functions) provide it.

### Isolation for sagas: semantic locks
Asynchronous transactions gave up ACID isolation. Recover some of it with **semantic locks**: mark every record the saga modifies with a **dirty flag**, cleared only when the saga ends. Another transaction that hits a dirty record either fails and rolls back its own changes or waits until the flag clears.

### Part II summary: how to reduce coordination
Failures are unavoidable, and coordination is expensive (complexity, scalability, performance). Reduce it by:
- keeping coordination off the critical path (chain replication);
- proceeding without coordination and apologizing when an inconsistency is detected (sagas);
- using protocols that give some consistency without coordination (CRDTs).

## Key Concepts
- **Persistent message**: a message guaranteed to be processed exactly once; the building block of asynchronous transactions.
- **Outbox table**: a table written in the business transaction that holds outgoing messages until a relay delivers them.
- **Relay process**: reads the outbox, sends to the destination or a message channel, deletes after acknowledgment.
- **Idempotency key**: an identifier on each message that lets the receiver discard duplicates.
- **Compensating transaction**: a local transaction Ci that semantically undoes Ti.
- **Orchestrator**: the saga coordinator that sequences steps and compensations and checkpoints state.
- **Semantic lock**: an application-level dirty flag that restores partial isolation to a saga.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Transactions 2PC cannot handle | hours or days | 145 |
| Persistent message guarantee | processed exactly once | 146 |
| Saga steps in the travel example | three local | 149 |

## Diagnostics and Procedures
**Choosing the asynchronous mechanism**
1. One store change must be mirrored to another system, with no undo path: outbox.
2. Several services must all succeed or be undone: saga with compensations, orchestrated, checkpointed.
3. Other transactions must not see the intermediate state: add semantic locks (dirty flags).

**Failure points to test**
1. Relay crashes between send and delete: duplicate send; receiver must dedupe by idempotency key.
2. Coordinator crashes between send and checkpoint: duplicate request on resume; participant must dedupe.
3. Request timeout: retry produces a duplicate; same rule.
4. Destination temporarily down: the producer must not block; the relay keeps the message until acknowledged.

## Worked Example
*Composed for this file from the catalog and search case the book describes; the book does not walk through it step by step.*

Catalog service plus search: adding product P runs one local transaction that inserts P and inserts outbox message M (with an idempotency key). The relay reads M, publishes it to Kafka, receives the acknowledgment, deletes M. If the relay crashes after publishing, it republishes M on restart; the search service sees M's key a second time and discards it. Catalog and search are briefly inconsistent, never permanently, and the catalog never blocks on search availability.

## Anti-patterns
- **Dual write (update the database, then the other system)**: a crash between them leaves the systems inconsistent.
- **2PC with a store that doesn't implement XA, or across organizations**: impossible or unacceptable blocking.
- **Deleting the outbox message before the delivery acknowledgment**: the message can be lost.
- **Assuming the relay or coordinator delivers once**: crashes and timeouts cause duplicates; receivers without deduplication process twice.
- **A coordinator that keeps saga state only in memory**: a crash loses progress; checkpoint every transition.
- **Forgetting that sagas are not isolated**: others see intermediate states unless semantic locks are added.

## Key Takeaways
1. Write the outgoing message in the same local transaction as the business change; never dual-write.
2. Delete or mark an outbox message only after the destination acknowledges it.
3. Give every message an idempotency key and deduplicate at every receiver; delivery is at least once.
4. Publish through an ordered message channel when destinations need append order.
5. For multi-step work, use a saga: a compensation per step, a durably checkpointed state machine, asynchronous channels, idempotent participants.
6. Add semantic locks when intermediate saga state must not be visible.
7. Prefer a managed workflow engine over a hand-built orchestrator.

## Connects To
- **Ch 5**: idempotency keys for deduplication (section 5.7).
- **Ch 10**: the outbox is state machine replication through a log; replicated stores and coordinator election.
- **Ch 11**: sagas are coordination avoidance ("apologize" later), like CRDTs.
- **Ch 12**: 2PC, 2PL and ACID isolation, which asynchronous transactions trade away.
- **Ch 23**: message channels in detail.
