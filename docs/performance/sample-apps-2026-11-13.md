# The sample apps under load, and sharing one batch object (2026-11-13)

What the library costs inside the four sample apps, each operation on its own and the whole flow, measured with the new
harness `benchmarks/Outbox.SampleApps`. Then the owner's question: can the app and the outbox share one batch object to
go faster?

Every number here is a **lead from one host**, not a finding. The host is small and everything shares it; no gate can
be decided from it ([benchmark-rules.md](benchmark-rules.md); then the earlier benchmark rules file, deleted in `c685dd8`).

## Setup

- **Host:** a cloud VM, 2 vCPU, 3 GB RAM, Linux 6.12, .NET 10. PostgreSQL 17.11 and RabbitMQ 4.4 from
  `samples/compose.yml` (stock settings, `fsync` and `synchronous_commit` on) in Docker on the same host. The four apps
  and the load generator run there too. A design workflow of read-only agents ran on the host during the measurement.
- **Build:** `samples/minimal-app` at `7cc7572` plus the harness and two sample changes (raw telemetry recording behind
  an environment variable; the capture response returns the event id).
- **Run:** `benchmarks/Outbox.SampleApps/run.sh` with defaults: an unreported warmup of every operation, then 3 rounds
  of 20 s phases. 36,497 requests, 42,032 events, none lost, no HTTP errors. Run folder `results/20261113-110816`
  (git-ignored).
- **Cells:** the median over the 3 rounds of each round's percentile, with the range over rounds in brackets. 3 rounds
  is below the 5 the rules ask for.

## Floors (no sample code)

| Floor | p50 | p95 | p99 |
|---|---|---|---|
| One autocommitted single-row INSERT (WAL flush) | 0.41 | 1.12 | 3.22 |
| One persistent 200 B publish with its confirm | 0.64 | 3.24 | 6.44 |

## Each operation, as a client sees it (ms)

| Operation | Rate | p50 | p95 | p99 |
|---|---|---|---|---|
| `POST /orders` (EF interceptor) | 20/s | 3.9 [3.9–4.0] | 6.2 [5.9–6.6] | 8.8 [7.8–11.4] |
| `POST /orders` | 100/s | 3.9 [3.5–7.5] | 9.8 [8.2–70.5] | 14.3 [12.8–350.8] |
| `POST /orders` | closed, 8 clients: 292/s [245–314] | 25.7 [23.8–29.1] | 52.4 [49.7–67.2] | 66.6 [63.7–85.9] |
| `POST /orders/bulk`, 10 orders, one transaction | 10/s | 5.7 [5.7–5.8] | 10.6 [8.5–11.5] | 13.2 [11.9–17.4] |
| `POST /orders/{id}/cancel` (explicit EF unit of work) | 50/s | 5.1 [5.0–5.2] | 9.5 [8.4–10.5] | 16.1 [11.0–16.4] |
| `POST /payments/{id}/capture` (Npgsql unit of work) | 50/s | 3.4 [3.4–3.6] | 6.4 [6.3–15.2] | 11.9 [9.5–27.6] |

The 100/s range comes from one round (round 3) with a stall of about 0.65 s that every app saw at the same moment
(billing's `read_duration` max 126 ms and the worker's `save_duration` max 96 ms fall in the same phase). It is a host
event, not attributed.

## Each delivery stage, per event (ms, p50 / p99)

| Phase | Event | enqueued→published | enqueued→shipping received | enqueued→billing received | request→shipping received |
|---|---|---|---|---|---|
| place 20/s | OrderPlaced | 9.0 / 18.7 | 8.2 / 14.8 | 7.6 / 15.3 | 8.6 / 15.9 |
| place 100/s | OrderPlaced | 8.7 / 36.3 | 7.8 / 31.9 | 7.3 / 30.3 | 8.2 / 32.9 |
| place closed x8 | OrderPlaced | 75.8 / 168.9 | 67.1 / 137.5 | 64.5 / 137.6 | 68.1 / 138.4 |
| bulk 10 | OrderPlaced | 20.0 / 40.5 | 15.6 / 36.2 | 14.7 / 33.4 | 16.1 / 36.8 |
| cancel 50/s | OrderCancelled | 7.4 / 21.9 | 7.1 / 21.1 | – | 8.9 / 26.6 |
| capture 50/s | PaymentCaptured | – | 6.1 / 15.0 | – | 7.2 / 18.4 |

`enqueued` is the event id's UUIDv7 time (made before the producer's commit, 1 ms resolution). `published` is the
worker's `processed_on_utc`. `received` is the consumer's inbox marker time. A consumer usually starts before the
worker's save commits, which is why "received" comes before "published".

**The whole flow per order** (place, billing holds the payment, capture, shipping marks it paid), at 10 orders/s:
p50 **32.6 ms** [32.3–33.9], p95 42.4, p99 54.5. Of that:
- placing: 5.9 ms;
- until billing holds the payment: 10.9 ms;
- capturing: 2.9 ms;
- until shipping marks the shipment paid: 13.0 ms.

The two waits are observed by a 5 ms database poll, so each is late by up to about 5 ms.

## Inside the library (ms, p50 / p99)

At 20 orders/s nearly every dispatch batch holds one message.

| | Orders.Worker (RabbitMQ) | Billing (MassTransit, Split, DeleteMessage) |
|---|---|---|
| read (includes empty polls) | 0.55 / 2.93 | 1.16 / 5.51 (capture phase) |
| publish | 3.32 / 8.94 | 2.94 / 11.20 |
| save | 2.07 / 5.94 | 1.55 / 6.99 |
| whole dispatch transaction | 6.08 / 14.37 | 5.52 / 19.87 |
| message age at publish | 10 / 21 | 7 / 38 |
| inbox handler, per delivery | shipping (EF) 1.85 / 6.10 | billing (Npgsql) 1.79 / 5.58 |

Where `enqueued→published` (about 9 ms) goes for one order:
- the worker's transaction, about 6 ms: read 0.55, publish 3.3, save 2.1;
- the rest, about 3 ms: the producer's commit after the id was made, the NOTIFY to the other process, and the wakeup.

The read is about 6% of it.

Two gaps to the floors are leads for profiling, not findings:
- **Publish is about 5x the broker floor.** 3.3 ms per one-message batch against 0.64 ms for one publish with its confirm.
  The publish duration also covers the dispatcher's window and the sample's `FaultInjectingPublisher` wrapper.
- **Save is about 5x a single-row commit.** 2.1 ms against 0.41 ms. The save is an UPDATE and a COMMIT in one round trip.

## CPU per event (ms, median of rounds)

| Phase (all at 100 orders/s) | API | worker | billing | shipping | whole host |
|---|---|---|---|---|---|
| one order per request | 2.17 | 1.14 | 1.61 | 1.84 | 15.96 |
| 10 orders per request, one transaction | 0.33 | 0.20 | 0.61 | 0.80 | 7.50 |

At the same order rate, writing 10 orders per transaction used **0.74 host cores against 1.57**. The producer and the
dispatcher cost 6–7x less per order, because the worker then dispatches batches of 10 (600 batches for 6,000 events).

The consumers still handle one message per transaction, yet cost 2–3x less per message. That part is probably fewer
thread wakeups per message (the messages arrive ten at a time), not less work; it is not profiled.

What batching costs: delivery takes about twice as long (enqueued→shipping p50 15.6 against 7.8 ms), because ten
events wait for one batch and then queue at the consumers (inbox handler 7 ms against 2 ms).

Under closed-loop load the host saturates at about 290 orders/s with 1.97 of 2 cores busy. The four apps use about 0.76
of those cores; PostgreSQL, RabbitMQ and the generator use the rest. The capacity is this host's, not the library's.

## Sharing one batch object

Five read-only agents mapped the write path, the dispatch batch, the inbox, the history of the removed committed-memory
handoff, and the harnesses. Three designed from different angles. Two judges scored the designs, one for correctness
and one for performance realism. Their verdict, checked against the run above:

**What it can mean.**
- **A, writer to dispatcher in one process:** the producer's serialized slab becomes the dispatcher's
  `OutboxMessageBatch`, so the rows are not read back. Only Billing writes and dispatches in one process.
- **B, one pooled write batch per transaction:** the app's adds go straight into the arrays one `UNNEST` insert sends,
  with no `byte[]` and no `OutboxMessageEntity` per message.
- **C, the event object to the publisher:** MassTransit's publisher would skip its decode.
- **D, one transaction for the inbox and the outbox writes.**

**Recommendation: do not build a shared batch object now.** The sharing that pays is already there: a request that
writes many events in one transaction becomes one dispatch batch through the table. That is the bulk row above, half the
host CPU per order.

What an in-memory handoff (A) could still remove is the read: 0.55 ms of about 9 ms (worker), about 1.2 ms in Billing.
Under row-lock dispatch a handed batch must still lock its rows by id, so even that saving is partial. The removed
prototype, which skipped the claim entirely, made single-message P95 worse (4.75/4.85 against 3.89/3.80 ms) and left
messages behind a 5-minute lease after a crash.

**Rejected, with the reason:**
- **The committed-memory handoff with leases (`85915fd`, removed in `b1c94aa`).** Its safety rested on lease columns and
  token fencing that row-lock dispatch removed, and its P95 was worse.
- **Commit-and-claim (the write batch locked in the producer's COMMIT round trip, Billing only).** It is the only option
  that removes a round trip. But it is a large change to both layouts for at most about 1–3 ms p50 on one endpoint. It
  puts claim work back on the request path, where the last P95 regression appeared, and it holds business-pool
  connections and row locks while publishing.
- **B through the EF interceptor (INSERT;COMMIT in `SavedChangesAsync`).** It is a correctness flaw. If the commit fails
  after EF has accepted the changes, the interceptor releases its claims (`OutboxSaveChangesInterceptor.cs:262-268`). A
  retry on the same context could then commit the event without its business change. B elsewhere moves no latency;
  round trips stay the same.
- **C.** It saves microseconds against a publish of about 3 ms, and it keeps the producer's objects alive past the commit.
- **D.** It is worth doing for atomicity (an inbox handler that also writes outbox messages), as its own API. It is not a
  speedup.

**What to measure instead, all configuration, each an arm of this harness on a quiet host:**
1. `CommitWithInsert` on Billing's capture. It is not set today. It saves one round trip per commit. The docs hold
   correctness evidence for it (`next-ideas-2026-11-04.md`, section 3), not a measured speedup. On localhost a round
   trip is small, so expect little here, and more with network delay.
2. `AddPooledDbContextFactory` against `AddDbContextFactory` in Orders.Api and Shipping. Compare CPU per event and the
   inbox handler duration.
3. Producer batching made visible in the samples: the bulk endpoint already shows it. A consumer that handles a batch
   of deliveries in one inbox transaction is the matching lever on the consumer side. It is untested, and it needs its
   own design for poison messages and partial failure.

**If the handoff is ever revisited:** the probe comes first. Join `read_duration` plus the commit-to-read gap against
`publish_duration` per Billing batch. Then compare the Split read with an id-only claim in pgbench, at N = 1, 10 and 100.
Build nothing unless the claim beats the read by at least 0.5 ms p50 at N ≤ 10 and the capture P95 does not rise. If it
is built, it sits behind an option that is off by default; the off row is the control.

## Verified on the way

- Each outbox row written through EF comes back with `RETURNING retry_count`. The save sends one command with every
  INSERT, so this is one extra result row per event, not an extra round trip. EF command logging of `POST /orders` and
  `POST /orders/bulk` shows it. Removed after this run (`ValueGeneratedNever()` on the mapping; see the
  [release notes](release-notes.md)), so every number on this page was measured with the read-back in place.
- The harness's first run warmed only `POST /orders`, so the first capture paid for MassTransit's topology deployment
  (217 ms p95 on publish). The harness now warms every operation. Numbers quoted from that shakedown run are cold-start
  numbers.

## Not measured

- Nothing on a quiet host. Nothing interleaved A/B.
- No profiles: where the 3.3 ms publish and the 2.1 ms save go is not attributed.
- No network delay between the apps, the database and the broker.
- No replicated broker, no sustained run, no failure injection.
- Consumers stay at the samples' defaults (MassTransit prefetch and concurrency).
