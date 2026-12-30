# Chapter 8: Topology Considerations
*Database Performance at Scale, pages 175–192*

## Core Idea
Pick a topology that survives failures without leaving the local datacenter: RF of at least 3 spread over as many racks or zones, local-DC consistency with client-side load balancing, scale up before scaling out, isolate workloads, and be suspicious of intermediaries (external caches, load balancers, abstraction layers), which add hops and failure modes. The chapter draws on ScyllaDB material and its examples are ScyllaDB/Cassandra-centred.

## Frameworks and Mechanisms

### Replication strategy
More replicas make writes slower (each write is duplicated) and reads potentially faster (more replicas can serve), add fault tolerance, and cut latency when replicas sit near users.
- **RF 1**: one copy; a lost node means a restore from backup.
- **RF 2**: two copies.
- **RF at least 3**: most systems use it; quorum reads and writes stay strongly consistent with one node down.
- Tune per region where supported (for example 3 replicas in a busy region, 2 in a quiet one).
- Cross-region replication (Bigtable recommends it against zone and region failure) is expensive; know the cost first. DynamoDB global tables: AWS manages replication, but transactions are not supported across regions.

### Rack configuration
Use as many racks as replicas (RF 3 means 3 racks). Losing a rack then costs about 33 percent of capacity, but a majority of replicas is still reachable. RF 3 on 2 racks: one rack loss can take 2 of the 3 natural endpoints of some data, which is a showstopper for strongly consistent reads and writes.

### Multi-region / multi-datacenter
- Unless the business requires otherwise, use consistency levels confined to the local datacenter, so the database selects only local replicas.
- Each client knows its local DC, prefers it for connections and requests, and has a fallback in case that DC goes down.
- Automatic cross-region failover in drivers often breaks application semantics, so the application developer must own the failure reaction.

### Multi-AZ vs multi-region
An AZ is like a self-contained rack (own power, top-of-rack switch, cooling) in the same region; inter-AZ latency is negligible (example: GCE us-east1-b/c/d in us-east1). Multi-zone covers business continuity against server, rack and zone failures; multi-region covers disaster recovery and also lowers latency for local users, at the price of cross-region replication fees. Inter-zone replication is billed too. Single zone = single point of failure; the trade-off is cost against availability.

### Scaling up vs scaling out
Aim for the most powerful nodes and the smallest cluster that meet HA and resilience goals, but only if the database can use big nodes. Many cannot: managed runtimes limited by heap size (Java), multithreaded code with locking and context-switch overhead, and no NUMA awareness give diminishing returns. Even then, max out vertical scaling before going horizontal. Cassandra's production guidelines advise against clusters larger than 50 nodes with the default 16 vNodes per instance (decreased availability).

Scaling out to the extreme causes **system sprawl**: more operational overhead, a larger footprint to manage and secure, and more network overhead from every node's constant replication and health checks. Most vendors claim linear scaling; the more conservative ones say "near to linear performance".

Advantages of large nodes:
- **Fewer noisy neighbors**: bigger instances share less; beyond a certain size you are the only tenant.
- **Fewer failures**: large and small nodes fail at about the same rate, so fewer nodes means a higher MTBF; a restore takes the same human effort whatever the node size. A thousand-node cluster likely sees failures daily.
- **Datacenter density**: fewer, larger boxes use less energy and cost less to operate.
- **Operational simplicity**: fewer alerts, less monitoring and rolling-upgrade work.

**The "big basket" objection** (more data on fewer nodes means more risk of outage and data loss) does not necessarily hold: modern databases shorten the time to add and replace nodes and use internal load balancing to limit the throughput and latency impact of restarts, which makes big nodes both safer and cheaper.

### Workload isolation
Sharing one cluster across workloads saves cost and suits workloads that use the same dataset, but contention lets one misbehaving workload drag everything down.
- **Physical isolation**: add a logically separate datacenter/region (it may be physically the same) that replicates the data; each workload queries only its own location. Cost: infrastructure doubles.
- **Logical isolation**: database features such as ScyllaDB workload prioritization (weights per workload, applied under contention). Without such a feature, run workloads in parallel but watch for contention.
- **Scheduled isolation**: run batch jobs (analytics reports) at off-peak times and experiment with their concurrency to protect the primary workload.

### Abstraction layers
Motives: portability (the layer team pays the migration cost instead), developer simplicity, easier scale-out (containers in Kubernetes), customer-facing APIs that can shed requests, limit concurrency per tenant and audit calls. Every request goes through the layer, so small inefficiencies snowball. Build it for performance and measure it with benchmarks and ongoing monitoring. Many open sockets are usually good for a distributed system, but an extremely high number overwhelms both the client (which tracks every socket) and the database.

### Load balancing
Do not put a dedicated load balancer in front of a database that balances itself: it can become a throughput bottleneck, its policy may be wrong, it adds a single point of failure (you now need HA for the LB), and TCP/HTTP balancers add a hop and latency per request. Exception: an API that is not topology-aware (DynamoDB-style single endpoint) pointed at a leaderless, node-aware cluster (ScyllaDB Alternator). One node then takes all requests and becomes a SPOF. Load balancing is critical there, but use **client-side load balancing** (send to all available nodes), not a load balancer. Load balancing is generally not needed, and when it is, server-side load balancers carry a severe performance penalty.

### External caches
Considered when the cluster misses its SLA; sometimes a necessary evil (real-time ad bidding, streaming media, after all else fails). Risks:
- **Adds latency**: an extra hop, and misses pay cache plus database. Other workloads that bypass the cached pattern still pay the hop.
- **Adds cost**: DRAM costs more per GB than SSD; better to give the database more RAM for its internal cache. Caching the whole dataset is prohibitive, and working sets can reach petabytes (SSD-friendly is cheaper).
- **Decreases availability**: no cache HA matches a replicated database. Example: 9 nodes, RF 3, so each node holds about 33 percent of the data and reads balance across replicas, which gives more room for the internal cache. When a cache fails or invalidates before a surge of cold requests, the database takes the full firehose. Partial failures also hurt consistency. Do not make latency SLAs depend on a cache.
- **Application complexity**: keep the cache in sync (repairs need sync or invalidation; then a long rewarm); retry and timeout policies must fit the cache and still work when it is gone; hard to test.
- **Ruins database caching**: reads stop at the external cache, the database cache goes cold, and misses then come from disk.
- **Security**: a new attack surface with different encryption, isolation and access control.
- **Ignores database knowledge**: databases choose what to cache (objects, indexes), use eviction policies (LRU), and are scan-resistant (they leave full-scan results out of the cache, while an external cache stores them like any other result). The database also keeps its cache in sync with disk automatically, so recent writes are fast to read.

## Key Concepts
- **Replication factor (RF)**: number of copies of each row in the cluster.
- **Natural endpoints**: the replicas that own a given token range.
- **Local-DC consistency**: a consistency level satisfied by replicas in the client's datacenter only.
- **Availability zone**: a self-contained failure domain within a region.
- **Workload prioritization**: ScyllaDB feature giving workloads weights to share resources under contention.
- **Client-side load balancing**: the client spreads requests across nodes itself.
- **Scan-resistant caching**: keeping large scans from evicting the working set.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| RF commonly used | An RF of at least three | 176 |
| Capacity lost with one of three racks down | roughly 33 percent of your infrastructure | 176 |
| Cassandra cluster size guideline | larger than 50 nodes | 179 |
| Cassandra default vNodes | 16 vNodes per instance | 179 |
| Failure frequency at scale | In a cluster of a thousand nodes, you'll likely see failures every day | 179 |
| OLTP P99 alone | at or below 2ms P99 latency | 181 |
| OLTP P99 once OLAP starts | shot up to 8ms | 181 |
| OLTP P99 plateau, no prioritization | around 11–12ms | 181 |
| OLTP latency with OLAP, no prioritization | approximately six times greater | 182 |
| OLAP latency (no prioritization) | 12–14ms | 182 |
| OLTP throughput, no prioritization | from around 60,000 OPS to half that—30,000 OPS | 182 |
| OLAP throughput, no prioritization | roughly 260,000 OPS | 182 |
| OLTP P99 with prioritization | between 4–7ms | 183 |
| OLAP P99 with prioritization | 25–65ms | 184 |
| OLTP throughput with prioritization | 54,000 to 58,000 OPS | 185 |
| OLTP throughput drop | 3–10 percent | 185 |
| OLAP throughput with prioritization | 215,000–250,000 OPS | 185 |
| OLAP throughput drop | 4–18 percent | 185 |
| Data per node, 9 nodes RF 3 | roughly 33 percent of your total dataset | 189 |

## Diagnostics and Procedures
**When the database seems slow behind its own cache**, check in order: cache misconfigured; not enough RAM for caching; working set and request pattern do not fit the cache; poor cache implementation. Fix these before adding an external cache.

**When an abstraction layer shows latency**: confirm database-side latency is within bounds first, then move to network and client (GC pauses, client compute, connection handling).

## Worked Example
**Workload prioritization (ScyllaDB, OLTP + OLAP on one cluster).** Alone, OLTP ran at or below 2ms P99. Without prioritization, when the OLAP job started OLTP P99 jumped to 8ms and plateaued around 11–12ms (about six times higher) until OLAP ended; OLTP throughput fell from about 60,000 to 30,000 OPS while OLAP held roughly 260,000 OPS. That breaks a typical SLA (OLAP latency was 12–14ms, but OLAP is not latency-sensitive). With prioritization under contention: OLTP P99 4–7ms (about half the unprioritized plateau), OLTP throughput 54,000–58,000 OPS (a 3–10 percent drop); OLAP 215,000–250,000 OPS (a 4–18 percent drop, so jobs take longer), with OLAP P99 at 25–65ms. OLTP latency is still somewhat affected. Conclusion: prioritization limits the damage but does not remove it; for ultra-constant single-digit-ms or lower P99, avoid contention altogether.

**Abstraction layer incidents.** (1) A Go abstraction layer showed latency spikes while database latency was in bounds; the cause was GC pauses on the clients, fixed by scaling out clients and giving them enough compute. (2) In a PostgreSQL-to-NoSQL migration, clients opened too many concurrent connections, overwhelming client and database: they opened a new database session for every request. Once the layer reused open sockets, application throughput rose significantly.

## Anti-patterns
- **RF below 3** where strong consistency or no data loss is needed.
- **Fewer racks than replicas**: one rack loss can break quorum.
- **Cross-DC consistency levels by default**: every request pays remote latency.
- **Blind automatic cross-region failover in the driver**: may break application semantics.
- **Many small nodes by default**: noisy neighbors, more failures, more operations work.
- **Dedicated load balancer in front of a self-balancing database**: an extra hop, a bottleneck and a SPOF.
- **A single-node endpoint for a node-aware cluster**: hotspot and SPOF.
- **External cache as the first fix**: extra latency, cost and failure modes, and a cold database cache.
- **New database session per request** in an abstraction layer.
- **Mixing OLTP and OLAP without isolation**.

## Key Takeaways
1. RF ≥ 3, one rack or AZ per replica; fine-tune RF per region.
2. Keep consistency local to the DC; clients prefer their local DC, and the application owns cross-region failover.
3. Multi-AZ for availability, multi-region for DR and user latency; budget for inter-zone and cross-region traffic.
4. Scale up until the database stops benefiting, then scale out.
5. Isolate workloads physically, logically (prioritization) or by schedule; measure the residual impact.
6. Prefer client-side load balancing to load balancers.
7. Before an external cache, give the database more RAM and fix its cache configuration.
8. Treat an abstraction layer as part of the hot path: pool connections, size clients, benchmark it.

## Connects To
- **Ch 5**: topology-aware drivers, local DC declaration, token awareness, retry and timeout policies.
- **Ch 7**: three-replica sizing, AZ placement costs, noisy neighbors.
- **Ch 9**: benchmarking the chosen topology against alternatives.
- **Appendix A**: introduction to replication.
