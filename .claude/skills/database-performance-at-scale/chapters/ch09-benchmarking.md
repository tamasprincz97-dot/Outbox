# Chapter 9: Benchmarking
*Database Performance at Scale, pages 193–217*

## Core Idea
Decide up front between a throughput and a latency question, scale up in phases from a fraction of target load, run to steady state on a representative dataset, correct for coordinated omission, and report merged latency distributions with enough setup detail to repeat the run.

## Frameworks and Mechanisms

### Throughput focus vs latency focus
Latency is measured in both; what differs is how load is generated.
- **Throughput focus**: send a new request as soon as the previous one completes (closed loop). Finds the highest IOPS the database can sustain. Typical for analytics (fraud detection, cybersecurity).
- **Latency focus**: hold a given rate and measure how many IOPS the database handles without compromising latency. Typical for user-facing and real-time systems.
- Use a latency test when you already know the throughput you need (e.g. 1M OPS) and especially when production has a latency goal (e.g. P99.99 read under 10 ms).
- Compare latency only at equal throughput. "A does 30K OPS at some P99, B does 50K OPS at a slightly higher P99" decides nothing; measure both at 30K, at 50K, or better at 10K OPS increments until neither meets the P99 target.
- A latency benchmark can also be binary: in real-time bidding a request over 31 ms falls outside the bidding window and is a timeout; 2 ms is worth no more than 20 ms. Measure timeouts per second over time: one database hit over 100K timeouts a second where the other stayed around 200 throughout.
- A throughput benchmark must drive one resource (CPU or disk) to its maximum; if none maxes out, you have not measured throughput.

### Phased approach ("Less is more, at first")
1. Run at least two phases: one with a specialized stress tool, one with the real workload or a sample of it (e.g. 30 percent of production queries sent to the test cluster, or shadowed production traffic).
2. In each phase start at about 10 percent of the target throughput, troubleshoot, then increase gradually to the target.
3. Keep asking the optimization question throughout: more servers or more clients? Fixed hardware? Can the goal be met with less?
4. Once satisfied, scale infrastructure to meet the defined criteria.
Why: what goes wrong is often outside the database (client bottleneck, sizing, test tuning, sandbox resources differ from production, methodology too artificial). Starting at full load hides the cause: days of database tuning can turn out to be a client-side concurrency bug that a 10 percent run would have exposed.

### Execution do's
- **Know what is under the hood**: which of CPU, memory, disk, network the workload stresses; whether the database prioritizes user requests over internal tasks; which background operations will skew results. Example (LSM-tree databases): compaction rarely starts in a few-minute run but has a large, database-dependent impact, so the run must last long enough to include it.
- **Environment that shows the database's potential**: a database built for powerful servers should not be judged on commodity hardware or a Docker image on a laptop. Deliberately reproduce suspected weak spots (e.g. imbalanced access to a data subset).
- **Environment that represents production**: a laptop doing 20K OPS where a dedicated server does 200K OPS is an order-of-magnitude error. On shared/virtualized hardware one guest raises latency in others: dedicate resources, avoid overcommitment. Do not underprovision load generators. Never run the loader on the database nodes.
- **Observability beyond throughput and latency**: cache hit rate, saturated network interfaces; also guards against being too optimistic or too pessimistic (cold-cache disk reads may already meet the requirement). See Ch 10.
- **Standard tools first**: YCSB, TPC-C, NDBench, NoSQLBench, pgbench, TLP-stress, cassandra-stress. Build your own only for operations the tools lack, or to approach the real workload later. If two databases need different application logic, that difference can matter as much as the database: first test basic functionality on both, each per its best practices.
- **Representative data model**: cassandra-stress defaults (replication factor 1, LOCAL_ONE) do not match production (ScyllaDB/Cassandra specific). Use a user profile: own schema, queries, RF, consistency level, request distribution and sizes, rates, client count.
- **Representative dataset size**: a smaller-than-production dataset gives misleading results through fewer I/O operations. Use a realistic fraction of production size.
- **Representative workload**: same query types, same read/write ratio (different mixes hit disks differently). Push until storage I/O saturates and requests queue; when latency rises past acceptable, stop, analyze, iterate.
- **Exercise the cache pessimistically**: a 90 percent hit rate in the test may not hold all day. Test cold and super-cold cache (after upgrade, after hardware failure); restart nodes or processes to get it; disabling the cache is the extreme case.
- **Steady state**: state maximum throughput only from steady state, with a meaningful amount of data (not a couple of GB) and long enough runtime. A run that shows 40K OPS in the first minute can decline after a few minutes. Requests get more expensive as data grows, especially reads; 1 GB served is not 1 TB served. Then add noise: scale clients, inject failures.
- **Client-side bottlenecks**: one of the most common mistakes. Tune client concurrency; avoid many application pods contending on the same tenant.
- **Networking**: high softirq consumption degrades the database; detect via CPU interrupt shares, fix with CPU pinning (network interrupts on CPUs the database does not use). Routing over the Internet instead of a private link adds a bottleneck.
- **Document for repeatability**: you will need to rerun.

### Reporting do's
- **Aggregations**: "I ran it for three days, this is my throughput" hides the shape. Two loads can end at roughly the same throughput: one with a lower but constant, predictable baseline, one dipping far below it and spiking far above. The constant one is clearly better, yet aggregates barely show a difference.
- **Never average tail latencies across load generators.** Merge the latency distributions of all generators, then compute percentiles. If you cannot merge, report the maximum P99 across generators; the true P99 is equal to or below it.
- **Cross-check client latency with database-reported latency**: database within threshold but client off target usually means network or client problem.
- **Assume skepticism**: give instance types, counts, CPUs, RAM, network, disks for both cluster and loaders, a P99-over-time graph and the stress profile. For repeatability (Cassandra example): JVM settings, non-default cassandra.yaml settings, stress parameters (driver version, RF, compaction strategy), exactly how data was inserted and the cache warmed.
- **Richer reports** make a recommendation easier to support: next to throughput and latency graphs, give a table per test with both values, the difference and "better is lower/higher" (Table 9-1: time to populate, time to compact, total quiesce time, read throughput per dataset size, reads during writes, P99.9 at fixed write rates).

### Coordinated omission
Gil Tene's term: the measuring system inadvertently coordinates with the system being measured, so it avoids measuring outliers and misses sending requests. The worst latencies drop out and high percentiles become useless. (Coffee-run analogy: a road closure delays not just one run but all those queued behind it; measuring only travel time once the road opens misses the delay.) cassandra-stress and YCSB can account for it, TLP-stress could not at the time of writing, and none does by default. The recommended fix is a static schedule with queueing and latency correction: queueing with correction or simulation, or queueless with simulation. To mitigate:
- Explicitly set the throughput target, the worker thread count, and the total request count or test duration.
- Explicitly set the latency measurement mode.
- Correct for queueing implementations; simulate non-queueing ones.
- YCSB: `-target 120000 -threads 840 -p recordcount=1000000000 -p measurement.interval=both`
- cassandra-stress: `duration=3600s -rate fixed=100000/s threads=840`

### Goal-specific considerations
- **Preparing for growth / comparing databases**: test how it scales and how long adding resources takes; know how each candidate is built and test both strengths and constraints.
- **Same database, different infrastructure**: watch for unintended configuration differences; expect tuning per setting; some databases do better on many small nodes, others on large ones; colocate the test app or add network RTT to the results.
- **Data model or configuration change**: control the cache state. A restart to apply a change clears the cache, so the post-change run reads from disk.

### Beyond the usual benchmark
- **Admin operations**: time to add a node, to double capacity, to replace a node; latency impact of compaction and background operations. Streaming data to new nodes costs CPU, disk I/O and network. Cassandra/ScyllaDB: measure background repair impact; if it hurts, schedule a weekly window or lower intensity.
- **Disaster recovery**: capacity with reduced nodes, network partition; time to restore from backup. A new cloud cluster still needs VPCs and networking redone, and the instance type may be unavailable in the region/AZ.
- **Extreme scale**: provision days ahead; assign interrupt-handling CPUs manually; CPU power governor "performance"; cassandra-stress's default population distribution is too small.

## Key Concepts
- **Steady state**: the behavior after transients settle, with a realistic data volume and runtime; the only basis for a maximum-throughput claim.
- **Coordinated omission**: the load generator's waiting on slow responses suppresses measurement of the requests it would have sent, hiding the worst latencies.

## Thresholds and Numbers
| Item | Value | Page |
|---|---|---|
| Example known throughput target | 1M OPS | 194 |
| Example latency goal (P99.99 read) | less than 10ms | 194 |
| RTB request useless beyond | 31ms | 195 |
| RTB acceptable | 30ms or less | 195 |
| Unequal-throughput comparison | 30K OPS | 194 |
| Latency sweep step | 10K OPS increments | 194 |
| Timeouts, worse database | over 100K timeouts a second | 195 |
| Timeouts, better database | around 200 | 195 |
| Example target hiding a client bug | 1ms or less | 198 |
| Real-workload phase sample | 30 percent | 199 |
| Starting load per phase | 10 percent | 199 |
| Laptop vs dedicated server | 20K OPS | 201 |
| Dedicated server | 200K OPS | 201 |
| cassandra-stress default RF | replication factor set to 1 | 203 |
| cassandra-stress default CL | LOCAL_ONE | 203 |
| Suspiciously good cache hit rate | 90 percent | 205 |
| First-minute throughput that later declines | 40K OPS | 206 |
| Averaged P99 across two clients (wrong) | 16.5 milliseconds | 209 |
| Merged true P99 | 30 milliseconds | 209 |
| Credible setup example (cluster) | 3x i3.4xlarge | 209 |
| Table 9-1 compaction time difference | 21x | 210 |
| Table 9-1 P99.9 at 5,000 writes/s, A vs B | 130.3 milliseconds | 210 |
| YCSB anti-CO flags | -target 120000 -threads 840 | 212 |
| cassandra-stress anti-CO flags | duration=3600s -rate fixed=100000/s threads=840 | 212 |
| Petabyte benchmark cluster | 20-node ScyllaDB cluster | 215 |
| Petabyte benchmark user workload | ~5 million TPS | 215 |
| Petabyte cluster nodes | 20 x i3en.metal | 216 |

## Worked Example
**Averaging P99 across load generators.** Client1 sends 100 requests: 98 take 1 ms, 2 take 3 ms, so its P99 is 3 ms. Client2 sends 100 requests: 99 take 30 ms, 1 takes 31 ms, so its P99 is 30 ms. The average of the two P99s is 16.5 ms. Merging both arrays (200 samples) and taking the 99th percentile gives 30 ms. The 16.5 ms figure corresponds to nothing real.

## Anti-patterns
- **Starting at full target load**: hides whether the bottleneck is client, sizing or database; wastes days and infrastructure cost.
- **Benchmarking on a laptop or in Docker for a server-class database**: order-of-magnitude error.
- **Loader co-located with, or too small for, the database test**: steals resources or becomes the bottleneck.
- **Runs of a few minutes**: miss compaction and other background work; miss steady state.
- **Tool defaults, small datasets, warm caches**: none represent production.
- **Latencies compared at different throughputs, or percentiles averaged**: meaningless numbers.
- **Bare claims ("P99 below 1ms")**: not believed and not repeatable.

## Key Takeaways
1. Pick latency focus (fixed rate, latency/timeout outcome) when you know the target throughput; throughput focus (closed loop) only to find the ceiling.
2. Run in phases: stress tool, then real or shadowed traffic, each from 10 percent of target upward.
3. Run long enough on a realistic data size to hit steady state and include background operations like compaction.
4. Keep loaders separate and adequately sized; check softirq and client concurrency before blaming the database.
5. Compare latencies only at equal throughput; merge distributions across generators, never average P99s.
6. Fix the request rate, threads and duration explicitly and enable latency correction to defeat coordinated omission.

## Connects To
- **Ch 10**: observability needed to interpret benchmark results and exercise the cache realistically.
- **Ch 11**: compaction, repair and backup impacts that a benchmark must run long enough to capture.
- **Ch 12**: replication factor, consistency level and LSM compaction choices that shape what the benchmark stresses.
