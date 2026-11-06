# Review of the supplied outbox performance articles
Reviewed against Outbox main `3419ffb` on 2026-11-04. These articles provide engineering ideas, not measurements of this library.

## Milan Jovanović: Scaling the Outbox Pattern
Source: https://milanjovanovic.tech/blog/scaling-the-outbox-pattern

Useful: measure query/publish/update separately; batch database writes; avoid serial confirm round trips; bound and measure worker concurrency. Existing `IOutboxStore` already performs atomic claim/read and batched completion/retry; direct RabbitMQ uses persistent mandatory confirmed publishing.

Do not copy the payload-covering index. Included columns count toward PostgreSQL B-tree tuple limits, which the author also explicitly warns about. Arbitrary large, incompressible payloads already caused this library's earlier index defect. The default claiming UPDATE and FOR UPDATE also require heap access, so an index-only SELECT demonstration is not evidence of a gain for this path. Keep the narrow partial pending index.

The article explicitly says ConfigureBatchPublish was deprecated in MassTransit.RabbitMQ 8.3.2 with RabbitMQ.Client 7; our MassTransit 8.5.7 already uses that generation. Do not introduce the obsolete configuration.

The sample marks failures processed with an error. That differs from our retry/dead-letter contract. It launches every publish in the selected batch at once and holds a transaction across broker I/O; retain our explicit publication limit and leased dispatcher instead.

32,500 messages/s is its short workload result; 2.8 billion/day is extrapolation, not a sustained-load demonstration. The separate no-confirm experiment changes reliability, and the author explicitly advises against it. An inbox that only deduplicates does not reorder messages.

## eragoo: RabbitMQ publishing strategies
Source: https://dev.to/eragoo/outbox-pattern-rabbitmq-publishing-strategies-for-high-performance-systems-3haf

Useful: reuse a bounded channel set, allow several confirmed sends in flight, observe pending confirms and broker/channel pressure, and retain consumer idempotency.

The claim that synchronous batch confirms put broker publication and the SQL update in one atomic transaction is false. A broker can confirm a publish and the SQL transaction can fail afterward; retry then duplicates the message. SQL rollback cannot undo a broker send. Async confirms do not inherently weaken at-least-once delivery when rows stay durable until confirmation and leases/deadlines provide recovery. Our dispatcher follows that approach.

A confirm acknowledges broker acceptance; it does not acknowledge consumer processing. Unroutable messages also require mandatory publishing and return handling. Our direct adapter enables both mandatory routing and tracked confirms.

The article's channel cache settings and invoke API are Spring AMQP mechanisms, not RabbitMQ.Client .NET configuration. Its throughput figures cannot select this library's channel count. Benchmark the actual .NET client with confirms enabled.

## M. S. Dousti: PostgreSQL Outbox Revamped, part 1
Source: https://dev.to/msdousti/postgresql-outbox-pattern-revamped-part-1-3lai

Useful: match a partial index to eligibility and ordering; cap batch size; isolate poison messages; inspect query plans, dead tuples, visibility-map effects and database maintenance under churn. Our pending index excludes permanently failed messages and stores no payload.

Identity IDs remove application clock skew but do not establish transaction commit order: sequence values are allocated before commit and transactions can commit in a different order or roll back. Neither our UUID/timestamp ordering nor a bigint identity provides strict cross-worker ordering. Per-aggregate ordering needs an explicit contract.

The proposed pending/published partition design is a separate schema option, not a safe drop-in migration. It drops the parent primary-key guarantee, updates move rows between partitions, and dead letters with processed_on_utc=NULL would remain in the hot partition. Lease/retry columns are also frequently updated here. TRUNCATE of the published partition does not preserve our seven-day processed retention.

The examples use UNLOGGED tables for demonstrations and say to use logged tables in production. Do not compare those timings directly against our durable writes.

Vacuum can remove dead index entries and make space reusable. It generally does not compact a B-tree to its minimum file size; this differs from saying it only marks entries invalid.

## M. S. Dousti: PostgreSQL Outbox Revamped, part 2
Source: https://dev.to/msdousti/postgresql-outbox-pattern-revamped-part-2-1cbf

Useful: staged migration plans, matching CHECK constraints before attaching partitions, per-table autovacuum tuning, and evidence-based concurrent reindexing.

An empty old table is not sufficient to permanently switch readers during a rolling deployment while old-version writers may still insert into it. Establish that old writers have stopped or keep draining both tables.

Concurrent index/reindex commands must be scheduled outside transaction-wrapped migration scripts. NOT VALID avoids an initial full validation scan but does not make the ADD CONSTRAINT or ATTACH commands lock-free. Budget brief DDL locks and validate separately.

Tune maintenance from observed dead tuples, WAL, waits and latency. The article's 100,000-row thresholds are workload examples. Insert-only tables can still benefit from visibility-map maintenance as well as freezing. Bloat estimates are estimates; schedule reindexing based on measured impact rather than treating an empty but reusable index as an urgent failure.

## Changes to the ongoing performance work
1. Retain persistent, mandatory publisher confirms for every candidate.
2. Sweep batch size, channel count and total publication concurrency independently; measure CPU, allocated bytes, p50/p95/p99 latency and database stage times.
3. Preserve token fencing and broker-I/O/database lifetime separation in the bounded overlapping-batch mode.
4. Validate publish-after-commit crash recovery and queue saturation; durable leased rows remain the source of truth.
5. Add versioned optional MessagePack/LZ4; benchmark the real decoder and repetitive versus random payloads.
6. Evaluate CommandPool at source-pinned current main as a candidate, with automatic replay of uncertain writes disabled. Its current API still owns autocommit connections and rejects ambient business transactions.
7. Treat partitioning, retention redesign and autovacuum guidance as a separately measured sustained-load project; no automatic schema change from these articles.
