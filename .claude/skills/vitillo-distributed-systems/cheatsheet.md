# Cheatsheet: Understanding Distributed Systems

## Decision rules
| Symptom or situation | Action | Why | Ch |
|---|---|---|---|
| 4xx response | Fail, no retry | Fails the same way again | 5 |
| 5xx or timeout | Retry with capped backoff and jitter, only if idempotent | The request may already have run | 5, 27 |
| POST must be retry-safe | Store idempotency key with the effect in one transaction; replay first response | Key without effect makes retries silent no-ops | 5 |
| DB change must reach another system | Outbox row in the same transaction; relay deletes after ack | Dual write diverges on crash | 13 |
| Multi-service work needs undo | Saga: compensations, checkpointed state machine | 2PC blocks | 13 |
| Message keeps failing | Dead-letter at a delivery cap, replay after fix | Endless retries waste capacity; deleting loses data | 23 |
| Message age at first read rising | Treat as backlog: degraded mode | Drain time grows with backlog | 23 |
| Leader writes shared state | Condition writes on a version number | Paused holder writes after lease expiry | 9 |
| Most health checks fail | Ignore checks, keep pool | Bad check would empty the pool | 18 |
| Origin, control plane or limiter store down | Serve last known value | Static stability | 4, 22, 28 |
| Dependency stays down | Open circuit, degrade gracefully | Retries spread slowness | 27 |
| Deep call chain | Retry at one level only | Retries multiply | 27 |
| Server at capacity | In-flight counter, 503 above threshold | Overload halts the server | 28 |
| Tenant input crashes servers | Bulkheads, shuffle sharding, cells | Replicas fail identically | 26 |
| Incident | Mitigate first, root-cause second | Budget burns meanwhile | 31 |

## Choices
| Choice | First when | Second when | Ch |
|---|---|---|---|
| Range vs hash partitioning | Ordered scans | Even spread | 16 |
| Chain replication vs Raft | Read-heavy, linearizable | Slow replica must not stall writes | 10 |
| 2PL vs OCC | Conflict-heavy | Rare conflicts, short transactions | 12 |
| Linearizable vs eventual | Correctness depends on it | Staleness harmless | 10 |
| LWW vs MV register | Losing a concurrent update is fine | Both updates matter | 11 |
| Local vs external cache | Few clients | Many clients overload origin | 20 |
| L4 vs L7 balancer | Throughput, DDoS | TLS termination, per-request routing | 18 |
| Opaque vs JWT token | Fast revocation | No auth call per request | 21 |
| Monolith vs microservices | One team | Many teams | 21 |
| Deploy-time vs run-time config | Rare changes | Fast operator changes | 33 |

## Formulas and thresholds
- Downtime per day: 99% 14.40 min, 99.9% 1.44 min, 99.99% 8.64 s (Ch 1).
- Bandwidth = WinSize / RTT; TLS 1.3 handshake one round trip, 1.2 two (Ch 2, 3).
- Raft: 2f+1 tolerate f failures; chain tolerates N − 1 (Ch 10).
- W + R > N for reads to see the latest write (Ch 11).
- Consistent hashing moves about K/N keys; `mod N` moves most (Ch 16).
- Pool availability = 1 − product of failure rates: two 99% give 99.99% (Ch 18).
- Hard dependencies multiply: 99.99% x 99% = 98.99% (Ch 22).
- Shuffle sharding: n!/(r!(n−r)!); 6 instances, size 2 → 15 (Ch 26).
- `delay = random(0, min(cap, initial-backoff * 2^attempt))` (Ch 27).
- Timeout percentile = 1 − false-timeout rate: 0.1% → 99.9th (Ch 27).
- Rate limiter: two counters per API key (Ch 28).
- Burn rate over 30 days: 2 exhausts in 15 days; below 2 ticket, over 10 page (Ch 31).
- Little's Law: 10K rps x 200 ms = 2K threads (Ch 31).
- PostgreSQL default isolation: read committed (Ch 12).

## Never
- Dual-write to two stores (Ch 13, 29).
- Delete before acknowledgment or processing (Ch 13, 23).
- Assume exactly-once delivery (Ch 23).
- Call the network without a timeout (Ch 27).
- Order cross-node events by wall clock (Ch 8).
- Trust a lease alone for mutual exclusion (Ch 9).
- Partition by date (Ch 16).
- Ship config outside the pipeline (Ch 30).
- Report latency as an average (Ch 31).
