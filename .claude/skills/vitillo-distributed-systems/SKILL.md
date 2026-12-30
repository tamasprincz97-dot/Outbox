---
name: vitillo-distributed-systems
description: Design or review distributed systems using Vitillo's patterns for retries and idempotency, consistency and replication, messaging and transactions, scaling, and fault isolation. Check product-specific guarantees in the owning system's documentation.
---

<!-- argument-hint: [topic, term, or chapter number] -->

# Understanding Distributed Systems (2nd edition)
**Author**: Roberto Vitillo (2nd ed., 2022) | **Pages**: ~346 | **Chapters**: 33 in 5 parts | **Generated**: 2026-11-19

## How to Use This Skill
- **Without arguments**: the core frameworks below.
- **With a topic or term**: find it in the Topic Index, read that chapter file, then answer.
- **With a chapter** (`ch05`): read that chapter file.

Read the chapter file before answering anything not stated in the core section.

---

## Core Frameworks and Mental Models

### Links and APIs
- Pool connections: a new TCP connection costs a handshake round trip and a small congestion window, and churn piles sockets up in TIME_WAIT. Bandwidth = WinSize / RTT (Ch 2).
- Use TLS on every link; the CPU cost is negligible. Automate certificate expiry monitoring (Ch 3).
- Make caches statically stable: serve the stale entry when the source is unreachable (Ch 4, Ch 22).
- Retry transient failures only for retry-safe operations, within a deadline and retry budget. HTTP 429 may carry `Retry-After`; honor it when a retry fits. A 5xx can leave the outcome uncertain. Make POST retry-safe with an idempotency key recorded in the same transaction as the effect and replay the original response. (Ch 5, Ch 27, Ch 28)
- Evolve APIs backward-compatibly by default; version URLs only for unavoidable breaks (Ch 5).

### Models, failure detection, time
- Default system model: fair-loss links, crash-recovery processes, partial synchrony. A reliable link is retransmission plus receiver-side deduplication (Ch 6).
- A timeout is a guess: too short flags slow servers, too long wastes time. A timeout never proves the request did not happen (Ch 7).
- Measure durations with the monotonic clock. Order cross-node events with logical clocks: a Lamport clock gives a total order consistent with causality; a vector clock also detects concurrency (Ch 8).

### Leadership, replication, consistency
- Get leadership from a lease (linearizable CAS + TTL) in etcd or ZooKeeper. A lease alone is not mutual exclusion: fence writes with a version-number CAS, or make them idempotent (Ch 9).
- Raft commits an entry on a majority; 2f+1 replicas tolerate f failures. Linearizable reads cost a majority round trip from the leader (Ch 10).
- Consistency ladder: linearizable, sequential (pin client to a replica), causal, eventual. PACELC: even without partitions, more consistency means more latency. Move coordination off the critical path (Ch 10, Ch 11).
- Chain replication suits read-heavy linearizable workloads; quorum (Raft) rides out one slow replica (Ch 10).
- CALM: a program is coordination-free iff it is monotonic. CRDTs converge when merge is the least upper bound. Dynamo quorums: W + R > N makes reads see the latest write, but is not linearizable alone (Ch 11).
- Causal consistency is the strongest model that stays available under partitions (Ch 11).

### Transactions
- Choose the isolation level explicitly: PostgreSQL defaults to read committed; when unsure, pick strict serializability (Ch 12).
- MVCC lets snapshot reads avoid waiting on concurrent row writers in many designs. Blocking and abort guarantees depend on the isolation implementation. PostgreSQL `SERIALIZABLE READ ONLY` can fail with a serialization error. Adding `DEFERRABLE` can wait for a safe snapshot. (Ch 12)
- The WAL gives atomicity only inside one store. 2PC is blocking, needs every participant to implement it, and needs a replicated coordinator to survive coordinator failure (Ch 12).

### Asynchronous transactions and messaging
- Outbox: write the message in the same local transaction as the business change; a relay sends it and deletes it only after the acknowledgment; receivers deduplicate by idempotency key. Never dual-write (Ch 13).
- Saga: local transactions T1..Tn with compensations C1..Cn, run by a checkpointed orchestrator over message channels, with idempotent participants. Atomic, not isolated: add semantic locks where needed (Ch 13).
- Delivery is at least once; exactly-once processing = idempotent handler + delete after processing (Ch 23).
- Cap redeliveries and dead-letter at the cap; never delete unprocessed. Alarm on message age at first read: a backlog is a mode change. Ordering comes from a partition key with one consumer per partition (Ch 23).

### Scaling
- Every scaling move is functional decomposition, partitioning or replication (Ch 14).
- Range partitioning for ordered scans, hash for even spread; consistent hashing moves about K/N keys per change. Avoid date keys; split a hot key with a random prefix (Ch 16).
- Keep services stateless behind a load balancer; use power of two random choices; fail open when most health checks fail; put L7 behind L4 (Ch 18).
- Read replicas scale reads only; keep one synchronous follower for lossless failover. With NoSQL, list access patterns first, then choose partition and sort keys (Ch 19).
- Size the origin to survive without the cache; serve expired entries when the origin fails; coalesce requests against a thundering herd (Ch 20).
- Split into services for team scale, not throughput; start with a componentized monolith (Ch 21).
- Data plane must be statically stable on stale config; availability of hard dependencies multiplies. Let the smaller side set the pace (push, or file-store dump) (Ch 22).

### Resiliency
- Risk = probability x impact. Most catastrophic failures come from mishandled errors, config changes, leaks and slow calls; metastable loops persist after the trigger (Ch 24).
- Redundancy helps only if failures are uncorrelated: spread across AZs; go multi-region only with a reason (Ch 25).
- Input- or tenant-triggered failures need isolation, not replication: bulkheads, shuffle sharding, cells of capped size (Ch 26).
- Every network call gets a timeout at the percentile matching the accepted false-timeout rate. Retry with capped exponential backoff and jitter, at one level of a chain. Circuit breaker for non-transient failures (Ch 27).
- Shed load locally (503); level with a queue when callers can wait; rate-limit globally (429) with a sliding window; prefer constant work over change-proportional work (Ch 28).

### Maintainability
- Write the smallest test that proves a behavior; prefer real implementation, then fake, then mock; model risky designs in TLA+ (Ch 29).
- Automate releases with rollback: canary, incremental rollout, bake time, health gates. Split incompatible changes into prepare, activate, cleanup (Ch 30).
- SLIs as good/total ratios, percentiles not averages, SLOs with error budgets, alerts on burn rate with multiple severities. Mitigate first, root-cause second (Ch 31).
- One wide structured event per work unit carrying the request or message ID; propagate a trace ID everywhere (Ch 32).
- Keep config in a dedicated store, re-read at run time, ship features dark behind toggles (Ch 33).

---

## Chapter Index
| # | Title | Pages | Key frameworks |
|---|---|---|---|
| [ch01](chapters/ch01-introduction.md) | Introduction | 19–27 | Five challenges, nines, ports and adapters |
| | **Part I: Communication (ch02–05)** | | |
| [ch02](chapters/ch02-reliable-links.md) | Reliable links | 31–42 | TCP handshake, flow and congestion control |
| [ch03](chapters/ch03-secure-links.md) | Secure links | 43–47 | TLS, certificate chain, HMAC |
| [ch04](chapters/ch04-discovery.md) | Discovery | 49–52 | DNS resolution, TTL trade-off, static stability |
| [ch05](chapters/ch05-apis.md) | APIs | 53–69 | HTTP versions, idempotency keys, API evolution |
| | **Part II: Coordination (ch06–13)** | | |
| [ch06](chapters/ch06-system-models.md) | System models | 73–77 | Link, failure and timing models |
| [ch07](chapters/ch07-failure-detection.md) | Failure detection | 79–80 | Timeouts, pings, heartbeats |
| [ch08](chapters/ch08-time.md) | Time | 81–87 | Monotonic clock, Lamport and vector clocks |
| [ch09](chapters/ch09-leader-election.md) | Leader election | 89–94 | Raft election, leases, version-number fencing |
| [ch10](chapters/ch10-replication.md) | Replication | 95–112 | Raft log, consistency models, CAP, chain replication |
| [ch11](chapters/ch11-coordination-avoidance.md) | Coordination avoidance | 113–128 | CRDTs, quorums, CALM, causal consistency |
| [ch12](chapters/ch12-transactions.md) | Transactions | 129–143 | Isolation levels, 2PL, OCC, MVCC, 2PC |
| [ch13](chapters/ch13-asynchronous-transactions.md) | Asynchronous transactions | 145–154 | Outbox, sagas, semantic locks |
| | **Part III: Scalability (ch14–23)** | | |
| [ch14](chapters/ch14-http-caching.md) | HTTP caching | 157–167 | Cache-Control, ETag, reverse proxy, CQRS |
| [ch15](chapters/ch15-content-delivery-networks.md) | Content delivery networks | 169–172 | Overlay network, edge and intermediary tiers |
| [ch16](chapters/ch16-partitioning.md) | Partitioning | 173–179 | Range, hash, consistent hashing, rebalancing |
| [ch17](chapters/ch17-file-storage.md) | File storage | 181–185 | Azure Storage layers and control planes |
| [ch18](chapters/ch18-network-load-balancing.md) | Network load balancing | 187–197 | L4/L7, two random choices, health checks |
| [ch19](chapters/ch19-data-storage.md) | Data storage | 199–207 | Leader-follower replication, NoSQL modeling, NewSQL |
| [ch20](chapters/ch20-caching.md) | Caching | 209–214 | Side/inline cache, thundering herd, coalescing |
| [ch21](chapters/ch21-microservices.md) | Microservices | 215–225 | Distributed monolith, API gateway, tokens |
| [ch22](chapters/ch22-control-planes-and-data-planes.md) | Control planes and data planes | 227–233 | Static stability, push, snapshot plus deltas |
| [ch23](chapters/ch23-messaging.md) | Messaging | 235–246 | At-least-once, dead letter, backlogs, partitions |
| | **Part IV: Resiliency (ch24–28)** | | |
| [ch24](chapters/ch24-common-failure-causes.md) | Common failure causes | 249–259 | SPOF, gray failure, metastable failure, risk |
| [ch25](chapters/ch25-redundancy.md) | Redundancy | 261–264 | Four prerequisites, correlation, AZs, regions |
| [ch26](chapters/ch26-fault-isolation.md) | Fault isolation | 265–269 | Bulkheads, shuffle sharding, cells |
| [ch27](chapters/ch27-downstream-resiliency.md) | Downstream resiliency | 271–278 | Timeouts, backoff with jitter, circuit breaker |
| [ch28](chapters/ch28-upstream-resiliency.md) | Upstream resiliency | 279–291 | Load shedding, rate limiting, constant work |
| | **Part V: Maintainability (ch29–33)** | | |
| [ch29](chapters/ch29-testing.md) | Testing | 295–305 | Test scope and size, doubles, TLA+ |
| [ch30](chapters/ch30-continuous-delivery-and-deployment.md) | Continuous delivery and deployment | 307–313 | Pipeline stages, bake time, prepare/activate/cleanup |
| [ch31](chapters/ch31-monitoring.md) | Monitoring | 315–331 | SLIs, SLOs, error budgets, burn-rate alerts |
| [ch32](chapters/ch32-observability.md) | Observability | 333–339 | Wide events, traces, sampling |
| [ch33](chapters/ch33-manageability.md) | Manageability | 341–346 | Dynamic configuration, feature toggles |

## Topic Index
- **2PC (two-phase commit)** → ch12, ch13
- **2PL (two-phase locking)** → ch12
- **ACID** → ch12
- **API gateway** → ch21, ch22
- **Availability and nines** → ch01, ch18, ch22
- **Availability Zones** → ch25
- **Backlogs** → ch23, ch28
- **Bulkhead pattern** → ch26
- **Burn rate** → ch31
- **CALM theorem** → ch11
- **CAP and PACELC** → ch10
- **Cascading failures** → ch24
- **Causal consistency, COPS** → ch11
- **Cellular architecture** → ch26, ch28
- **Chain replication** → ch10, ch17
- **Circuit breaker** → ch27
- **Configuration changes** → ch24, ch30, ch33
- **Consensus** → ch10
- **Consistent hashing** → ch16, ch18, ch20
- **Constant work** → ch28
- **Control plane / data plane** → ch10, ch22
- **Coordination service (etcd, ZooKeeper)** → ch09, ch10, ch16
- **CQRS** → ch14, ch22
- **CRDTs** → ch11
- **Dead letter channel** → ch23
- **DNS** → ch04, ch15
- **Dynamo-style quorums** → ch11
- **DynamoDB data modeling** → ch19
- **Error budget** → ch31
- **Eventual consistency** → ch04, ch10, ch11, ch21
- **Exactly-once processing** → ch23
- **Failure detection** → ch07
- **Fault vs failure** → ch24
- **Feature toggles** → ch33
- **Fencing, version-number CAS** → ch09, ch12
- **Gray failure** → ch18, ch24
- **Health checks** → ch18, ch25
- **HTTP caching** → ch14
- **Idempotency keys** → ch05, ch13
- **Isolation levels** → ch12
- **Lamport clock** → ch08
- **Lease** → ch09
- **Leader election** → ch09
- **Leader-follower replication** → ch19
- **Linearizability** → ch10
- **Load balancing (DNS, L4, L7)** → ch18
- **Load shedding** → ch28
- **Logs, structured events** → ch32
- **Message channels** → ch05, ch23
- **Metastable failure** → ch24
- **Metrics, pre-aggregation** → ch31
- **MVCC** → ch12
- **NewSQL, Spanner** → ch12, ch19
- **NoSQL** → ch19
- **OCC** → ch12
- **Outbox pattern** → ch13, ch23
- **Partitioned channels** → ch23
- **Partitioning (range, hash)** → ch16, ch19
- **Percentiles, tail latency** → ch27, ch31
- **Poison messages and pills** → ch23, ch26
- **Ports and adapters** → ch01, ch05
- **Power of two random choices** → ch18
- **Prepare, activate, cleanup** → ch30
- **Raft** → ch09, ch10
- **Rate limiting** → ch28
- **Rebalancing** → ch16
- **Redundancy** → ch25
- **Resource leaks** → ch24
- **Retries, backoff, jitter** → ch27
- **Reverse proxy** → ch14, ch15
- **Safety and liveness** → ch09, ch29
- **Sagas** → ch13
- **Service mesh, sidecar** → ch18, ch27
- **Shuffle sharding** → ch26
- **Single point of failure** → ch04, ch09, ch24
- **SLIs, SLOs, SLAs** → ch31
- **Static stability** → ch04, ch22, ch28
- **System models** → ch06
- **TCP** → ch02
- **Thundering herd** → ch20, ch22
- **Timeouts** → ch07, ch27
- **TLA+** → ch29
- **TLS** → ch03
- **Traces** → ch32
- **Vector clock** → ch08
- **Write-ahead log** → ch12, ch19

## Supporting Files
- [glossary.md](glossary.md): key terms with definitions
- [patterns.md](patterns.md): techniques and procedures
- [cheatsheet.md](cheatsheet.md): decision rules, formulas and thresholds

---

## Scope & Limits
- Page numbers are PDF page numbers, which differ from the printed page numbers.
- Figures were not read; only the prose and captions that describe them.
- The book surveys the field in short chapters; for depth on one topic, use a dedicated source.
- Examples lean on AWS and Azure services as of 2022.
- Two formulas were damaged in extraction and are noted in their files: the Byzantine bound (1/3) in ch06 and the hash range (2^64 − 1) in ch16.
