# Chapter 19: Data storage
*Understanding Distributed Systems, 2nd ed., pages 199–207*

## Core Idea
Replication scales reads and availability of a relational database but not writes or data size; partitioning fixes both but is painful to bolt onto a relational database. NoSQL stores partition natively by giving up joins, rich transactions and strong consistency, and they only work if you model data from the access patterns up front.

## Frameworks and Mechanisms

### Leader-follower replication
- Clients write only to the leader, which persists to its write-ahead log. Followers stream log entries and commit them locally. Entries carry sequence numbers, so a follower reconnects and resumes from the last number it processed.
- Read-only followers behind a load balancer raise read capacity and availability (unhealthy replicas leave the pool; a replica can replace a failed leader). A dedicated follower can isolate expensive workloads such as periodic analytics.
- **Fully asynchronous**: the leader acknowledges before followers confirm. Lowest latency, not fault tolerant: a leader crash after acknowledging and before broadcasting loses the write.
- **Fully synchronous**: the leader waits for all followers. One slow replica slows every request; any unreachable replica makes the store unavailable; gets worse with more followers. Not scalable.
- **Mixed (practical)**: in PostgreSQL individual followers can be configured synchronous, asynchronous is the default. Keep one synchronous follower as an up-to-date backup and fail over to it without data loss.
- **Failover steps**: detect leader failure; promote the synchronous follower and repoint the other replicas to it; route clients to the new leader. Managed services (AWS RDS, Azure SQL Database) provide read replicas and automated failover.
- **Limits**: scales reads only, and the whole database must fit one machine. Moving tables to other nodes only delays the problem.

### Partitioning a relational database
Scales reads and writes, but relational databases rarely support it, and doing it in the application means: choosing a partitioning scheme and rebalancing hot or big partitions; splitting cross-partition queries into sub-queries and merging results (aggregations, joins); a distributed transaction protocol such as 2PC for atomic cross-partition updates; and combining all of that with replication. Root cause: relational databases assume one big machine, so ACID transactions and joins are hard to scale. They normalized data when disk was expensive; now storage is cheap and CPU is not. Normalization also protects integrity: duplicated data must be updated everywhere.

### NoSQL
- Origin: Bigtable and Dynamo papers, then HBase and Cassandra. The name is now misleading; many support SQL dialects.
- Relaxed consistency (eventual, causal) for availability, versus strict serializability in relational databases.
- No joins; unnormalized key-value pairs or documents. **Key-value store**: opaque bytes to opaque bytes. **Document store**: key to a possibly hierarchical, schema-less document that is interpreted and indexed, so it can be queried by internal structure.
- Native partitioning, limited transactions (Azure Cosmos DB: transactions scoped to a single partition). Unnormalized data needs fewer transactions and joins.
- Using NoSQL as a relational database gives the worst of both. Used correctly it covers many relational use cases and scales from day 1.

### DynamoDB as a modeling example
- Table of items; each item has a primary key: a **partition key** alone, or partition key plus **sort key**. The partition key distributes data across nodes; the sort key orders items within a partition for range queries.
- Three replicas per partition, kept in sync by state machine replication. Writes go to the leader and are acknowledged when two out of three replicas have the write. Reads: eventually consistent (any replica) or strongly consistent (leader). Its architecture differs from the Dynamo paper.
- API: CRUD on single items; query items sharing a partition key (optionally with sort key conditions); full table scan. No joins by design, and do not reimplement joins in the application; model data so they are not needed.
- **Secondary indexes**: local (alternate sort key, same table) and global (different partition and sort keys; updates asynchronous and eventually consistent).

### NewSQL
Combines NoSQL scale with ACID. Prefers consistency over availability under partitions, arguing the availability loss from strong consistency is hardly noticeable for many applications and 100% availability is impossible anyway. Examples: CockroachDB, Spanner.

## Key Concepts
- **Partition key / sort key**: distribution key and intra-partition order key.
- **Single-table design**: several entity types in one table sharing a partition key.
- **Local / global secondary index**: alternate sort key versus alternate partition and sort key (eventually consistent).
- **Synchronous follower**: a replica that must acknowledge before the leader replies; a lossless failover target.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| DynamoDB replicas per partition | three replicas | 204 |
| DynamoDB write acknowledgment | two out of three replicas | 204 |

## Worked Example
Access pattern: list a customer's orders sorted by date, with the customer's full name. Use customer ID (e.g., `jonsnow`) as partition key and order creation date (`2021-07-13`) as sort key for order items (OrderID 1452, Status Shipped). Store the customer item in the same table with partition key and sort key both `jonsnow` (FullName, Address). One query on the partition key returns the customer and all orders: no join. The relational equivalent needs two tables and a join at query time, which is slower and harder to scale.

## Anti-patterns
- **Fully synchronous replication to all followers**: one slow or down replica stalls or blocks writes.
- **Fully asynchronous replication with no synchronous standby**: acknowledged writes lost on leader crash.
- **Application-level partitioning of a relational database**: routing, cross-partition queries, 2PC and replication all on you.
- **Treating NoSQL as schema-free flexibility**: NoSQL is coupled to access patterns and less flexible than relational.
- **Implementing joins in the application over NoSQL**: remodel instead.

## Key Takeaways
1. Add read replicas for read load and workload isolation; keep one synchronous follower for lossless failover.
2. When writes or size outgrow one machine, partition, and prefer a store that partitions natively.
3. With NoSQL, list the access patterns first, then choose partition and sort keys to serve each without joins.
4. Remember global secondary indexes are eventually consistent.
5. If you need ACID at scale, consider NewSQL's consistency-first trade.

## Connects To
- **Ch 16**: partitioning schemes and rebalancing.
- **Ch 18**: replicas behind a load balancer.
- **Ch 20**: caching in front of the data store.
- **Ch 11 (section 11.3)**: the Dynamo paper; **Ch 12 (section 12.4)**: Spanner.
