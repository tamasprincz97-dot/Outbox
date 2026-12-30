# Patterns: Understanding Distributed Systems

## Idempotency key
**When to use**: a non-idempotent request (POST) that clients retry after timeouts.
**How**: client sends a unique ID (e.g. `Idempotency-Key` header); server records it and executes the request in one ACID transaction; a duplicate gets the original response. Purge old keys after a while.
**Trade-offs**: needs coordination if the handler calls other services. (Ch 5, Ch 13)

## Timeout from a false-timeout rate
**When to use**: every network call, and any operation that might never return.
**How**: choose an accepted false-timeout rate; set the timeout at the matching percentile of downstream response time. Centralize in a client wrapper or sidecar that records duration, status and timeouts.
**Trade-offs**: too short flags healthy slow servers; too long wastes resources. (Ch 7, Ch 27)

## Pings and heartbeats
**When to use**: peers that interact often and must react to a failure at once.
**How**: ping = checker expects a reply in time; heartbeat = monitored process pushes, absence marks it down. Keep probing for recovery.
**Trade-offs**: extra traffic. (Ch 7)

## Lamport and vector clocks
**When to use**: ordering events across processes.
**How**: Lamport: increment per operation and send; on receive max(local, received) + 1; ties by process ID. Vector: per-process counters, element-wise max on receive.
**Trade-offs**: Lamport does not reveal causality; vector clocks grow linearly with process count. Persist counters under crash-recovery. (Ch 8)

## Lease-based leader election with fencing
**When to use**: one process must act as leader.
**How**: create a TTL key with linearizable CAS in etcd/ZooKeeper; the winner renews it. Every write to the protected resource is conditional on a version number; without conditional writes, make updates idempotent.
**Trade-offs**: the leader is a bottleneck and a large-blast-radius SPOF; elect one per partition. (Ch 9)

## Raft log replication
**When to use**: a fault-tolerant, strongly consistent replicated state machine.
**How**: leader appends, sends AppendEntries, commits on majority ack; election restriction keeps committed entries; log repair walks back to the last agreeing entry.
**Trade-offs**: linearizable reads need a majority round trip; use etcd or ZooKeeper. (Ch 10)

## Chain replication
**When to use**: read-heavy, linearizable workloads.
**How**: writes enter the head and flow to the tail, which serves reads and acks back; a control plane reconfigures the chain. Dirty/clean versions spread reads.
**Trade-offs**: one slow replica slows all writes; a failure blocks commits until removed. (Ch 10, Ch 17)

## CRDTs and quorum replication
**When to use**: writes must be accepted at any replica, under partitions.
**How**: merge = least upper bound of a semilattice (LWW or MV registers, counters, sets), plus anti-entropy. Dynamo-style: wait for W of N writes and R of N reads, W + R > N; read repair and Merkle-tree sync.
**Trade-offs**: quorums alone are not linearizable; LWW drops concurrent updates. (Ch 11)

## Concurrency control choice
**When to use**: designing transactional access.
**How**: MVCC for reads; strict 2PL with deadlock detection for conflict-heavy writes; OCC or per-object version CAS for rare conflicts.
**Trade-offs**: OCC wastes work under conflict; 2PL blocks. (Ch 12)

## Two-phase commit
**When to use**: atomic commit across cooperating stores with short transactions.
**How**: prepare; all yes → commit, any no or silence → abort; retry participants until done. Replicate the coordinator with consensus.
**Trade-offs**: blocking, several round trips, every participant must implement it. (Ch 12)

## Transactional outbox
**When to use**: a store change must reach another system without 2PC.
**How**: insert the message into an outbox table in the business transaction; a relay sends it (often to an ordered channel such as Kafka) and deletes it after the ack; receivers deduplicate by idempotency key.
**Trade-offs**: at-least-once delivery, eventual consistency. Conceptually state machine replication with the outbox as log. (Ch 13)

## Saga (orchestrated)
**When to use**: multi-service transactions needing undo, possibly long-running.
**How**: steps T1..Tn with compensations C1..Cn; a coordinator drives them over message channels and checkpoints every transition; participants deduplicate. Prefer a managed workflow engine.
**Trade-offs**: no isolation; add semantic locks (dirty flags) if needed. (Ch 13)

## Immutable static assets
**When to use**: JS, CSS and other static files.
**How**: cache for a year; publish changes under new URLs named by a new index file.
**Trade-offs**: cached reads are not strongly consistent. (Ch 14)

## Consistent hashing and hot-key splitting
**When to use**: hash partitioning when membership changes; a key or date range draws most traffic.
**How**: hash keys and partitions onto a ring; a key belongs to the next partition clockwise. Split a hot key into sub-keys with a random prefix.
**Trade-offs**: loses global sort order; prefixes add complexity. (Ch 16, Ch 18, Ch 20)

## Power of two random choices
**When to use**: load balancing with delayed load data.
**How**: pick two servers at random, send to the less loaded.
**Trade-offs**: none named. (Ch 18)

## Request coalescing
**When to use**: thundering herd on local caches.
**How**: one outstanding origin request per object per client. (Ch 20)

## Watchdog
**When to use**: rare degraded modes such as slow memory leaks.
**How**: a thread restarts the server when a metric stays over a threshold.
**Trade-offs**: a bug causes restart loops; test it. (Ch 18)

## Synchronous standby
**When to use**: leader-follower databases needing lossless failover.
**How**: one synchronous follower, the rest asynchronous; on failure promote it, repoint replicas and clients.
**Trade-offs**: scales reads only. (Ch 19)

## Control-plane config distribution
**When to use**: a data plane needs control-plane state.
**How**: periodic full dump to a file store, push of deltas, or snapshot plus deltas at startup.
**Trade-offs**: dumps add latency; push can drown in connections. (Ch 22, Ch 28)

## Dead letter channel
**When to use**: messages that fail repeatedly.
**How**: count deliveries; at the cap move to a dead letter channel, then delete from the main one; fix and replay.
**Trade-offs**: needs a replay path. (Ch 23)

## Backlog alarm
**When to use**: any consumer of a message channel.
**How**: alarm on average read time minus broker write timestamp at first read.
**Trade-offs**: unsynchronized clocks make it a warning sign only. (Ch 23)

## Shuffle sharding
**When to use**: isolating tenants on a stateless service.
**How**: each user gets a random permanent instance subset, plus LB ejection and client retries.
**Trade-offs**: virtual partitions overlap. (Ch 26)

## Cellular architecture
**When to use**: whole-stack fault isolation.
**How**: independent cells of capped size behind a routing gateway; scale by adding cells.
**Trade-offs**: needs a gateway; benchmark a cell at maximum size. (Ch 26)

## Capped exponential backoff with jitter
**When to use**: retrying transient failures.
**How**: `delay = random(0, min(cap, initial-backoff * 2^attempt))`, bounded by attempts or total time, at one level of a chain; batch work can use a retry queue.
**Trade-offs**: never retry non-transient errors; non-idempotent calls need care. (Ch 27)

## Circuit breaker
**When to use**: a dependency degraded for a long time.
**How**: closed (count failures) → open (fail immediately) → half-open (trial call). Define degraded behavior.
**Trade-offs**: thresholds need historical data. (Ch 27)

## Load shedding
**When to use**: server at capacity.
**How**: in-flight counter against a threshold; reject with 503, preferring low-priority or oldest requests.
**Trade-offs**: rejecting still costs TLS. (Ch 28)

## Sliding-window rate limiter
**When to use**: per-key quotas across instances.
**How**: count = current bucket + previous bucket weighted by overlap (two counters per key); atomic increments in a shared store, batched; on store outage use last read state; reply 429 with Retry-After.
**Trade-offs**: approximate; finer buckets reduce error. (Ch 28)

## Constant work
**When to use**: control-to-data-plane propagation.
**How**: periodically dump all state, changed or not; pre-allocate slots for the maximum.
**Trade-offs**: more work than change-only, but predictable and self-healing. (Ch 28)

## Test-double ladder and contract tests
**When to use**: writing tests against dependencies.
**How**: real implementation, then fake, then stub or mock; back mocks with contract tests the dependency replays.
**Trade-offs**: weaker doubles, less confidence. (Ch 29)

## Staged rollout with bake time
**When to use**: every release, including config.
**How**: review, build, pre-production, canary, then incremental, low-traffic region first; gate steps on health of the service and neighbors, with bake time; auto-rollback.
**Trade-offs**: safety versus time to production. (Ch 30)

## Prepare, activate, cleanup
**When to use**: backward-incompatible changes such as message formats.
**How**: consumer reads both formats; producer switches; consumer drops the old one later. Run an upgrade-downgrade test.
**Trade-offs**: three releases instead of one. (Ch 30)

## Burn-rate alerting
**When to use**: alerting on SLOs.
**How**: alert on budget consumed per window elapsed; below 2 ticket, over 10 page.
**Trade-offs**: precision versus recall. (Ch 31)

## Wide event per work unit
**When to use**: logging requests or consumed messages.
**How**: one structured, sanitized event per work unit with timings, downstream statuses and the request or message ID; dynamic log levels; sample failures more.
**Trade-offs**: costly ingestion and storage. (Ch 32)

## Feature toggle
**When to use**: releasing features or A/B tests.
**How**: ship disabled behind dynamic config, enable for a fraction, then all.
**Trade-offs**: rebuild components built from changed settings. (Ch 33)
