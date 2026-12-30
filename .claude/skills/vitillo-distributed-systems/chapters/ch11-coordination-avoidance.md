# Chapter 11: Coordination avoidance
*Understanding Distributed Systems, 2nd ed., pages 113–128*

## Core Idea
Total order broadcast needs consensus, serializes updates through one process and is unavailable under partitions; if instead updates merge deterministically (CRDTs) or the program is monotonic (CALM), replicas can accept writes anywhere and still converge, and causal consistency is the strongest model you can keep while staying available and partition tolerant.

## Frameworks and Mechanisms

### State machine replication decomposed
Two ingredients: **fault-tolerant total order broadcast** (every replica gets the same updates in the same order) and a **deterministic update function**. Total order broadcast is equivalent to consensus, is a scalability bottleneck (one sequencer, e.g. the Raft leader), and is subject to CAP.

### Broadcast protocols (built on unicast such as TCP)
- **Best-effort broadcast**: delivered to all non-faulty processes if the sender does not crash. Send to each member one by one over reliable links; a sender crash midway leaves some without it.
- **Reliable broadcast**: eventually delivered to all non-faulty processes even if the sender crashes.
  - **Eager reliable broadcast**: each process retransmits to the group on first delivery; costs N^2 messages for N processes.
  - **Gossip broadcast**: retransmit to a random subset; probabilistic, but the miss probability can be made negligible by tuning. Use for very large groups where deterministic protocols do not scale.
- **Total order broadcast**: reliable broadcast plus same delivery order everywhere; fault-tolerant versions need consensus.

### Eventual consistency, formally
- **Eventual delivery**: every update applied at one replica is eventually applied at all.
- **Convergence**: replicas that applied the same updates eventually reach the same state.
Conflicts can be reconciled with consensus off the critical path (better availability and performance than total order), but the reconciliation logic is hard.

### Strong eventual consistency and CRDTs
Define a deterministic outcome for every conflict and there are no conflicts by design. **Strong convergence**: replicas that executed the same updates have the same state. Gives systems that are available, strongly eventually consistent and partition tolerant.
- Protocol: a query is answered from the local copy; an update is applied locally then the object is broadcast; a received object is merged with the local one.
- Convergence conditions: the object's states form a **semilattice** (partially ordered), and **merge returns the least upper bound** (hence idempotent, commutative, associative). Such a type is a **convergent replicated data type**, part of the CRDT family. Example: integers merged with max converge to the global maximum despite reordering and duplication.
- Works even over unreliable broadcast if replicas periodically exchange and merge states (**anti-entropy**); naive exchange is expensive.
- CRDTs exist for registers, counters, sets, dictionaries, graphs, and they **compose** (a dictionary of registers is a convergent key-value store).

### Registers
- **Last-writer-wins (LWW)**: each update gets a timestamp, a Lamport timestamp plus a replica id to break ties. Merge keeps the greater timestamp. Problem: concurrent updates are resolved by timestamp, which may not make sense.
- **Multi-value (MV)**: tag updates with a vector clock (version vectors in practice); merge returns the union of concurrent updates; the application resolves them.

### Dynamo-style data stores (Dynamo, Cassandra, Riak KV)
- Every replica accepts reads and writes. A write goes to all N replicas in parallel, waits for W acks; a read goes to all, waits for R replies, returns the most recent. Entries behave as LWW or MV registers.
- **W + R > N**: quorums intersect, so at least one read reply has the latest version. Not linearizable on its own: a write that succeeds on fewer than W replicas leaves replicas inconsistent; avoiding that requires bundling writes into an atomic transaction.
- Typical: majority quorums. Smaller R speeds reads but makes writes slower and less available (keeping W + R > N). W = R = 1 maximizes performance at the cost of consistency.
- Quorum replication = best-effort broadcast + anti-entropy:
  - **Read repair**: the client writes the latest entry back to replicas that returned stale data. Good for hot keys, not sufficient alone.
  - **Replica synchronization**: a background process on every replica finds and repairs differences, exchanging **Merkle tree** hashes via gossip to minimize data sent.

### CALM theorem
A program has a consistent, coordination-free distributed implementation **if and only if it is monotonic**. Monotonic: new inputs refine the output and never retract prior output (set union; CRDTs). Non-monotonic: variable assignment. CALM's consistency is about program output being independent of input order, not linearizability of reads and writes. A counter built from write() depends on order; one built from increment() does not. Assignment becomes monotonic when combined with a logical clock (LWW, MV).

### Causal consistency and COPS
- Preserves happened-before (cause visible before effect) with a partial order: causally related operations ordered the same everywhere; concurrent ones may be seen in different orders. Weaker than strong, stronger than eventual; "consistent enough" for many applications; provably the strongest model compatible with availability and partition tolerance.
- **Causal+**: no disagreement about unrelated operations either, by using LWW registers (object + logical timestamp as version), so replicas never diverge forever.
- **COPS** (Clusters of Order-Preserving Servers), geo-distributed: clients use their local replica. A read returns the newest local value; the client records key → version in a dependency dictionary. A write carries a copy of that dictionary; the replica assigns a version, applies locally (safe because values are LWW registers), acks with the version, then broadcasts asynchronously. A receiving replica applies a replicated write only after all its dependencies are committed locally.
- Trade-off: a replica that fails after committing locally but before broadcasting loses the write; accepted to avoid waiting on long-distance replicas before acking.

## Key Concepts
- **Anti-entropy**: periodic state exchange and merge that makes replicas converge.
- **Semilattice / least upper bound**: the algebra that guarantees CRDT convergence.
- **Monotonic program**: output only grows with input; coordination-free per CALM.
- **Dependency dictionary**: COPS client-side record of versions read, attached to writes.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Eager reliable broadcast cost | N^2 times | 115 |
| Gossip subset example | e.g., 2 | 115 |
| Quorum intersection rule | W + R > N | 121 |
| Max performance setting | W = R = 1 | 121 |
| Inconsistent quorum setting | W + R < N | 121 |
| Cosmos DB consistency models | choose among 5 | 128 |

## Worked Example
Social network: a user uploads a picture, then adds it to a gallery. Under eventual consistency the gallery may reference the picture before it replicates, showing a placeholder. Under causal consistency (COPS) the gallery write carries the picture's version as a dependency, and a remote replica holds the gallery update until the picture is committed locally.

## Anti-patterns
- **Assuming W + R > N gives linearizability**: partially applied writes still leave replicas inconsistent.
- **Relying on read repair alone**: cold keys never converge; add background replica synchronization.
- **Using LWW where concurrent updates both matter**: one is silently discarded; use MV registers and resolve in the application.
- **Modeling state as read/write registers when the operation is commutative**: it forces coordination; use increments, sets and other monotonic operations.

## Key Takeaways
1. Ask whether the program is monotonic; if so it needs no coordination.
2. Design state as CRDTs (merge = least upper bound) to accept writes at any replica.
3. Tune W and R to the read/write mix, keeping W + R > N when you need reads to see the latest write.
4. Use causal consistency when cause-before-effect matters but you must stay available under partitions.
5. Minimize coordination to build scalable, available systems; some stores expose the trade-off as a knob.

## Connects To
- **Ch 10**: total order broadcast is what Raft provides; CAP and consistency models.
- **Ch 12**: atomic transactions are needed to make quorum writes consistent.
- **Ch 13**: sagas also proceed without coordination and "apologize" later.
