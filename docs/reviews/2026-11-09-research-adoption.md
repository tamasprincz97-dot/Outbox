# Research adoption review (2026-11-09)

What Princz.Outbox took from the outbox/inbox research (`Research/outbox-inbox`: SUMMARY, LIBRARY-DESIGN, GUIDANCE, IDEAS-TO-COPY, EXPERIMENTS, LIBRARIES-INSPECTED, and the 174 source notes), and what is still worth planning.

Method: three agents classified 127 research ideas against the code; three more tried to refute every "adopted" or "rejected" claim and corrected the wrong ones; four reviewed the open items through the skills postgresql-best-practices, supabase-postgres-best-practices, postgresql-table-design, postgresql-optimization, postgres-patterns, messaging, rabbitmq-expert, rabbitmq-development and engineering:architecture; eight read every source note for findings the summary docs dropped or misstated (101 findings). Every row, with file:line evidence, is in the [appendix](2026-11-09-research-adoption-appendix.md).

Research cards are `research E<n>` / `research C<n>`; the repo's own experiments (docs/performance/experiments-2026-11-08.md) are `repo E<n>`.

## 1. Scorecard

| Status | Count | Meaning |
|---|---|---|
| Adopted | 32 | As the research recommends |
| Adopted differently | 34 | Same goal, another mechanism |
| Measured and rejected | 8 | A repo experiment decided against it |
| Partial | 22 | Started, or only documented |
| Not adopted | 26 | Open |
| Out of scope | 5 | Other databases and transports |

## 2. Adopted

**Claim and storage**
- Set-wise `SKIP LOCKED` claim, never a sequence cursor. The claim is a plain `SELECT … LIMIT … FOR NO KEY UPDATE SKIP LOCKED`, so the research's "IN-subquery can exceed LIMIT" bug cannot happen (the claim writes nothing).
- Two claim lanes (fresh and due) over their own partial indexes, instead of the research's alternating claim. Repo E1 showed the single claim fell to 3.3k msg/s at 200k waiting retries.
- Retries in one `unnest` UPDATE with per-row backoff; outcome save and COMMIT in one round trip with a count guard.
- Write path in the caller's transaction: `NpgsqlBatch`, array insert or binary COPY with `ReadOnlyMemory<byte>` parameters. COPY with `Write<ReadOnlyMemory<byte>>` works and is tested (the research listed it as unverified).
- Bounded batched cleanup with a `MATERIALIZED` CTE, and retention that never removes pending rows.
- Inbox insert in the handler's transaction with `ON CONFLICT DO NOTHING`; the Redis pre-check (a dual write) is gone.

**Relay and RabbitMQ**
- Publisher confirms correlated without client tracking, many in flight; `mandatory` with returns surfaced; no AMQP transactions, no AMQP 1.0.
- Per-message publish results, circuit breaker on broker outage (C4), poison isolation and dead letters (C15), version gate for unknown type ids.
- No `NOTIFY` on the commit path; a one-slot coalescing wake-up channel.
- Oldest-pending age as the main gauge; the message id reused as broker message id and inbox key.
- Two connection modes (Pooled default, Lanes opt-in; repo E10).

**Payload and allocation**
- Serialize once at enqueue; the read path streams each payload into a pooled batch slab (`GetStream`, adopted differently from the research's `GetBytes`).
- Compression only above a threshold, BenchmarkDotNet and allocation tests from the start.

**Diagnostics**: pg_stat_statements, pgstattuple/pgstatindex and pg_walinspect in every harness; pg_stat_monitor, HypoPG and pg_hint_plan in the diagnostics image.

## 3. Measured and rejected (keep rejected unless new data)

| Idea | Why not (repo evidence) |
|---|---|
| Short claim transaction + lease, never hold the transaction during publish (GUIDANCE rule 1) | The held row lock was 8-24% faster at batch 1 with ~35% less WAL for small payloads. Repo E2 300 s: horizon pinned at most one PublishBatchTimeout (~6,000 xids), dead tuples bounded, 21 duplicates per stall. **Not settled**: repo E11 (lease vs held vs held + stall) is planned and decides it |
| Hot/cold table split | Repo E9: completion WAL fell to ~427 B at every size and dead tuples 7-40x, but insert WAL rose ~200 B, claim buffers doubled (403 vs ~190) and end-to-end WAL was a wash. Only 2 reps. Being re-measured as repo E12 with the new tooling |
| INCLUDE / covering claim index | Repo E9 Part A: no index-only scan under a row lock |
| COPY above a fixed row count | No universal crossover across 258 samples |
| STORAGE EXTERNAL / column lz4 | Would switch off pglz on the default uncompressed JSON (2,756 to 1,296 B); MessagePack+LZ4 stored larger. Column lz4 alone was not measured |
| Fast-path publish after commit | The committed-memory handoff made p95 worse (4.75/4.85 vs 3.89/3.80 ms) and added duplicates |

## 4. What the summary docs got wrong or dropped (source sweep)

High importance:
1. **Repo E7's NOTIFY prototype is a trigger in the producer's transaction**, the exact anti-pattern the sources warn about (one instance-wide lock per commit, held through fsync). E7 measured it at 1 msg/s, where the cost cannot show. If it ships: one `pg_notify` per batch, after commit, from the dispatcher side.
2. **A foreign long transaction while dispatch keeps claiming** (the Brandur/PlanetScale death spiral) has not been tested. Repo E2 covered only our own stall, during which dispatch stops claiming. PlanetScale shows SKIP LOCKED does not save you.
3. **Partitioning the inbox by time breaks the uniqueness dedup relies on**, unless the partition key is in the key.
4. **Inbox size is not "cheap"** at msg/s x a 30-day window.
5. **Quorum queues**: the throughput gain from more confirms in flight needed raised broker flow-control credits, and the default delivery limit of 20 silently drops messages unless a DLX is set. Our publish-window default was measured on a classic queue.
6. **Version gate** should filter unknown types in the claim query; reading and skipping them can loop on a full batch of unknown types.

Also: horizon sources beyond `pg_stat_activity` (standby feedback, slots, prepared transactions; moving reports to a replica does not help with `hot_standby_feedback`); timeouts do not catch overlapping medium queries, so alert on horizon age; the 32.5k msg/s reference figure came mostly from a MassTransit batch publish that no longer exists; trace context is not stored or propagated although the design docs assume it; the inbox holds a pooled connection and open transaction for the whole handler.

## 5. What to plan next

Ordered by value for cost. "Decide by" names the measurement that must come first.

| # | Item | Cost | Decide by |
|---|---|---|---|
| 1 | **Repo E11: lease claim vs held claim.** Settles GUIDANCE rule 1 and with it fencing, heartbeats and ack-retry, which are only needed under a lease. Adopt or reject them as one package | L | E11 itself |
| 2 | **Repo E12: split-table layout as an optional storage, behind a switchable storage seam** (in progress), with the toast_tuple_target=128 arm left over from E9 | L | E12 |
| 3 | Restore a green allocation contract: the red `WarmSequentialDispatch_AllocatesOnlyItsTimeLimits`, plus attribution | M | attribution trace |
| 4 | Hygiene batch: drop unused Polly.Core; non-UTC session test (C6); DB clock for retention cutoffs; `lock_timeout` for DDL on the outbox tables; server-side `statement_timeout` / `transaction_timeout` for dispatch sessions in `UseOutboxDispatchSettings` | S | none |
| 5 | Monitoring docs: alert thresholds from repo E2, horizon from replicas/slots/prepared transactions, `log_lock_waits`, pooler (PgBouncer) guidance | S | none |
| 6 | Version gate inside the claim query | S | none |
| 7 | Consumer-side topology docs: quorum queues, DLX, delivery limit, prefetch; pause dispatch on `connection.blocked` | S | none |
| 8 | Repo E1 on the shipped two-lane design (never measured as shipped) | M | E1 rerun |
| 9 | Foreign-long-transaction run (research profile H / C5) in UPDATE and delete-on-complete modes | M | new run |
| 10 | Repo E5 rerun, 1-2 h sustained: gates any autovacuum reloptions, DeleteOnComplete as default, and partition retention | M | E5 rerun |
| 11 | Publish window on a 3-node quorum cluster and a remote broker/DB before fixing ConcurrentBatches and parallelism defaults | M | E3/E10 remote arms |
| 12 | Inbox: pluggable dedup key (business key), then payload hash with dead-letter on mismatch (C19); retention that covers DLQ resubmits | M | none |
| 13 | NOTIFY wake-up, opt-in, one per batch after commit, only after measuring commit throughput under 16 writers | M | E7 high-load arm |
| 14 | One ActivitySource span per batch now; traceparent column and header later | S | B/msg check |
| 15 | C3 chaos test (DB down during save, duplicates counted) and C10 pool-counter soak | M | the tests |
| 16 | 2.0 package split: direct RabbitMQ publisher as default, MassTransit outbox and inbox as an adapter (v8 support ends 2026-12-31) | L | none |

## 6. Do not adopt

- Ring-table TRUNCATE rotation and leader election: they need a leader, and every library job is already safe to run concurrently through SKIP LOCKED.
- Append-only cursor store: commit-order hazard and gap bookkeeping.
- CDC (`pg_logical_emit_message`): needs failover slots and a second dispatch architecture; a separate track if ever.
- Shards: repo E10 reached ~40k msg/s on one index; revisit only if skipped rows per claim grow at high ConcurrentBatches.
- Multi-transport abstractions (TransportCapabilities, IAckSink, OutboundMessage, IPool<T>, per-row format ids, a source-generated registry): one transport and one pool implementation make them abstractions without a second user.
- RabbitMQ.Client 7.3 bodyOwner: beta with an open leak; dispatch already allocates ~0.02x the payload.
- Zstd as default and dictionaries: pglz already compresses JSON well; LZ4 lost on throughput.
- Scheduled `REINDEX CONCURRENTLY` of the claim indexes: not needed without a measured problem.
