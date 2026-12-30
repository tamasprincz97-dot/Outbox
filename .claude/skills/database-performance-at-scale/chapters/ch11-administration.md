# Chapter 11: Administration
*Database Performance at Scale, pages 238–249*

## Core Idea
No admin operation has zero impact: each consumes resources your workload would otherwise use, and the database does not know your business calendar, so you must decide which operations to control, when to run them and how hard.

## Frameworks and Mechanisms

### Three-question rule of thumb (Figure 11-1)
1. What is the impact on your specific workload at current or projected scale?
2. How much does that impact matter to the business?
3. To what extent can you control it?
- No discernible impact: questions 2 and 3 do not matter.
- Significant, business-critical, but uncontrollable: accept it or consider another database.
- Impactful, business-critical and controllable: focus here.

**PostgreSQL autovacuum** (as of writing): triggered when a scale factor/threshold is exceeded, which tends to coincide with heavy activity on the table. Some tables starve while others are vacuumed repeatedly; forcing it onto starved tables can push the system past its limit. Impact high, control good (global and per-table settings, supplementary scheduled vacuum jobs): a strong optimization target.
**Managed DBaaS (DynamoDB)**: operations such as data cleanup are largely outside your visibility and control. Ask the vendor what, when and how; at least you can prepare and diagnose.

### Common performance-impacting admin operations
- **Node recovery**: surviving replicas read all data the recovered replica needs and stream it over the network.
- **Ramping capacity up/down**: rebalancing a cluster or region; streaming into the new node, or out of the removed one.
- **Data migration**: affects source-cluster latency; with no downtime, balance speed against stability.
- **Database upgrades**: restart means a cold cache; hurts read latency in cache-heavy cases.
- **Logging and tracing**: verbosity levels and query-plan tracepoints can be resource intensive.
- **Data synchronization** (eventually consistent databases): each replica reads its data, compares with peers, applies changes.

### Backups
Mechanism: with deduplication, backups spend CPU and read I/O comparing whether data was already saved, then read again to upload new data; parallel runs across nodes hurt latency, especially for disk-I/O-heavy workloads.
Impact factors:
- **Dataset size and replication factor**: more data, more time and read I/O to scan files.
- **Scope**: full, cluster, system snapshot, incremental.
- **Frequency**: frequent small backups give constant low pain; infrequent large ones give sharp, rarer pain.
- **Bandwidth throttling**: compress the pain into low-peak windows or spread it thinly over steady load.
- **Scheduling**: avoid predictable peaks.
- **Compression**: less storage, more CPU while running.
- **Parallelism**: faster completion, risk of starving disk I/O.
- **Storage medium**: slow disks make it much easier for backups to exhaust read capacity; local SSDs are noticeably faster.
Optimization: first answer the tolerance for data loss and which backup type fits the workload. Predictable downtime (food delivery app; avoid the Friday lunch surge): run regular backups early in the morning. No predictable downtime (ambulance location tracking): many small frequent backups.

**Repairs** (Cassandra and Cassandra-like databases): similar impact, can spike latency. Predictably idle period: run with high parallelism and intensity then. Minor spikes tolerable: limit intensity and parallelism. No spikes tolerable (real-time bidding, sub-millisecond P9999 around the clock): run as slowly as possible.

### Compaction (LSM-tree databases)
Compaction rewrites tables to remove deleted entries and reorganize data for faster, more efficient reads and writes; it is expensive in CPU, memory and disk I/O. Its impact varies dramatically between databases. A fundamental factor is whether major compactions run on each shard/CPU concurrently or are bound to a single thread: benchmarks found a nearly 60X difference in the time for a major compaction of 1TB of data at RF=1 on i3.4xlarge machines, from 36 minutes to 37 hours and 56 minutes. Control varies too: Bigtable does it automatically; Couchbase, HBase, Cassandra and ScyllaDB offer strategies, tuning options and rate limiting.
Impact factors:
- **Compaction backlog**: when compaction falls behind it eventually tries to catch up to avoid running out of resources and to limit read amplification. A growing backlog means undersized cluster, wrong strategy, or throttling too aggressive.
- **Inefficient strategy selection**: write-mostly, read-mostly, update-heavy and delete-heavy workloads differ; a wrong choice causes read, write or space amplification.
- **Compaction throughput**: too aggressive steals IOPS and bandwidth from cold-data reads. Tune the rate limit while watching the backlog.
Direction by workload: write-heavy wants compaction not too aggressive (else disk bandwidth is exhausted and writes get throttled); read-heavy wants it more aggressive (fewer files per read); time series wants data bucketed by time for efficient eviction.

Optimization goal is low amplification. Avoid:
- **Read amplification**: reads need many files.
- **Space amplification**: temporary space beyond a perfectly compacted representation.
- **Write amplification**: compacting the same data repeatedly.
- Overwritten/deleted/expired data lingering and slowing reads.

Table 11-1 gives which strategy (size-tiered, leveled, incremental, time window) generally works best per workload, results may vary. Its comments (the table's per-strategy marks are not in the extracted text):
| Workload | Observation |
|---|---|
| Write-only | Size-tiered uses about 2x peak space; incremental much less. Leveled gives high write amplification. |
| Overwrite | Size-tiered or incremental: size amplification. Leveled: write amplification. |
| Read-mostly, few updates | Size-tiered: size and read amplification. |
| Read-mostly, many updates | Leveled: excessive write amplification. |
| Time series | Size-tiered or incremental: size, read and write amplification. Leveled: size and write amplification. |

One size never fits all and trade-offs are inevitable: pick the pain you tolerate best. Changing strategy rewrites all table data; schedule it as a significant, planned performance event.

## Key Concepts
- **Compaction backlog**: the growing amount of data still waiting to be compacted.
- **Read / space / write amplification**: extra files read per request / extra disk beyond compacted size / repeated rewriting of the same data.
- **Repair**: the background process that brings replicas of an eventually consistent database into sync.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Repair goal in strict RTB | sub-millisecond P9999 | 243 |
| Major compaction time gap, concurrent vs single-thread | nearly 60X | 244 |
| That benchmark's setup | 1TB of data at RF=1 on i3.4xlarge | 244 |
| Compaction time range on similar databases | 36 minutes to 37 hours and 56 minutes | 245 |
| Size-tiered peak space, write-only | approximately 2x | 247 |
| Buckets scanned with 10-minute buckets for 10 hours | 60 (6 buckets/hour * 10 hours) | 248 |

## Worked Example
ScyllaDB user, TTL'd time series for live media streaming, high read latency. Time-bucketed compaction keeps each time window's data together so a query does not scan files across windows. Their buckets were too small for the range each query read: buckets of ten minutes with queries for ten hours means scanning 60 buckets (6 per hour times 10 hours). With enough concurrency these scans starved disk I/O. Fix: set the compaction window to match the data grouping the queries actually need.

## Anti-patterns
- **Believing "zero impact" admin operations**: physics; every operation consumes resources.
- **Letting the database schedule heavy operations itself**: it may pick a performance-critical time (e.g. autovacuum during heavy table activity).
- **Large backup during the business peak**.
- **Over-aggressive compaction throughput** on cold-read workloads.
- **Unplanned compaction strategy change**: rewrites all table data.
- **Enabling verbose logging/tracing casually** in production.

## Key Takeaways
1. Apply the three questions; invest where impact is high, business-critical and controllable.
2. On PostgreSQL, tune autovacuum per table and add scheduled vacuum jobs rather than leaving it to threshold triggers.
3. Choose backup shape (frequency, throttling, parallelism, compression) from data-loss tolerance and whether you have predictable downtime.
4. Watch the compaction backlog; it signals sizing, strategy or throttling problems.
5. Match the compaction strategy (and time window size) to the workload and query range.
6. Expect a cold cache after upgrades and restarts.

## Connects To
- **Ch 9**: benchmark admin operations (adding nodes, repair, compaction) and run long enough to see them.
- **Ch 10**: monitoring is how you see backlog, queues and the latency impact of background work.
- **Ch 12**: LSM trees and eventual consistency are why compaction and repair exist.
