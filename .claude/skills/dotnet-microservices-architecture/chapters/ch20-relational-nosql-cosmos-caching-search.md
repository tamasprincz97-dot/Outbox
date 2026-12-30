# Chapter 20: [Cloud Native] Data Stores — Relational vs NoSQL, Azure DBaaS, Cosmos DB Consistency, NewSQL, Caching, Elasticsearch

*Source: Architecting Cloud Native .NET Applications for Azure, ch. 5 (second half). Depth: reference.*

## Core Idea
Pick each service's store by workload — relational for structured data with integrity and complex queries, NoSQL for high-volume, low-latency, partitioned, globally distributed data — consume it as a managed DBaaS, tune consistency explicitly (Cosmos DB's five levels), and add a distributed cache (Azure Cache for Redis) and search (Elasticsearch) as backing services.

## Frameworks Introduced
- **NoSQL models**: document (JSON hierarchies), key-value, wide-column, graph.
- **Relational vs NoSQL decision** (book's table, condensed): choose NoSQL for millions of TPS with ms latency, dynamic data, denormalized relationships, simple retrieval without joins, geo-replication with fine control, commodity scale-out; choose relational for thousands of TPS, highly structured data needing referential integrity, joins and complex queries/reports, centralized data, large high-end hardware.
- **DBaaS** (managed, HA across zones/regions, elastic): Azure SQL Database (single, elastic pool, managed instance, serverless tier with auto-pause), Azure Database for MySQL / MariaDB / PostgreSQL (incl. Hyperscale/Citus for horizontal scale-out).
- **Azure Cosmos DB**: turnkey global distribution, multi-region writes (active/active), automatic indexing, multi-model APIs (NoSQL/SQL, MongoDB, Cassandra, Gremlin, Table), partitioning by **partition key** into logical partitions spread over physical partitions automatically. Table API is the evolution of Azure Table Storage.
- **Cosmos DB five consistency levels** (strongest → weakest): **Strong** (linearizable reads), **Bounded staleness** (lag bounded by versions/time), **Session** (read-your-own-writes within a session; default), **Consistent prefix** (no out-of-order reads), **Eventual** (no ordering guarantee). Trade latency/availability/throughput for consistency per account or request.
- **NewSQL** (CNCF projects): CockroachDB, YugabyteDB, Vitess, TiDB — relational + ACID with horizontal scale; peer nodes behind Kubernetes Services; survive node loss.
- **Data migration**: Azure Database Migration Service for near-zero-downtime moves.
- **Caching**: distributed cache shared by services; **cache-aside** (read cache → miss → load from DB → write cache); partition large caches; cache immutable/slow-changing or costly-to-compute data. **Azure Cache for Redis**: managed Redis, rich data structures, Premium tier with clustering, persistence, geo-replication; uses beyond caching (session state, pub/sub, distributed locks, leaderboards).
- **Elasticsearch**: Lucene-based full-text search server (inverted index), Elastic Stack; complements primary stores for search UX.

## Key Concepts
- **Partition key**: value routing an item to a logical partition; drives scale and transaction scope (Cosmos transactions are per logical partition).
- **Polyglot persistence**: different stores per service.
- **Cache-aside**: application-managed population of the cache.
- **PACELC**: even without partitions, trade latency vs consistency.

## Mental Models
- Use **"availability and scale beat joins"** for high-volume services, then recover consistency with sagas, CQRS, and messaging.
- Think of **Cosmos consistency level as a per-feature dial**, not a global truth.
- Treat **caches as disposable**: any cached value must be rebuildable from the system of record.

## Anti-patterns
- **Self-hosting databases on VMs** when a DBaaS exists.
- **Choosing a hot partition key** (low cardinality, skewed traffic).
- **Assuming multi-document ACID in NoSQL** outside one partition.
- **Caching volatile data without invalidation strategy**.

## Reference Tables

| Cosmos DB level | Guarantee | Typical use |
|---|---|---|
| Strong | latest committed write | financial balances (single region) |
| Bounded staleness | at most K versions / T time behind | global apps needing near-strong |
| Session (default) | read-your-writes per session | user-centric apps |
| Consistent prefix | no out-of-order | feeds, timelines |
| Eventual | none | counters, likes, non-critical reads |

| Store (Azure) | Fits |
|---|---|
| Azure SQL Database | structured, transactional, relational services (Ordering, Catalog) |
| Azure Database for PostgreSQL | open-source relational; Hyperscale for scale-out |
| Cosmos DB | global, low-latency, document/graph/column, materialized views |
| Azure Cache for Redis | baskets, sessions, read models, cache-aside |
| Elasticsearch | full-text search, log analytics |

## Key Takeaways
1. Choose relational or NoSQL per service workload; mixing is normal.
2. Consume managed DBaaS; let the platform handle HA and patching.
3. Choose Cosmos DB consistency deliberately; Session is a sensible default.
4. Design partition keys for even distribution and transactional locality.
5. Use cache-aside with Azure Cache for Redis; add Elasticsearch for search.

## Connects To
- **ch12**: EF Core and NoSQL persistence in services.
- **ch19**: sagas/CQRS that compensate for NoSQL's limited transactions.
- **ch22**: Elastic Stack for logging.
