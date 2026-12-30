# Chapter 10: Replication
*Understanding Distributed Systems, 2nd ed., pages 95–112*

## Core Idea
Replication buys availability and read scalability at the price of keeping replicas consistent through failures; the stronger the consistency you demand, the more coordination each request pays, so pick the consistency model deliberately and move coordination off the critical path where you can.

## Frameworks and Mechanisms

### State machine replication
Model each process as a deterministic state machine. If every replica executes the same operations in the same order, all reach the same state. The leader broadcasts state-changing operations to followers; most of the protocol exists for fault tolerance because processes crash and the network loses messages. Works for any service you can model as a state machine (e.g. a key-value store with put/get over a dictionary).

### Raft log replication
- Only the leader changes state. It appends each operation to a local **log**; an entry holds the operation (deterministic, may be arbitrarily complex such as CAS or a multi-operation transaction), its index, and the leader's term.
- Leader appends the entry (not yet applied), sends **AppendEntries** to followers. AppendEntries doubles as the heartbeat.
- Follower appends (does not apply) and acknowledges. When a **majority** acknowledges, the entry is **committed**; the leader applies it and advertises the highest committed index in later AppendEntries. Followers apply only entries they learn are committed.
- A committed entry is durable and will eventually be executed by all processes, not only the original majority.
- **Election restriction**: a process cannot vote for a candidate with a less up-to-date log, so a winner holds all committed entries. Compare last entries: higher term wins; same term, longer log wins.
- **Retries**: the leader retries AppendEntries indefinitely until a majority appended; they are idempotent (followers ignore entries already present).
- **Log repair**: AppendEntries carries the index and term of the preceding entry. A follower that lacks it rejects the request (no gaps). The leader retries with the last two entries, then three, and so on, to find the latest agreeing entry; the follower deletes everything after it and appends the leader's entries.

### Consensus
Processes decide a value such that every non-faulty process eventually agrees, all decisions are the same, and the value was proposed by some process. Equivalently a **write-once register** (thread-safe, linearizable, written once, read many). Raft's log is a sequence of WORs, i.e. a sequence of consensus instances. Acquiring a lease requires consensus. Use an off-the-shelf **coordination service** (etcd, ZooKeeper): a replicated hierarchical key-value store with watches; a lease is "create key with TTL, fail if it exists".

### Consistency models (strongest to weakest)
- **Linearizability (strong consistency)**: every request appears to take effect atomically at one point between invocation and completion; once it completes, all observers see it. Strongest guarantee for single-object requests. Achieved by sending all reads and writes to the leader, but the leader must first contact a majority to confirm it is still leader before serving a read. That confirmation considerably increases read latency and makes the leader a throughput chokepoint.
- **Sequential consistency**: operations occur in the same order for all observers, with no real-time guarantee of when they become visible. Achieved by pinning each client to one follower. Example: producer/consumer over a queue. Cost: if the pinned follower dies, the client loses access.
- **Eventual consistency**: any follower may serve a read; a client can read a newer state then an older one. Only guarantee: if writes stop, all replicas converge. Hard to program against (subtle, hard-to-reproduce bugs) but fine when staleness does not matter (e.g. a site visitor counter).

### CAP and PACELC
- **CAP**: under a network partition, choose availability (serve from reachable followers, lose strong consistency) or strong consistency (fail reads that cannot reach the leader). Partitions are a given, so the real choice is C versus A. CAP's definitions are narrow (availability = every request eventually answered, yet a very slow response is as bad as none), so treat availability/consistency as a spectrum.
- **PACELC**: if Partition, choose A or C; Else, choose Latency or Consistency. Even without partitions, stronger consistency means higher latency per operation. Equivalently: a trade-off between amount of coordination and performance. Some stores expose knobs (Cosmos DB, Cassandra).
- Design response: **move coordination off the critical path**.

### Chain replication
- Processes form a chain, head to tail. Writes go to the head, each process applies and forwards; the tail applies, then an acknowledgment flows back to the head, which answers the client (this variant follows CRAQ). Reads are served only by the tail. Strongly consistent without failures.
- **Control plane** (configuration manager) monitors health, removes faulty processes and keeps a single agreed topology; it must itself be fault-tolerant via state machine replication (e.g. Raft).
- Failure modes:
  - **Head fails**: successor becomes head, clients are notified. A write the head applied but never forwarded never reached the tail, so no one saw it and the client simply times out and retries.
  - **Tail fails**: predecessor becomes tail; it has every update the tail had.
  - **Intermediate X fails**: link predecessor to successor; the successor reports the sequence number of its last committed update to the control plane, which passes it to the predecessor to resend missing updates.
- Replace failed processes promptly, since each failure lowers how many more the chain tolerates: sync a new process with its predecessor, then make it the tail.
- Simple because a committed write has been processed by every process (unlike Raft where only a quorum saw it).
- Pros versus Raft: leader work split between head (sequences writes) and tail (serves reads from local state without contacting other replicas) gives higher throughput and lower response times; writes can be **pipelined**.
- Cons: write latency; one slow replica slows all writes (Raft waits only for a majority, so it rides out transient degradation); a failed process blocks commits until the control plane removes it.
- **Dirty/clean versions**: replicas keep multiple versions with a version number and dirty flag. Updates are dirty as they propagate; the tail's ack marks them clean. Any replica serves a read immediately if its latest version is clean; otherwise it asks the tail for the latest committed version. Spreads reads while staying linearizable.
- **Data plane / control plane split**: the data plane handles client requests and needs no leader; the control plane needs a leader only for occasional failures. A common pattern for reducing per-request coordination.

## Key Concepts
- **Committed entry**: a log entry acknowledged by a majority; durable and eventually applied everywhere.
- **Quorum**: a majority of processes; enough to make progress.
- **Write-once register**: the API view of consensus.
- **Coordination service**: consensus-replicated key-value store with watches, used for leases.
- **Data plane / control plane**: per-request critical path versus configuration and failure handling.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Raft fault tolerance | 2f+ 1 followers | 98 |
| Raft failures tolerated | up to ffailures | 98 |
| Chain replication failures tolerated | up to N −1 failures | 110 |
| Chain tolerates (in control plane discussion) | N −1 processes failing | 109 |
| CAP summary | pick two out of three | 106 |
| Log repair retry | last two log entries | 99 |

## Worked Example
Fault-tolerant key-value store: each node is a state machine over a dictionary accepting put(k, v) and get(k). The leader logs each put, replicates it with AppendEntries, commits on a majority, applies; followers apply once they learn the commit index. All nodes executing the same puts in the same order end in the same state; with 2f+1 nodes the store survives f failures.

## Anti-patterns
- **Serving linearizable reads from the leader's local state**: it may no longer be leader; it must confirm with a majority first.
- **Letting clients read from any follower while assuming strong semantics**: reads can go backward in time.
- **Treating CAP as a binary three-way pick**: partitions are unavoidable and the definitions are too narrow; reason about a spectrum and about latency (PACELC).
- **Implementing consensus yourself**: very hard to get right; use etcd or ZooKeeper.

## Key Takeaways
1. Use linearizability where correctness depends on it (e.g. a lease manager), and accept the per-read majority round trip it costs.
2. Pin clients to replicas for sequential consistency when you need ordering but can tolerate lag.
3. Use eventual consistency only where stale reads are harmless.
4. Expect latency to rise with consistency even without partitions; move coordination off the critical path.
5. Prefer chain replication for read-heavy linearizable workloads; prefer quorum (Raft) when a single slow replica must not stall writes.

## Connects To
- **Ch 9**: Raft election and lease-based leadership.
- **Ch 11**: replication without consensus or total order.
- **Ch 12**: durability requires replication; Spanner uses Paxos per partition.
- **Ch 13**: the outbox is conceptually state machine replication through a log.
