---
name: database-performance-at-scale
description: Size and benchmark database-backed workloads against throughput and latency goals. Use for concurrency limits, timeouts, overload, storage and topology trade-offs, and coordinated omission. ScyllaDB and Cassandra measurements are scoped examples.
---

<!-- argument-hint: [topic, term, or chapter number] -->

# Database Performance at Scale: A Practical Guide
**Authors**: Felipe Cardeneti Mendes, Piotr Sarna, Pavel Emelyanov, Cynthia Dunlop (Apress, 2023) | **Pages**: ~270 | **Chapters**: 11 + Appendix A | **License of the source**: CC BY 4.0 | **Generated**: 2026-11-19

## How to Use This Skill
- **Without arguments**: the core frameworks below.
- **With a topic or term**: find it in the Topic Index, read that chapter file, then answer.
- **With a chapter** (`ch05`): read that chapter file.

Read the chapter file before answering anything not stated in the core section. Figures marked (ScyllaDB) or (Cassandra) are one vendor's measurements, not general rules.

---

## Core Frameworks and Mental Models

### Workload and targets first
- Agree on peak read and write ops/s per workload. Measure sustained throughput separately for capacity analysis. (Ch 2)
- Define the tail-latency target and measurement boundary, such as database receive-to-response or client send-to-receive. Track both boundaries if you need to locate latency. Keep the mean for concurrency calculations and the percentile for the SLO. (Ch 2, Ch 10)
- Adding nodes raises throughput, not latency; it also does not fix a hot partition, so throttle hot keys. (Ch 2)
- Profile read/write/delete mix, item size (large payloads are I/O- and network-bound, many small items CPU-bound), item type, and dataset size x RF. (Ch 2)
- Interactive (OLTP): a timely error beats a late answer, concurrency is unbounded. Batch (OLAP): steady progress, predictable concurrency, tolerates backpressure. (Ch 2, Ch 5)

### Little's Law and concurrency
- In steady state, `L = λW`: mean in-flight work equals sustained throughput times mean time in the same system boundary. Use the estimate as a starting point for an upstream cap. Load-test the cap at the target throughput and check the tail SLO and timeouts. (Ch 1, Ch 2)
- At saturation, extra concurrency only adds latency: 6,120 in flight at a 600,000 req/s ceiling is 10 ms. Lower concurrency until throughput would start to fall. (Ch 2)
- SSDs reach rated speed only with requests in flight; drive the disk at the concurrency that fills it without internal queueing. (Ch 3, Ch 5)
- Drivers should be async from day one. (Ch 5)

### Timeouts, retries, idempotence
- A client-side timeout only stops waiting. If timed-out requests count as finished, a cap of 100 in flight becomes 200 and more. (Ch 1)
- A server-side timeout must exist and be strictly shorter than the client one, with margin for skew and network (rule of thumb: client about 2x server). Never reuse a request ID while a response can still arrive. (Ch 1, Ch 5)
- Classify errors: timeout, temporary (overload, dead node, schema mismatch), permanent (never retry). (Ch 5)
- Retry only requests explicitly marked idempotent: reads, CAS on never-decremented values, writes carrying a fixed timestamp. (Ch 5)
- Retry choices: none (unknown outcome, permanent error, overload), same node (idempotent timeout), other node (that node overloaded), backoff (cluster overloaded; exponential, usually doubling). (Ch 5)
- Speculative retry fired too early doubles load without raising success rate. (Ch 1)

### Goodput and overload
- Goodput = total throughput minus errors and redundant retries; a node answering everything with errors has stable throughput and zero value. (Ch 5)
- Load shedding: refuse above an estimated in-flight maximum, when memory is short, probabilistically above a fraction of the maximum, or when the request will time out anyway. It pays when dropping some lets more finish in time. (Ch 5)
- On overload signals, the driver cuts concurrency, retries and speculative requests. (Ch 5)

### I/O and CPU mechanics
- read/write (copy, kernel cache), mmap (page faults; page tables 0.2 percent of mapped size), O_DIRECT (user cache, thread sleeps), AIO/DIO or io_uring (user cache and scheduling, no blocking). Own the cache only if you know the access pattern. (Ch 3)
- Kernel I/O scheduling cannot tell foreground from background; write storms hurt reads. Disks have two dimensions, IOPS and bandwidth, and some NVMe are near half-duplex. (Ch 3)
- Shared-nothing: one thread per core, message passing; cross-core locks dominate hot-path cost. An NVMe request (about 20 μs) is worth tens of thousands of instructions. (Ch 3)
- Classify CPU stalls (frontend, bad speculation, backend, retiring) before optimizing. Pin NIC interrupts away from database cores. (Ch 3, Ch 7)

### Storage engines and design decisions
- LSM (append-only, compaction) favours writes and pays read, space and write amplification; B-tree favours reads and transactions. Effectively permanent. (Ch 2, Ch 12)
- Tombstone stores (Cassandra and compatibles) degrade as delete-heavy queues. (Ch 2)
- Hash sharding unless range lookups dominate; single-primary replication bottlenecks writes; quorum is not transactional; leader-based consensus pauses during elections. (Ch 12)
- Row stores for whole-entity OLTP (narrow tables), column stores for aggregates. (Ch 12)

### Topology and infrastructure
- RF at least 3, one rack or AZ per replica; consistency local to the datacenter; the application owns cross-region failover. (Ch 8)
- Scale up before out; keep nodes homogeneous, since one slow disk sets the cluster's pace. (Ch 7, Ch 8)
- Spend on storage first: local NVMe; no network disks for single-digit-ms targets; no RAID-5 or mirroring under a replicating database; never overcommit CPU. (Ch 7)
- Prefer client-side load balancing to a load balancer; fix the database's own cache and RAM before an external cache. (Ch 8)
- (ScyllaDB) containers cost 69 percent peak throughput naively, about 10 percent pinned, 3 percent with host networking. (Ch 7)

### Benchmarking method
- Throughput focus (closed loop, must max one resource) or latency focus (fixed rate). Compare latencies only at equal throughput. (Ch 9)
- Phases: stress tool, then real or shadowed traffic, each from about 10 percent of target upward. (Ch 9)
- Representative data size, model, mix and cache state; steady state long enough to include compaction; separate, adequate loaders. (Ch 9)
- Coordinated omission hides the worst latencies; fix rate, threads and duration and enable latency correction. (Ch 9)
- Merge distributions across generators; never average P99s (16.5 ms averaged vs 30 ms true). (Ch 9)

### Monitoring and administration
- Monitor continuously for a baseline; alert on few KPIs that need immediate action, graded and routed. Disk space first. (Ch 10)
- Drill down datacenter, node, shard. Client vs database P99 gap means network or client. Tail reads: cache misses, disk reads, queued reads. 100 percent CPU is not saturation where background work runs under user work. (Ch 10)
- Admin operations: impact on this workload? matters to the business? controllable? Invest where all three are yes (PostgreSQL autovacuum: high impact, good control). (Ch 11)
- Backups, repairs, streaming, upgrades (cold cache) and compaction compete with users; schedule or throttle them, watch the compaction backlog. (Ch 1, Ch 11)

---

## Chapter Index
| # | Title | Pages | Key frameworks |
|---|---|---|---|
| [ch01](chapters/ch01-two-tales.md) | Two Tales | 24–36 | Driver choice, timeout amplification, speculative retry, Little's Law |
| [ch02](chapters/ch02-your-project-through-the-lens.md) | Your Project, Through the Lens of Database Performance | 37–62 | Workload mix, item size, sizing, P99 targets, consistency |
| [ch03](chapters/ch03-hardware-and-os-interactions.md) | Hardware and OS Interactions | 63–86 | Shared-nothing, file access methods, I/O scheduler, IRQs |
| [ch04](chapters/ch04-algorithmic-optimizations.md) | Algorithmic Optimizations | 87–97 | In-memory B-trees, SIMD search, separation keys |
| [ch05](chapters/ch05-database-drivers.md) | Database Drivers | 98–128 | Goodput, shedding, timeouts, retries, prepared statements, paging |
| [ch06](chapters/ch06-getting-data-closer.md) | Getting Data Closer | 129–149 | UDF/UDA, determinism, Wasm fuel, edge, CRDTs |
| [ch07](chapters/ch07-infrastructure-and-deployment-models.md) | Infrastructure and Deployment Models | 150–174 | Storage, CPU, memory, network, cloud, containers |
| [ch08](chapters/ch08-topology-considerations.md) | Topology Considerations | 175–192 | RF and racks, scale up vs out, isolation, caches, LBs |
| [ch09](chapters/ch09-benchmarking.md) | Benchmarking | 193–217 | Phases, steady state, coordinated omission, percentiles |
| [ch10](chapters/ch10-monitoring.md) | Monitoring | 218–237 | Baseline, alerts, KPIs, drill-down, queues |
| [ch11](chapters/ch11-administration.md) | Administration | 238–249 | Three questions, backups, repairs, compaction |
| [ch12](chapters/ch12-appendix-a-database-design-decisions.md) | Appendix A: Design Decisions | 250–264 | Sharding, replication, CL, consensus, B-tree vs LSM |

## Topic Index
- **Abstraction layer** → ch08
- **ACID transactions** → ch02, ch12
- **Admin operations (three questions)** → ch11
- **AIO / direct I/O / io_uring** → ch03, ch05
- **Alerting** → ch10
- **Autoscaling** → ch02
- **Autovacuum** → ch11
- **Availability zones** → ch07, ch08
- **B-tree vs LSM tree** → ch02, ch12
- **B-tree in memory, B+-tree** → ch04
- **Backpressure** → ch05, ch07
- **Backoff** → ch05
- **Backups** → ch01, ch11
- **Benchmark reporting** → ch09
- **Blobs, large payloads** → ch02
- **Branch prediction** → ch03, ch04
- **Cache hit rate, cold reads** → ch02, ch09, ch10
- **Client vs database latency** → ch02, ch09, ch10
- **Client-side bottlenecks** → ch09, ch10
- **Client-side load balancing** → ch08
- **Cloud instances** → ch07
- **Collections, UDTs** → ch02
- **Compaction, backlog, strategies** → ch11
- **Consensus (Raft, Paxos)** → ch12
- **Consistency levels** → ch02, ch08, ch12
- **Containers, Kubernetes** → ch07
- **Coordinated omission** → ch09
- **CPU sizing, steal** → ch07
- **CPU utilization reading** → ch10
- **CRDTs** → ch06
- **DBaaS** → ch01, ch07, ch10, ch11
- **Delete-heavy workloads, tombstones** → ch02
- **Determinism** → ch06
- **Disk sizing** → ch02, ch07
- **Disk types, RAID** → ch07
- **Driver selection** → ch01, ch05
- **Edge computing** → ch06
- **External caches** → ch08
- **Foreground and background queues** → ch10
- **Futures and promises** → ch03
- **GC pauses** → ch08, ch10
- **Goodput** → ch05
- **Hot partition** → ch02, ch10
- **Idempotence** → ch05, ch06
- **IRQ / softirq pinning** → ch03, ch07, ch09, ch10
- **JIT risk** → ch06
- **Latency percentiles** → ch02, ch09, ch10
- **Little's Law** → ch01, ch02, ch03
- **Load balancers** → ch08
- **Load-balancing policy (driver)** → ch01
- **Load shedding** → ch02, ch05
- **Memory allocation** → ch03
- **Memory sizing** → ch07
- **mmap** → ch03
- **Monitoring tools** → ch10
- **Multi-region** → ch02, ch06, ch08
- **Network sizing** → ch07
- **Node recovery, streaming** → ch09, ch11
- **OLTP vs OLAP** → ch02, ch05, ch08, ch12
- **Paging, readahead** → ch05
- **Percentile merging** → ch09
- **Phased benchmarking** → ch09
- **Prepared statements** → ch05
- **Provisioned vs on-demand** → ch01
- **Raw devices** → ch03, ch07
- **Read/write ratio** → ch02, ch09
- **Read, write, space amplification** → ch02, ch11, ch12
- **Repairs** → ch07, ch09, ch11
- **Replication factor, racks** → ch08, ch12
- **Retry policies** → ch05
- **Row vs column store** → ch12
- **Scale up vs out** → ch08
- **Serverless** → ch02, ch07
- **Sharding (hash, range, per core)** → ch12
- **Shared-nothing** → ch03, ch12
- **Speculative retry** → ch01, ch06
- **Spikes** → ch01, ch02
- **SSD behaviour, I/O scheduler** → ch03
- **Statement cache eviction** → ch05
- **Steady state** → ch09
- **Throughput vs latency benchmark** → ch09
- **Throughput targets** → ch02
- **Tiered storage** → ch02, ch07
- **Timeouts** → ch01, ch05
- **Token-aware, shard-aware drivers** → ch05, ch12
- **UDF / UDA** → ch06
- **Upgrades, cold cache** → ch09, ch11
- **Workload isolation, prioritization** → ch02, ch08

## Supporting Files
- [glossary.md](glossary.md): key terms with definitions
- [patterns.md](patterns.md): techniques and procedures
- [cheatsheet.md](cheatsheet.md): decision rules, formulas and thresholds

---

## Scope & Limits
- The source is open access under the Creative Commons Attribution 4.0 licence (https://creativecommons.org/licenses/by/4.0/). These files are a condensed adaptation of it, with changes, not the original text.
- The authors work at ScyllaDB. Hardware ratios, container penalties, prioritization measurements and many examples come from ScyllaDB or Cassandra and are not general rules.
- PostgreSQL appears only in a few examples; nothing here is PostgreSQL tuning guidance.
- Page numbers are PDF pages.
- Figures were not read, nor the per-strategy marks in Table 11-1.
- Three passages look wrong in the source: the definitions of concurrency and parallelism (p. 98), "idempotent" where non-idempotent seems to be meant in the do-not-retry rule (p. 119), and one sentence on user-defined functions (p. 143). ch05 and ch06 word these points neutrally and do not repeat the source's wording.
