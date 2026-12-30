# Chapter 2: Your Project, Through the Lens of Database Performance
*Database Performance at Scale, pages 37–62*

## Core Idea
What you can achieve is set by the workload (read/write/delete mix, item size and type, dataset size, concurrency, spikes) and by business requirements (transactions, consistency, geography, availability). Agree on peak throughput per operation type and on a P99 latency with a defined measurement point, then pick and size the database to fit.

## Frameworks and Mechanisms

**Read/write ratio drives the engine choice.** Profile the workload first (observability; if your current database cannot profile it, try a compatible one that can).
- *Write-heavy*: prefer immutable-file / LSM-tree databases (Cassandra, ScyllaDB). Writes are sequential and immediate, with no read-or-update of existing values as in B-trees. Costs: more storage for files accumulated until compaction (mitigate by compaction strategy choice), and read amplification (more files to search per read). A write-optimized database with its own cache (not the OS page cache) can bring read latency close to read-optimized databases. Needs very fast storage (NVMe) at high peak throughput. Price it at scale: under some vendors' models writes cost around five times more than reads.
- *Read-heavy*: B-tree databases (e.g., DynamoDB) are read-optimized, but their read advantage is smaller than LSM's write advantage. Gains come from data modeling, read consistency choice, database placement near the app, and access-pattern analysis. Questions: does the data tolerate stale reads? hot or cold? needs aggregations/JOINs or queries on non-key fields? key cardinality? Dynamic querying on non-key columns leads to full scans or too many indexes. Hot data: high-memory servers. Cold data: balance storage speed and memory; databases often reserve memory for index caching.
- *Mixed*: two competing workloads; how a database handles them is the real differentiator. Test several read/write ratios. A 60/40 read/write team can still pick a write-optimized database, possibly giving reads extra resource "shares".
- *Delete-heavy* (database as durable queue): avoid tombstone-based immutable-file databases (Cassandra and compatibles). Tombstones use cache and disk, and reads must scan past them, degrading read latency over time. Occasional deletes are fine. If you must, combine data modeling, avoid reads scanning deleted data, and tune compaction so tombstones are evicted promptly (Tencent Games used Time Window Compaction Strategy for a time-series distributed queue). Cassandra/ScyllaDB-specific.

**Hot/cold mixing tactics.** Read without polluting the cache for large scans next to real-time traffic; tiered storage for hot/cold separation; workload prioritization, or full logical isolation.

**Unneeded reads.** Read-before-write to avoid update races is often removable; eliminating it cuts write latency and total response time (ScyllaDB field observation).

**Competing workloads (OLTP vs OLAP).** With one workload more latency-sensitive than the other, the ideal is for the database to dedicate more resources to the latency-sensitive one (typically user-facing OLTP vs throughput-focused batch OLAP); or you can prioritize analytics, depending on what matters most. Real-time: low latency, low timeouts, load shedding as overload response, many dedicated resources. Batch/analytics: throughput-oriented, large timeouts for always-full queues, throttling under load, few dedicated resources, uses idle capacity. Isolation options: physical, logical, scheduled.

**Item size.** Average payload decides CPU-bound vs storage-bound. Large payloads: more pages per item, more I/O, more network, more cache flushing in write-optimized databases (memtable fills faster, more flushes). Many small items: per-item CPU overhead and more memory fragmentation. Very large payloads cap latency at the network regardless of cache. Do not store large blobs: put the blob in object storage (S3, GCS, Azure Blob) or a CDN, keep a content hash or identifier in the database as a metadata lookup. Hash/compress large objects in in-memory stores like Redis.

**Item type.** Text compresses well; random blobs do not. Choose the minimum data type (a year is not a bigint). Collections (sets, lists, maps) are for small amounts of data; hundreds of thousands of entries cause severe deserialization overhead and can make data unreadable. Most data-modeling problems seen involve collection misuse. UDTs (Cassandra) reduce deserialization by packing columns into one, but misuse has the same impact as collections. Hard-to-transform JSON may fit a document database better.

**Dataset sizing.** Raw (compressed) size x replication factor, plus free space and growth; never near 100 percent disk utilization. Some vendors bill on uncompressed size; load a sample to measure compression ratio. Serverless suits unpredictable size, but price can rise sharply with dataset size and IOPS.

**Throughput target.** Get stakeholder agreement on peak read ops/s and peak write ops/s per workload; "high throughput" is not an answer. Keep reads and writes separate (different paths and internals). Plan for peaks, not averages; boost capacity is for atypical bursts. Average throughput is mainly for Little's Law. Past results with one use case do not predict another, even on identical infrastructure. Concurrency is a count of simultaneous requests, throughput a rate. No system supports unlimited concurrency. Scaling does not help a hot partition; throttle hot keys.

**Latency target.** Use a tail percentile such as P99 for an SLO and retain mean latency for the concurrency calculation. On a sample multi-node dashboard, P99 was often double the average for reads and higher for writes. A capped histogram range can hide timeouts and retries. Distinguish database receive-to-response latency from client send-to-receive latency, and measure both when investigating the gap.

**Concurrency via Little's Law.** At steady state, `L = λW`. Use mean concurrency (including queueing inside the chosen boundary), sustained throughput, and mean latency for that same boundary. Treat the estimate as a candidate cap, then measure the relevant tail percentile under representative load. At saturation, extra concurrency adds queueing while throughput stays flat.

**Demand fluctuations.** Predictable events: scale up ahead. Daily sharp peaks (food delivery): provision for peak, because scaling per spike is too slow. Unpredictable spikes: control client-side concurrency (not possible under strict end-to-end latency), or scale out incrementally while watching monitoring, knowing streaming data and rebalancing take time. Autoscaling enables pre-provisioned capacity, is not instantaneous, and may bill for reserved capacity. It fits when load changes have high amplitude, rate of change is in hours, and the peak is narrow relative to the baseline.

**ACID transactions.** Severe performance hit, even in distributed ACID databases. Watch master/coordinator nodes; keep transactions to the fewest resources (single row touches a set of replicas; multi-key can span the cluster). Alternatives: remodel to need less ACID (a team moved from Postgres to NoSQL after analyzing what truly needed ACID), or Cassandra-style lightweight transactions (atomic compare-and-set via consensus, no locks), which cannot handle complex flows such as inventory update after payment and still cost performance. DynamoDB transactions need extra capacity.

**Consistency.** Strong vs eventual is a risk decision. Examples: pay for consistent writes at a weekly catalog update, then serve relaxed reads; ingest fast and pay later (playback position); moderate consistency for live chat. Tunable consistency per query helps but can hurt: a QUORUM read across regions pays inter-region RTT; ALL-replica consistency makes one node failure take the app down. Confine queries to a region where possible.

**Geography and HA.** Distance adds latency. DR multi-region roughly doubles infrastructure; idle DR regions can host isolated, less critical workloads (e.g., OLAP). Check that remaining regions can carry the load after a region outage; replicate the whole stack, not just the database; geo-replication needs good links, or a slow link throttles local writes. Replication and consistency cost performance; buy only what the business needs. More nodes shrink the blast radius but raise failure likelihood.

**Connected technologies.** The system is only as fast as its slowest link (event streaming, Spark). Monitor end to end; benchmark replacements. Serverless offerings may lack CDC connectors or drivers.

## Key Concepts
- **Read amplification**: extra disk reads per read request because of many files to search.
- **Tombstone**: a delete marker in immutable-file databases that consumes cache and disk until evicted.
- **Hot partition**: access imbalance concentrating traffic on a set of replicas.
- **Database vs client-side latency**: server processing time vs end-to-end time including network and client.
- **Lightweight transaction**: conditional compare-and-set via consensus without locking (Cassandra and compatibles).
- **Tunable consistency**: consistency level chosen per query (e.g., QUORUM).
- **Autoscaling**: a robot enabling pre-provisioned capacity based on table settings.
- **Tiered storage**: placing data by performance and cost requirements.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Write vs read cost (some vendors) | around five times more than reads | 39 |
| Read/write mix still on write-optimized DB | 60 percent reads and 40 percent | 42 |
| Same 100K OPS, different payloads | average payload size of 90KB | 45 |
| Default page cache page size | 4KB | 45 |
| Payload where single-digit ms is unlikely | 200KB | 45 |
| DynamoDB max item size | 400KB | 46 |
| Sizing: 3TB x RF 3 | 9TB | 48 |
| Recommended start | six nodes | 48 |
| Utilization at 1.5TB per node | 50 percent | 48 |
| Alternative utilization | 75 percent | 48 |
| Concurrency vs throughput example | 150K requests | 50 |
| High percentile | P9999 | 51 |
| P99 vs average (reads, sample dashboard) | double the average for reads | 51 |
| Monitoring cap that hides outliers | 1000ms | 52 |
| Client vs database latency gap | ten times higher | 53 |
| Requirement mismatch example | 15ms | 53 |
| Little's Law example | 500,000 requests per second at 2.5ms | 53 |
| Resulting concurrency | 1,250 in-flight requests | 53 |
| Saturation limit (reads) | 600,000 requests per second | 53 |
| Latency at 6,120 in flight | 6120/600,000 = 10ms | 54 |
| Autoscaling ramp 0 to 40k rps | upwards of 2.5 hours | 56 |
| MongoDB sharded multi-document transactions | 4.2 | 57 |
| Cross-region QUORUM example RTT | 50ms | 59 |
| Capacity lost, 1 of 3 nodes | 33 percent | 61 |
| Capacity lost, 1 of 6 nodes | 16 percent | 61 |

## Diagnostics and Procedures
- Cold vs hot reads: compare cache misses to hits in monitoring. Misses above hits means disk-bound reads: memory underprovisioned or access pattern reads cold data; consider more nodes or faster storage.
- Measure compression ratio by loading a small fraction of the dataset before migrating.
- Size storage: compressed data x RF, then target about 50–75 percent utilization including growth.
- Little's Law: steady-state mean concurrency equals sustained throughput times mean time at the same boundary.
- Check monitoring histogram ranges cover timeouts and retries.
- Rigorously test top database candidates under realistic spikes, including cost through peaks.

## Worked Example
Target 500,000 req/s at 2.5ms average: L = 500,000 x 0.0025 = 1,250 in flight. The database saturates around 600,000 req/s for reads. Push concurrency to 6,120: throughput stays at 600,000, so W = 6,120 / 600,000 = 10ms. Conclusion: past saturation, added concurrency buys only latency; lower it until throughput would start to fall.

## Anti-patterns
- **Optimizing for average throughput or latency**: fails at peaks and hides outliers.
- **Lumping reads and writes into one throughput number**: different paths, different bottlenecks.
- **Database as a delete-heavy queue on a tombstone store**: read latency degrades over time.
- **Huge collections or UDTs**: severe deserialization cost, data may become unreadable.
- **Gigabyte blobs under one key**: use object storage plus a metadata row.
- **Provisioning storage equal to dataset size**: ignores replication, growth and free space.
- **Expecting autoscaling to absorb sudden spikes**: takes hours.
- **Highest consistency everywhere**: one node failure can take the app down; cross-region QUORUM pays RTT.
- **Geo-replicating only the database**: the application tier fails anyway.

## Key Takeaways
1. Get written agreement on peak read and write ops/s per workload and a P99 with a defined measurement point (database or client).
2. Match engine to the mix: LSM for write-heavy, beware tombstones for delete-heavy.
3. Estimate concurrency with Little's Law using the mean. Enforce a candidate cap upstream and verify throughput, tail latency, and timeouts under load.
4. Size disks from compressed data x RF with room for growth, at 50–75 percent utilization.
5. Keep transactions narrow and buy only the consistency and replication the business needs.
6. Provision for peak when spikes are sharp or frequent.

## Connects To
- **Ch 1**: Little's Law, spikes and maintenance-induced load first appear there.
- **Ch 3**: caching, I/O scheduling and disk behavior explain read amplification and cold-read costs.
- **Ch 4**: B-tree internals behind read-optimized storage.
