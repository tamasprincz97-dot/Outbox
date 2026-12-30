# Chapter 16: Partitioning
*Understanding Distributed Systems, 2nd ed., pages 173–179*

## Core Idea
Split data into partitions (shards) small enough for one node, which also spreads request load. Choose range partitioning when you need ordered scans and hash partitioning for even distribution, and plan for hotspots and rebalancing either way.

## Frameworks and Mechanisms

### Routing
A gateway service (a reverse proxy) routes each request to the node(s) owning the data. The key-to-partition-to-node mapping is usually held by a fault-tolerant coordination service such as etcd or Zookeeper.

### What partitioning costs
- A gateway is needed for routing.
- Roll-ups (a cross-partition "group by") must pull from many partitions and aggregate.
- Atomic updates across partitions need transactions, which limit scalability.
- A partition accessed far more than the others caps scalability.
- Adding or removing partitions at run time means moving data between nodes.
- Caches avoid most of this: they rarely need cross-partition atomic updates or aggregations, which is why caches partition so well.

Prerequisite for both schemes: a very large key space. A boolean key allows at most two partitions.

### Range partitioning
- Split by key range into lexicographically sorted partitions; store each sorted on disk so range scans are fast.
- **Boundary choice**: even splits work only for a roughly uniform key distribution; skewed keys (like dictionary words) give unbalanced partitions.
- **Hotspots from access patterns**: partitioning by date sends all of today's requests to one node. Fix with a random key prefix, at the cost of complexity.

### Rebalancing
Adding or removing nodes as data or load changes. It must disrupt serving as little as possible, so minimize data moved.
- **Static partitioning**: create many more partitions than nodes up front, assign several per node, move whole partitions to a new node. Cost: the partition count is fixed and hard to get right; too many add overhead and cut performance, too few limit scalability; some partitions can still become hot.
- **Dynamic partitioning**: start with one partition; split one in two when it grows past a size or becomes too hot, and move one half to a new node; merge adjacent small or cold partitions.

### Hash partitioning
- A hash function maps a key deterministically to a seemingly random number in a range (for example 0 to 2^64 − 1), spreading keys uniformly.
- Assign hash subsets to partitions, for example `hash(key) mod N`.
- Even entry counts do not remove hotspots from skewed access. A single very hot key requires more partitions, or splitting the key into sub-keys with a random prefix.
- **Modulo problem**: adding a partition reassigns most keys; shuffling is extremely expensive in network bandwidth. The ideal is to move only K/N keys (K keys, N partitions).
- **Consistent hashing**: hash both partition ids and keys onto a circle; each key belongs to the next partition clockwise. A new partition takes over only the keys that now map to it; other assignments are unchanged.
- **Main cost versus range**: global sort order is lost, so ordered full scans are inefficient. Data inside a partition can still be sorted by a secondary key.

## Key Concepts
- **Partition / shard**: subset of the data assigned to one node.
- **Hotspot**: a partition receiving disproportionate load.
- **Rebalancing**: moving partitions as nodes are added or removed.
- **Shuffling**: moving keys between partitions after the assignment changes.
- **Consistent hashing**: ring-based assignment that moves about K/N keys per change.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Modulo assignment | hash(key) mod N | 176 |
| Partitions possible with a boolean key | at most two | 174 |
| Keys moved per added partition, ideal | K/N (K keys, N partitions) | 177 |
| Example hash range (0 to 2^64 − 1; superscript lost in extraction) | 0 and 264 −1 | 176 |

## Worked Example
Consistent hashing: partitions P1 to P3 and keys sit on a circle. P4 is added; only the key "for", which now falls just before P4 clockwise, moves to P4. Every other key stays where it was. With `mod N`, most keys would have moved.

## Anti-patterns
- **Partitioning by date or another monotonic key**: all current traffic hits one node.
- **Modulo hashing with a changing partition count**: reshuffles almost everything.
- **Low-cardinality partition key**: caps the number of partitions.
- **Cross-partition transactions and aggregations as a routine path**: the partitioned system stops scaling.

## Key Takeaways
1. Pick range partitioning for ordered scans, hash partitioning for uniform spread; you cannot have global order with hashing.
2. Use consistent hashing whenever membership changes, so a change moves about K/N keys.
3. Treat a hot single key separately: split it into sub-keys with a random prefix.
4. Choose static partitioning only if you can size the partition count up front; otherwise split and merge dynamically.
5. Keep the routing map in a coordination service, and keep cross-partition operations off the hot path.

## Connects To
- **Ch 15**: CDN clusters partition content.
- **Ch 17**: Azure Storage range-partitions its index and splits hot partitions.
- **Ch 19**: partitioning a relational database, NoSQL partition and sort keys.
- **Ch 20**: consistent hashing limits reshuffling when an external cache scales.
- **Ch 23**: partitioned channels inherit all these caveats.
