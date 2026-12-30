# Chapter 12 (Appendix A): A Brief Look at Fundamental Database Design Decisions
*Database Performance at Scale, pages 250–264*

## Core Idea
Sharding scheme, replication topology and consistency level, consensus algorithm, storage structure (B-tree vs LSM tree) and record layout (row vs column) are fixed early, are hard or impossible to change later, and each one determines which workloads a database serves well.

## Frameworks and Mechanisms

### Sharding
Goal: balanced reads and writes across all nodes, none overloaded while others idle. With built-in sharding, data modeling decides balance (e.g. high-cardinality partition keys). If you define the strategy yourself, you own the balancing decisions; shards receiving more requests than others mean rethink the strategy.
- **Range-based sharding**: contiguous key ranges. Best for range lookups, otherwise prone to hotspots (Bigtable, HBase).
- **Hash-based sharding**: even, random distribution by algorithm. Best for most scenarios (Cassandra, ScyllaDB, DynamoDB, Redis).
- **Per-node vs per-core**: per-node is most common. Per-core (shard-per-core) splits each server into shared-nothing units of core, RAM, storage and network I/O; with shard-aware drivers a client sends each query directly to the owning core, which minimizes hot shards and removes hops. Gains require powerful servers (ScyllaDB-style architecture).

### Replication
Replication is synchronous, so it affects runtime performance; a poorly chosen scheme becomes a bottleneck. It can run on explicit command or continuously in the background; the infrastructure must accommodate either. A replication strategy selects which nodes get each portion of data, optionally with primary and secondary replicas. Decide the number of nodes in each replica set:
- **No replication (sharded only)**: load balancing, no high availability.
- **Single primary, multiple read-only secondaries**: some availability (a secondary can take over), but all writes go to the primary, which bottlenecks write-intensive workloads. Mitigation: spread primaries for different data portions across nodes.
- **Active-active leaderless**: every node accepts reads and writes; losing part of the cluster loses no data. Leads to eventual consistency.

**Replication factor (RF)**: number of nodes holding a portion of data. **Consistency level (CL)**: how many replicas must confirm an operation.
- **ALL**: write must reach disk on all replicas; read waits for all and fails if any one does not respond. Most restrictive.
- **Numeric levels**: usually one through three nodes, chosen by how many replicas the operator expects to crash. Less restrictive, faster.
- **QUORUM**: a majority of the replica set confirms; multi-datacenter setups often have sub-levels by datacenter.
- Read and write CL are independent: ONE for data that need not be consistent, QUORUM for the regular or "unsure" case, ALL to effectively force full data repair.

### Consensus algorithms
Quorum gives persistence, consistency and low latency but not the linearizability, isolation and atomicity transactions need (e.g. a compare-and-set: increment a counter if below 42). Consensus algorithms make replicas act as a coherent unit and tolerate failures of less than half the replicas despite message loss and reordering. Properties: **Validity** (a decision was proposed by some replica), **Agreement** (nodes do not decide differently), **Stability** (a decision stays forever), **Termination** (it eventually reaches all correct replicas).
- **Leader-based (Raft)**: designed to be simple; replicates a log of commands from leader to followers (the "replicated state machine"), with built-in leader election. Each replica is follower, candidate or leader. Every decision is a state change in the replicated state machine. The client may not know the leader, so it sends to any node; followers re-route to the leader, which replicates the decision to its followers. On leader failure followers become candidates, and one becomes leader after votes from a majority of replicas. Cost: periods of silence during election, when requests are not served.
- **Leaderless (Paxos)**: earlier than Raft; proved quorum-based distributed decisions. Each replica plays one or more of proposer, acceptor, learner (nodes usually combine them). Two phases: propose a value with a sequence number; once a majority of acceptors confirm, the confirmation phase; once a majority confirms again, the decision is made. After a decision no participant returns to the first phase; each new decision needs a new run, so Paxos is always embedded in a larger algorithm (e.g. distributed log replication). Raft reduced Paxos' complexity at the cost of imbalance in node roles.
- **Choosing**: leader-based is simpler to implement and maintain and converges faster; leader election is as complex as leaderless algorithms but rare. The single leader limits scaling consensus on large clusters, where leaderless helps. Sharding the decisions themselves is another option, but the added complexity may not be worth it.

### B-tree vs LSM tree
LSM trees are optimized for heavy write workloads, B-trees for heavy read workloads.
- **LSM tree**: append-only; never updates values, only adds new ones, so a read may have to search a while across files (read amplification). Compaction merges into fewer, larger files; the choice and timing of compaction strategy largely decide the read penalty. Built-in caching can make reads fast as well as writes.
- **B-tree**: updated in place. Fast reads: the structure and lack of duplication make it much more efficient to search; a read is one straightforward path down the tree instead of a search through many files. Each write traverses the tree to the location, updates the value or adds a leaf; disk intensive even for small records; faster disks can help. Snapshots of the tree enable rollback and point-in-time restore, and suit transactions (read, snapshot, roll back if conflict resolution fails).

### Record storage: row vs column
Disk data is split into fixed-size blocks, the smallest I/O unit; a lookup loads every block holding the data, so the fewer blocks, the faster. On spinning disks data locality also matters: adjacent data beats dispersed. Row stores write a table row by row (one block holds cells of one row); column stores write it column by column (all names together, all ages together). Converting between layouts is not feasible because of the I/O required, so the choice is effectively permanent and follows the access pattern.
| | Row-oriented | Column-oriented |
|---|---|---|
| Fits | OLTP: add/delete entities, fetch all attributes of one entity | OLAP: aggregate few columns over many records, rarely modify except appends |
| Pros | Insert, update, delete easy; appending a row is optimal | Very high compression even with simple RLE (same data type per column); skips unneeded columns |
| Cons | Lower compression, more space; reads unneeded columns (whole block read) | Full-record read/write much slower; modification efficient only when appending |
| Examples | Cassandra, ScyllaDB, Postgres, MySQL | Google BigQuery, Amazon Redshift |
For row stores prefer narrow tables: the more columns, the less likely a query needs all of them; queries needing one or a few columns make a row store too expensive.

## Key Concepts
- **Eventual consistency**: an update eventually reaches all nodes holding the data, so repeated queries return the same answer.
- **Replicated state machine**: Raft's log of commands copied from leader to followers.
- **Shard-aware driver**: a client that routes each query directly to the core owning the data.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Typical numeric consistency level | one through three | 254 |
| CAS example | below 42 | 255 |
| Consensus fault tolerance | less than half of replicas | 255 |

## Anti-patterns
- **Range sharding for non-range workloads**: hotspots.
- **Single-primary replication for write-intensive workloads**: the primary is the bottleneck.
- **Treating quorum as transactional**: it lacks linearizability, isolation and atomicity.
- **Row store for single-column aggregates** or **column store for whole-record OLTP**.
- **Wide row-store tables**: queries read data they throw away.

## Key Takeaways
1. Prefer hash-based sharding unless range lookups dominate; model high-cardinality keys so automated sharding balances.
2. Pick CL per operation; read and write levels are independent.
3. Use consensus (Raft or Paxos-based) only where you need transactional guarantees; expect leader-election pauses with leader-based protocols.
4. B-trees favor reads and transactions; LSM trees favor writes and depend on compaction and caching for reads.
5. Choose row vs column layout from the access pattern up front; it cannot be changed cheaply.

## Connects To
- **Ch 9**: tool defaults for RF and CL must be replaced with production values when benchmarking.
- **Ch 10**: shard and partition balance KPIs follow from the sharding scheme.
- **Ch 11**: compaction and repair are the operational cost of LSM trees and eventual consistency.

Further reading named in the source: Kleppmann, Designing Data-Intensive Applications (ch. 3, 5, 6, 9); Petrov, Database Internals (ch. 1, 2, 4, 6, 7, 11–14); Sadalage and Fowler, NoSQL Distilled (ch. 4, 5, 8–11); PhotonDB, The B-Tree, LSM-Tree, and the Bw-Tree in Between.
