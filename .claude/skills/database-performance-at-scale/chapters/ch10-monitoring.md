# Chapter 10: Monitoring
*Database Performance at Scale, pages 218–237*

## Core Idea
Monitor continuously, not only in emergencies, so that you know the healthy baseline; alert on a few KPIs you will act on immediately, and drill down from datacenter to node to CPU/shard only once you have suspects.

## Frameworks and Mechanisms

### Proactive monitoring
- A known baseline turns symptoms into hypotheses: if request concurrency spikes but the system always applies a concurrency limiter, look at background operations, or at an application scale-out that broke client-side assumptions.
- Trends predict peaks: a streaming company that saw 25M active users at 250M subscribers can project this year's event at nearly twice the subscribers. Understand the previous peak to prepare for the next ("Black Friday" surges).
- Watch disk utilization continuously: by the time you notice you are out of space it may be too late.
- Steady growth in data volume or IOPS is the trigger to benchmark for next year's scale and to forecast cost.
- **DBaaS**: still monitor. Require the vendor to say which KPIs map to your concerns, what triggers them to review, act and notify you, and how much effort they put into guaranteeing those KPIs.

### Alert discipline: less is more
Pick a small set of KPIs per area (cluster, infrastructure, application) that matter to the business, put them on a dashboard, alert only at levels that warrant an immediate response. One alert you act on beats 30 you ignore; ignored alerts are noise that desensitizes the team. The remaining KPIs are for baseline optimization, scaling and diagnosis.

### Healthy cluster target (wide-column example, ScyllaDB/Cassandra)
All nodes up; no KPI alerts; clients drive traffic to all nodes and shards evenly; connections balanced; per-shard traffic roughly equal; queries spread across shards; no hot partition (e.g. 50 percent of reads to one partition); no oversized partitions (e.g. average 0.5 MB with a few of 10 GB); cache hit rate follows its expected distribution; disk has room for growth and background work such as compaction.

### Database cluster KPIs
- **Node availability**: liveness; fewer nodes means fewer resources and higher latency. Available does not mean healthy.
- **Average read/write latency**: per operation type; hides the tail.
- **P99 read/write latency**: what performance-sensitive cases keep in range (sometimes P999).
- **Requests per second**: a sudden drop can mean network failure, misbehaving clients, or a big workload simply finishing.
- **Timeouts**: not bad per se, but rates spike when the cluster malfunctions; handle them on the application side and keep them rare.
- **Caching**: size and especially the fraction read from cache vs disk; latency spikes correlate with reads hitting disk.
- **Connections**: count and balance across the cluster; imbalance points to a malfunctioning or overloaded node.
- **GC pauses** (for GC-based databases): time the database cannot work; long pauses hurt latency and throughput.

### Drill-down order
1. Datacenter level (multi-region): is the problem confined to one region?
2. Node level: is one replica misbehaving, receiving more requests, imbalanced, slower?
3. CPU/shard level (shard-per-core databases only): only once you have suspects, otherwise it is too many data points to read.

### Industry patterns
- **AdTech**: sub-millisecond; monitor P99, P999, even P9999 with aggressive custom thresholds.
- **Streaming media**: many media types, tenants and regions; within a region data balance is critical because one bottlenecked shard has widespread impact.
- **Blockchain**: storage growth and disk I/O performance.

### Application (client-side) KPIs
- **Latency**: client P99 is normally slightly above database P99 due to network round trips; a high client P99 alone does not identify the culprit. Determine whether the application is erratic or just bottlenecked (then scale it out).
- **CPU consumption**: causes include an overwhelmed client that cannot keep pace, inappropriate request balancing, a noisy neighbor stealing CPU. If you suspect inefficient code, collect tracepoints or use heat-map profiling such as perf; otherwise scale out the application or move it to another host.
- **Network IRQs**: high softirq consumption caps the request rate; check with `top`/`htop`; mitigate with CPU pinning or by spreading the application over more hosts.
- **Readiness/liveness**: frequent restarts indicate bad logic, a memory leak or similar; check application/Kubernetes logs.
- **GC pauses**: CPU spikes (cannot keep up with incoming rate) or latency spikes; try spreading over more independent clients.

### Infrastructure/hardware KPIs
- **Disk space utilization**: top priority; a full disk forces request shedding, and the database may shut itself down to avoid data loss.
- **Disk bandwidth utilization**: falling behind means higher latency or failure to serve within acceptable time.
- **CPU utilization**: 100 percent busy does not mean saturated. Databases such as ScyllaDB prioritize user work over compaction and repair and are expected to show 100 percent most of the time.
- **Memory utilization**: no swapping; OOM can crash or kill the database; the database should be the only memory-hungry process on the host.
- **Network availability**: failures can cause split brain or unreachable nodes; bandwidth limits add latency.

### Custom alerts
1. Define what you want to monitor, then build it from existing metrics or combinations.
2. Choose check frequency and graded thresholds, e.g. over expected peak for one minute acceptable, three minutes warning, five minutes definitely wrong.
3. Route each alert level to its own tagged channels; a production-down alert must not land silently in a random Slack channel at night.

### Monitoring options
| Option | For | Against |
|---|---|---|
| Vendor's monitoring stack | Built around the metrics that matter for troubleshooting; the vendor will ask for it when you escalate | Limited customization |
| Own dashboards (Grafana, Grafana Loki) | Any chart or monitor you need | Keep the vendor foundation running alongside |
| Third-party database monitoring tool | Familiar, already integrated | Manual dashboards; no vendor support; dashboards go stale when the vendor adds or redefines metrics |
| Full-stack APM | Global view across services; usually serverless, push from a client | Subscription, constant internet access, per-device charges, less customization; plugin quality varies |

Always deploy the vendor's stack, even if you prefer another tool. Observability agents installed on database nodes can harm performance; in one case an agent hung the database process and caused an outage. Check compatibility with the vendor before installing anything that interacts with the database process.

## Key Concepts
- **Foreground queue**: requests received by a node but not yet acknowledged to the client because the database is busy.
- **Background queue**: requests already acknowledged to the client but still needing work (typically replication delay).
- **Hot partition**: one partition receiving a disproportionate share of requests.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Last year's peak active users | 25M active users | 219 |
| Subscribers at that time | 250M subscribers | 219 |
| Ignored alerts vs one actionable | 30 | 220 |
| Hot partition example share of reads | 50 percent of read requests | 221 |
| Typical vs outlier partition size | 10GB | 221 |
| AdTech percentiles monitored | P99, P999, and even P9999 | 224 |
| CPU busy that is expected in ScyllaDB | 100 percent | 227 |
| Disappointing P99 read, usual | 40ms | 230 |
| Disappointing P99 read, spike | above 100ms | 230 |
| Alert grading | one minute | 228 |
| Alert grading | three minutes | 228 |
| Alert grading | five minutes | 228 |

## Diagnostics and Procedures

**One replica lags in acknowledging requests** (one replica much slower than the others to acknowledge; the incoming rate is constant and unthrottled, so the other replicas will suffer too after a while):
1. Look at foreground and background write queues per shard. High foreground and background queues both correlate with high latency; background queues usually mean replication delay.
2. Foreground writes show the true problem: the application sends more requests than the database can handle. A task in a distributed system runs at the speed of its slowest node, so the whole system throttles down to that node.
3. Background queues on the other nodes climb right after the one node is overwhelmed, because it takes longer to acknowledge what they send it.
4. Fix: throttle requests in the application; if not possible, scale out the cluster.

**Disappointing P99 read latencies** (P99 read 40ms most of the time, spiking above 100ms):
1. Reads with misses: reads miss the cache and go to disk, which is an order of magnitude slower than memory.
2. Cache hits: almost none, so the workload likely relies heavily on cold (uncached) data.
3. Active SSTable reads: many active read requests on disk.
4. Queued reads: some queuing, meaning storage cannot keep up with the request rate; requests wait longer and latency rises.
5. Fix: review queries and access patterns to use the cache better. Use query analysis: distribution of inserts, reads, deletes, updates; connections per node or shard; rows read. Check best practices (CQL: prepared statements, token-aware queries, paged queries).
6. Watch for queries that need nodes in other datacenters to participate before succeeding; cross-datacenter traffic costs more latency and money. Track queries traversing to remote regions.

## Anti-patterns
- **Monitoring only after something breaks**: no baseline to compare against.
- **Many alerts nobody acts on**: desensitizes the team to critical ones.
- **Starting an investigation at the per-CPU view**: unintelligible without suspects.
- **Reading 100 percent CPU as saturation** in a database that schedules background work under user work.
- **Assuming a DBaaS needs no monitoring**.
- **Dropping the vendor's monitoring stack** for a preferred tool.
- **Installing agents on database nodes without vendor approval**.

## Key Takeaways
1. Build the healthy baseline in calm periods; use it to rule causes in or out quickly.
2. Alert only on what demands immediate action, with graded thresholds and routed channels.
3. Drill down datacenter, then node, then shard.
4. Always compare client-side and database-side latency; the gap is network or client.
5. Treat disk space as a first-class alert.
6. For tail read latency, check cache hit vs disk reads and queued reads before tuning anything else.

## Connects To
- **Ch 9**: monitoring is required to interpret benchmarks and to catch client-side or network bottlenecks.
- **Ch 11**: background operations (compaction, repair, backups) are frequent causes of the latency patterns monitored here.
- **Ch 12**: sharding and replication explain hot partitions, shard imbalance and background queues.
