# Cheatsheet: Database Performance at Scale

(ScyllaDB) and (Cassandra) mark one vendor's figures.

## Decision rules
| Symptom or situation | Action | Why | Ch |
|---|---|---|---|
| In-flight count exceeds the cap after timeouts | Count timed-out requests as running; server timeout shorter than client | Client timeout does not stop server work | 1, 5 |
| Throughput flat, latency rising | Lower concurrency until throughput would drop | Past saturation L = λW adds only latency | 2 |
| Cluster healthy, requests failing | Suspect the driver; inspect with Wireshark | Client routing or hashing bugs | 1 |
| Overloaded node still chosen by the driver | Restore default load-balancing policy | Stale load stats | 1 |
| Retries rise with overload errors | Back off exponentially or stop retrying | Retries feed the spiral | 5 |
| Permanent error, or unknown outcome on non-idempotent request | Do not retry | Wasted work or double application | 5 |
| Client P99 high, database P99 fine | Check network, client CPU, GC, softirq | Gap lies outside the database | 9, 10 |
| P99 read spikes, few cache hits, queued reads | Rework access pattern; check storage | Cold reads hit disk | 10 |
| One replica slow, others' background queues climbing | Throttle the app; else scale out | System runs at slowest node | 10 |
| Disk saturated at normal load | Look for backups or maintenance at peak | Maintenance is load | 1, 11 |
| Compaction backlog grows | Check sizing, strategy, throttling | Amplification and catch-up | 11 |
| Benchmark bad at full load | Restart at 10 percent and step up | Hides client faults | 9 |
| Several load generators | Merge histograms; else report max P99 | Averaged P99s are fictional | 9 |
| Session per request in a layer | Reuse connections | Sockets overwhelm both ends | 8 |
| Any admin operation | Ask impact, business relevance, control | Invest where all are yes | 11 |

## Choices
| Choice | First when | Second when | Ch |
|---|---|---|---|
| LSM vs B-tree | Write-heavy | Read-heavy, transactions | 2, 12 |
| Throughput vs latency benchmark | Finding the ceiling | Target rate and SLO known | 9 |
| Shedding vs backpressure | Interactive, unbounded clients | Batch, predictable clients | 5 |
| Kernel cache vs AIO/DIO, io_uring | Simple app, storage:RAM near 1:1 | Known access pattern, mixed foreground/background I/O | 3 |
| Hash vs range sharding | Most workloads | Range lookups dominate | 12 |
| Scale up vs out | Database uses big nodes | Node size maxed out | 8 |
| Multi-AZ vs multi-region | Continuity in one region | DR, remote users | 8 |
| Physical vs logical isolation | Constant single-digit-ms P99 | Some residual impact acceptable | 8 |
| Small frequent vs large rare backups | No quiet window | Predictable quiet window | 11 |

## Formulas and thresholds
- L = λW uses steady-state means at the same boundary. In the book's example, 500,000 req/s at a 2.5 ms mean implies 1,250 in flight. At 600,000 req/s, 6,120 in flight implies a mean of about 10 ms. (Ch 2)
- Client timeout about 2x server timeout; server strictly shorter. (Ch 1, Ch 5)
- Exponential backoff usually doubles. (Ch 5)
- Storage: compressed data x RF + growth + internal headroom; 50–75 percent utilization; 3TB x RF 3 = 9TB. (Ch 2, Ch 7)
- Losing 1 of 3 nodes or racks: 33 percent capacity; 1 of 6: 16 percent. (Ch 2, Ch 8)
- mmap page tables: 0.2 percent of mapped size; 100:1 storage:RAM = 20 percent of memory. (Ch 3)
- 100M unprepared statements at 50 μs parsing: over an hour of CPU. (Ch 5)
- Around 200KB payloads: single-digit ms unlikely. (Ch 2)
- Alert grading: 1 minute acceptable, 3 warning, 5 wrong. (Ch 10)
- (ScyllaDB) up to 100GB data per 1GB RAM; 8GB RAM per core; 10Gbps network. (Ch 7)
- (ScyllaDB) container penalty 69 / about 10 / 3 percent (naive / pinned / host network). (Ch 7)
- (ScyllaDB) OLTP P99 2ms alone, 11–12ms with unprioritized OLAP, 4–7ms prioritized. (Ch 8)
- (Cassandra) no clusters above 50 nodes with 16 vNodes. (Ch 8)
- Major compaction of 1TB: 36 minutes vs 37 hours 56 minutes (per-shard vs single thread). (Ch 11)

## Never
- Average percentiles, or compare latency at different throughputs.
- Retry permanent errors or unmarked non-idempotent requests.
- Set a client timeout shorter than the server timeout.
- Run loaders on database nodes, or judge a server database on a laptop.
- Benchmark minutes-long runs on tiny, warm datasets.
- Put a load balancer or external cache in front before fixing the database itself.
- Use network disks for single-digit-ms targets, or RAID-5 under replication.
- Overcommit CPU or run production near its limit.
- Run backups or heavy maintenance at peak.
- Read 100 percent CPU as saturation where background work yields to users.
