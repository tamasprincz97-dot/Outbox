# Chapter 9: Leader election
*Understanding Distributed Systems, 2nd ed., pages 89–94*

## Core Idea
A leader election must give at most one leader at a time (safety) and must eventually finish despite failures (liveness); in practice a lease on a fault-tolerant store gives you a leader, but a lease alone never guarantees mutual exclusion, so the protected resource must also reject stale writers.

## Frameworks and Mechanisms

### Safety and liveness
General properties of distributed algorithms. Safety: nothing bad happens (here, never two leaders). Liveness: something good eventually happens (an election completes).

### Raft leader election
A state machine with three states: **follower** (recognizes another process as leader), **candidate** (runs an election for itself), **leader**.
- Time is split into **election terms**, numbered with consecutive integers (logical timestamps). Each term starts with an election; at most one leader per term.
- All processes start as followers. The leader sends periodic heartbeats stamped with its term. A follower that hears no heartbeat before its timeout presumes the leader dead, increments the term, becomes candidate, votes for itself and asks all processes for votes, stamping the request with the term.
- A candidate stays a candidate until one of three outcomes:
  1. **It wins**: a majority votes for it. Each process votes for at most one candidate per term, first come first served, so at most one candidate can win a term. It becomes leader and starts heartbeating.
  2. **Another wins**: it receives a heartbeat from a leader whose term is greater than or equal to its own; it returns to follower. (A leader that sees a heartbeat with a greater term does the same.) This happens, for example, when a candidate was paused by a long GC and another process won meanwhile.
  3. **No winner (split vote)**: several followers became candidates at once and none got a majority. The candidate times out and starts a new election. The election timeout is drawn at random from a fixed interval to make a repeat split vote unlikely.

### Lease-based election (what to use in practice)
Do not implement election from scratch unless you need zero external dependencies. Use a fault-tolerant key-value store with a **linearizable compare-and-swap** plus an **expiration time (TTL)**.
- CAS(K, Vo, Vn): atomically sets K to Vn only if its current value equals Vo; otherwise K is unchanged and the operation fails.
- TTL: the key expires unless renewed.
- Each competitor tries to create the lease key with CAS; the first to succeed is leader until it stops renewing.
- Expiration can be implemented client-side (the DynamoDB lock client does this), but it is more complex and still needs CAS in the store.

### Why the lease is not enough: fencing with a version number
A lease holder that reads, modifies and writes a shared file may no longer hold the lease when it writes: the OS can preempt it until the lease expires, or the lease can expire while the write is in flight. Comparing the expiry with the local clock fails because clock sync is imperfect; demanding that the expiry be "far enough in the future" narrows the window but is not foolproof.
- Fix: give the resource a **version number** incremented on every update. The holder reads value and version, computes, then writes conditional on the version being unchanged, atomically via CAS in the store.
- If the store has no conditional writes, design for an occasional race. It can be acceptable, e.g. two momentary leaders performing the same **idempotent** update do no harm.

### Cost of having a leader
- Removes concurrency, simplifying design, but becomes a **scalability bottleneck** when its work outgrows one process.
- A **single point of failure with a large blast radius**: if election stops working or the leader misbehaves, the whole system can go down.
- Mitigation: **partition** and elect a leader per partition. More complexity, but this is what many distributed data stores do because they partition anyway.
- The lease store itself must be fault-tolerant, which means it must replicate its state (Ch 10).

## Key Concepts
- **Election term**: a consecutive integer acting as a logical timestamp; a term has at most one leader.
- **Split vote**: no candidate gets a majority in a term; resolved by randomized timeouts and a new election.
- **Lease**: a TTL key acquired with CAS; held while renewed.
- **Compare-and-swap**: atomic conditional update of K from Vo to Vn.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Votes per process per term | at most one candidate in a term | 90 |
| Votes needed to win | majority of processes | 90 |
| Raft states | one of three states | 90 |

## Anti-patterns
- **Relying on the lease alone for mutual exclusion**: a paused or slow holder writes after expiry; clock checks and safety margins are not foolproof.
- **Implementing leader election yourself**: only justified when you need zero external dependencies.
- **A leader that does a lot of work**: it becomes the bottleneck and a large-blast-radius single point of failure.
- **A lease store on a single node**: if it fails, no one can acquire leases.

## Key Takeaways
1. Get leadership from a lease on a linearizable CAS + TTL store (etcd, ZooKeeper style), not a hand-rolled algorithm.
2. Make every write the leader performs conditional on a version number (CAS) so a stale leader is rejected.
3. Where conditional writes are impossible, make the leader's updates idempotent so two momentary leaders do no harm.
4. If you must have a leader, minimize its work and be prepared to occasionally have more than one.
5. Scale leadership by partitioning: one leader per partition.

## Connects To
- **Ch 10**: Raft replication builds on this election; the lease store must be replicated with consensus; linearizability is defined there.
- **Ch 12**: the same version-number CAS is the per-object optimistic concurrency control used in applications.
