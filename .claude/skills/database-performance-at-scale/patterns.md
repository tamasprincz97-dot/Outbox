# Patterns: Database Performance at Scale

## Derive the concurrency limit with Little's Law
**When to use**: setting in-flight caps for clients, pools or services in front of the database.
**How**: estimate mean in-flight work with `L = λW` using sustained throughput and mean latency at the same boundary. Start with a cap near the estimate, enforce it upstream, and validate tail latency and goodput under representative load.
**Trade-offs**: a cap too low leaves throughput unused; above saturation every extra request is pure queueing. (Ch 1, Ch 2)

## Timeout pairing
**When to use**: any driver or client configuration.
**How**: set a server-side timeout strictly shorter than the client one, with margin for clock skew and network latency (rule of thumb: client about 2x server). Treat a client-timed-out request as still occupying server capacity. Never reuse a request or stream ID until no response can arrive.
**Trade-offs**: longer client timeouts hold resources longer; without the server timeout, late responses waste work and can be matched to the wrong request. (Ch 1, Ch 5)

## Idempotence-gated retry policy
**When to use**: deciding whether and where a failed request is retried.
**How**: classify the error (timeout, temporary, permanent). Retry only requests explicitly marked idempotent (`set_idempotent()` style). Permanent error or unknown outcome on a non-idempotent request: do not retry. Idempotent timeout: same node. Overloaded node: another node. Cluster-wide overload: backoff (constant, linear, or exponential, usually doubling) or no retry.
**Trade-offs**: every retry, even a failed one, costs network, CPU and memory. CAS is safe only if the value is never decremented; timestamped writes are safe because the retry carries the original timestamp. (Ch 5)

## Conservative speculative retry
**When to use**: drivers that resend after a delay without acknowledgement.
**How**: set the delay so it fires only when the original has very likely failed.
**Trade-offs**: fired early, it doubles requests and concurrency without raising success rate. Requires idempotent, deterministic requests. (Ch 1, Ch 6)

## Load shedding
**When to use**: interactive workloads with unbounded client concurrency.
**How**: refuse or fail early when in-flight exceeds an estimated node maximum; when estimated memory exceeds what is free; with a probability rising to 100 percent once in-flight passes a fraction of the maximum; or when estimated execution time means it will time out anyway. Let clients state how long a request stays valid.
**Trade-offs**: shedding is educated guessing; it pays only when dropping some lets more finish in time. Batch workloads are better served by backpressure. (Ch 5)

## Measure goodput
**When to use**: judging whether a node or cluster does useful work.
**How**: total throughput minus throughput spent on errors and redundant retries; track overload errors, timeout frequency and error rate per server.
**Trade-offs**: needs error classification in metrics. (Ch 5)

## Prepared statements with a protected statement cache
**When to use**: recurring query shapes.
**How**: prepare once, execute with an identifier and bound values. Do not auto-prepare one-off statements. Server-side, evict with LFU or a two-pool LRU (probationary plus main pool).
**Trade-offs**: each prepared statement occupies server memory; naive LRU thrashes under one-off preparation. (Ch 5)

## Explicit paging
**When to use**: any read that can return many rows.
**How**: check per driver: paged by default? page size and unit (rows or bytes)? readahead on by default, tunable, can it be disabled? Set them explicitly.
**Trade-offs**: unpaged responses can be too big for server and client; tiny pages add overhead; readahead helps large sequential reads and hurts small random ones. (Ch 5)

## Topology-aware routing
**When to use**: distributed databases that expose topology to drivers.
**How**: declare the local datacenter; use token-aware routing (hash the key locally, send to the owner) and, in ScyllaDB, shard-aware routing to the owning core; route to same-AZ replicas where supported; prefer client-side load balancing over a load balancer.
**Trade-offs**: needs topology and schema metadata refreshed often enough but not so often that metadata traffic hurts users. (Ch 5, Ch 7, Ch 8)

## Workload isolation
**When to use**: OLTP and OLAP (or other competing workloads) on shared data.
**How**: physical (a separate replicated datacenter per workload), logical (database prioritization weights, e.g. ScyllaDB workload prioritization), or scheduled (batch at off-peak, with tuned concurrency).
**Trade-offs**: physical doubles infrastructure; logical limits but does not remove the impact (ScyllaDB: OLTP P99 4–7ms vs 11–12ms unprioritized); scheduled needs a quiet window. (Ch 2, Ch 8)

## Phased benchmark
**When to use**: before choosing, sizing or changing a database.
**How**: phase one with a standard stress tool, phase two with real or shadowed traffic (e.g. 30 percent of production queries). In each phase start at about 10 percent of target and step up, troubleshooting as you go; then scale to the target.
**Trade-offs**: slower to start, but full-load-first hides client and environment bugs for days. (Ch 9)

## Coordinated-omission-safe load generation
**When to use**: any latency benchmark.
**How**: fixed-rate schedule; set throughput target, worker threads, and request count or duration explicitly; set the latency measurement mode; correct queueing implementations, simulate non-queueing ones. Examples: YCSB `-target 120000 -threads 840 -p measurement.interval=both`; cassandra-stress `duration=3600s -rate fixed=100000/s threads=840`.
**Trade-offs**: no common tool does this by default. (Ch 9)

## Representative benchmark setup
**When to use**: whenever results must predict production.
**How**: production-class hardware; separate, adequately sized loaders; production schema, RF and consistency (not tool defaults); realistic dataset fraction; same read/write mix; cold and super-cold cache runs (restart nodes); run to steady state long enough to include compaction; then add noise (more clients, failures). Check softirq and client concurrency.
**Trade-offs**: costs time and hardware; anything less gives order-of-magnitude errors. (Ch 9)

## Benchmark reporting
**When to use**: presenting results.
**How**: merge latency distributions across generators (or report the maximum P99); compare at equal throughput; show P99 over time, not aggregates; cross-check client vs database latency; give instance types, counts, CPU, RAM, network, disks, configuration and data population steps; table each metric with difference and "better is lower/higher".
**Trade-offs**: none worth skipping. (Ch 9)

## Monitoring drill-down
**When to use**: a performance incident.
**How**: compare against the baseline; datacenter, then node, then shard (only with suspects). Compare client and database P99. For tail reads: cache misses vs hits, active disk reads, queued reads. For a lagging replica: foreground vs background queues per shard.
**Trade-offs**: per-shard views are unreadable without a hypothesis. (Ch 10)

## Alert design
**When to use**: setting up monitoring.
**How**: few KPIs per area (cluster, infrastructure, application) that need immediate action; graded thresholds by duration (1, 3, 5 minutes); each level routed to its own channel. Disk space first.
**Trade-offs**: ignored alerts desensitize the team. (Ch 10)

## Three-question review of admin operations
**When to use**: backups, repairs, compaction, vacuum, upgrades, streaming, tracing.
**How**: impact on this workload at this scale? Does it matter to the business? How far can you control it? Focus where all three are yes; accept or change databases where impact is critical and uncontrollable.
**Trade-offs**: needs measurement of each operation's impact (benchmark it). (Ch 11)

## Backup and repair shaping
**When to use**: scheduling background I/O-heavy work.
**How**: predictable quiet window: run it there with high parallelism. No quiet window: many small, throttled runs. No spikes tolerable: run as slowly as possible. Tune frequency, throttling, parallelism and compression from data-loss tolerance.
**Trade-offs**: frequent small runs give constant low pain; rare large ones give sharp spikes. (Ch 11)

## Compaction tuning (LSM databases)
**When to use**: read latency, space or write amplification problems.
**How**: pick the strategy by workload (size-tiered, leveled, incremental, time window); write-heavy wants gentler compaction, read-heavy more aggressive, time series buckets sized to the query range; tune the rate limit while watching the backlog.
**Trade-offs**: every strategy trades one amplification for another; changing strategy rewrites all data. (Ch 11)

## Storage sizing
**When to use**: capacity planning.
**How**: raw data x RF, plus growth over the planning horizon, plus compaction, commit log, repair and backup headroom, minus measured compression; keep 50–75 percent utilization; check the vendor's memory-to-storage ratio.
**Trade-offs**: bursty growth needs more headroom; on-premises lead times follow budget cycles. (Ch 2, Ch 7)

## Container and Kubernetes hardening
**When to use**: running a database in containers.
**How**: direct storage access, host networking, static resources, CPU pinning and interrupt isolation, no overcommit, dedicated nodes with affinities, Guaranteed QoS pods, vendor kernel parameters, an operator.
**Trade-offs**: residual penalty remains (ScyllaDB: about 3 percent with host networking). (Ch 7)

## Server-side aggregate with a reduce function
**When to use**: aggregates over large data requested by many users that built-ins cannot express.
**How**: define initial value, state transition, optional final function, and a reduce function that merges partial states so nodes aggregate in parallel. Prefer built-ins; bound user code (memory, CPU time, fuel); make functions deterministic.
**Trade-offs**: aggregates cost like full scans; non-commutative state transitions cannot be distributed; JIT can cause multi-ms stalls. (Ch 6)
