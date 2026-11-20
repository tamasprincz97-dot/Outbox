# Session Log: 09-11-2026 09:40 - retry-lanes-research-handover

## Quick Reference (for AI scanning)
**Confidence keywords:** Princz.Outbox, Outbox-alloc, perf/dispatch-allocations, 1189479, transactional outbox, inbox, PostgreSQL 17, Npgsql 10, RabbitMQ.Client 7, MassTransit, row-lock dispatch, FOR UPDATE SKIP LOCKED, FOR NO KEY UPDATE, index-only scan, INCLUDE covering index, Milan Jovanovic, partial index, retry index, two-stream claim, separate retry lane, starvation, NpgsqlPooledOutboxStore, NpgsqlLaneOutboxStore, UseOutboxDispatchSettings, No Reset On Close, Enlist, OutboxEvent, ByteAether ULID, OutboxMessageId, PublishAloneAsync, OutboxPublishNotSentException, outbox.oldest_pending_age, outbox.unknown_type, MessagePack plain default, LZ4, BenchmarkDotNet, experiments E1-E9, broker stall, xmin, VACUUM, delete-on-complete, LISTEN/NOTIFY, TOAST, pg_walinspect, research corpus, IQR, DEV-1009, workflow, review
**Projects:** Outbox (C:\Users\tamas\source\repos\Outbox), worktree Outbox-alloc (C:\Users\tamas\source\repos\Outbox-alloc), IQR (mentioned only)
**Outcome:** Large performance/correctness overhaul committed as 1189479; experiments E1-E8 run, E1 retry-claim redesign measured (two-stream and separate retry lane both fix a 7x slowdown and starvation); E9 (INCLUDE payload, column split, payload sizes) running; detailed handover written.

## Primary handover document
**Read `C:\Users\tamas\source\repos\Outbox-alloc\docs\handover-2026-11-09.md` first.** It contains the full state, architecture, every measurement, ranked ideas, concrete next steps, and pitfalls. This log only summarizes.

## Decisions Made
- Both dispatch connection modes kept as separate classes: `NpgsqlPooledOutboxStore` (default) and `NpgsqlLaneOutboxStore` (opt-in; reads 24-30 % faster); matter closed by the owner.
- One message id end to end (`OutboxMessageId` = row id = transport id = inbox key); `OutboxEvent` base record generates ByteAether ULIDs.
- Breaking changes allowed: Redis inbox layer and every `[Obsolete]` API deleted.
- MessagePack plain by default; LZ4 opt-in (high-entropy payloads slower compressed).
- Default publish parallelism 16 (E3: 2x over 4 at similar p99) — uncommitted.
- Adopt `No Reset On Close=true` and `Enlist=false` via an opt-in helper `UseOutboxDispatchSettings(concurrentBatches, mode)` (+ min/max pool, keepalive, app name, no multiplexing).
- Owner chose to build the "separate tracks" (partitions, inbox uuid, pool swap, Kafka, NATS, SQL Server, CDC, zstd, bodyOwner) as separate worktree sessions despite reviews advising deferral.
- E1 coalesce index rejected (starves due retries); retry claim redesign: owner prefers a separate retry process/lane (measured equal to two-stream on throughput, better isolation).
- Commit-claim-before-publish (lease design) NOT adopted; E2 stall decision pending the 300 s run.

## Key Learnings
- Any row lock adds a junk `ctid` (preptlist.c) and `check_index_only` (indxpath.c) then rules out index-only scans; Jovanović's 0 heap fetches were measured without `FOR UPDATE` on a static, vacuumed table whose baseline had no index.
- Index-only scans only help on all-visible pages; a busy outbox's pending rows are never all-visible.
- Index tuple size limit applies after inline compression; 8 KB payload needed 8240 B > 8191 B max.
- Current claim scans every retry-waiting row: 200k waiting → 3.2k msg/s, read p99 62 ms; under a retry burst it starves fresh rows.
- `clock_timestamp()` in the claim filter prevents an index bound; use `statement_timestamp()`.
- Committed writes: strategies tie (WAL flush ~1 ms dominates); reads: held lane connection wins.
- E2: a stalled broker keeps the dispatch transaction open up to `PublishBatchTimeout`, blocking VACUUM database-wide.
- Npgsql 10: a prepared `NpgsqlBatch` cannot move between connections (26000); a multi-statement `NpgsqlCommand` with named parameters can.

## Solutions & Fixes
- Retry attribution: `IOutboxPublisher.PublishAloneAsync` + publisher-wide hold in `RabbitMqOutboxPublisher`; held-back sends throw `OutboxPublishNotSentException` and are released without a retry.
- Stale message lists fixed (read batch owns its list); empty reads return a shared empty batch; descriptor arrays capped.
- `TestDataFactory` static-init order bug fixed (options declared before serializer).
- MessagePack scratch buffer: per-thread `ArrayBufferWriter` instead of internal `SequencePool.Rent`.
- E9 harness: TRUNCATE before creating index; failed trials skipped instead of aborting.

## Files Modified
See handover §0-§1. Committed in `1189479` (261 files). Uncommitted: `Princz.Outbox/Outbox/Options/OutboxOptions.cs` (parallelism 16), `Princz.Outbox.Test/TestCases/OutboxDispatcherContractTests.cs`, `README.md`, `docs/performance/options.md`, `docs/performance/release-notes.md`, `docs/performance/experiments-2026-11-08.md`, `docs/superpowers/plans/2026-11-08-merged-backlog.md`, `benchmarks/Experiments/e1-retry-index/**` (arms twostream/separate/twostream+1, results), `benchmarks/Experiments/e2-broker-stall/Program.cs`, `benchmarks/Experiments/e9-include-split-size/**` (new), `docs/handover-2026-11-09.md` (new).

## Setup & Config
- Commit: `git -c user.name="Tamas Princz" -c user.email="tamas.princz3@gmail.com" commit`, explicit paths, no AI attribution.
- Benchmark PostgreSQL `127.0.0.1:55432` (container `outbox-comparisons-pg`), RabbitMQ `outbox-comparisons-rabbit`; BDN DB `localhost:5432/outbox-mainflow-benchmark`.
- Build/test commands in handover §0.

## Pending Tasks
1. Read E9 results (`Outbox-alloc/benchmarks/Experiments/e9-include-split-size/results/summary.md`); rerun alone if missing.
2. Owner OK to commit the uncommitted work.
3. Implement the separate retry lane + two partial indexes + `FOR NO KEY UPDATE` in the library, with starvation tests.
4. E2 300 s run with budget; decide ownership model / stopgap.
5. E1 confirmatory (5 × 40 s); E10 pooled-vs-lane end to end; allocation attribution; E5/E6 reruns; opt-ins E4/E7; separate-track sessions; IQR fixes in the IQR repo.

## Errors & Workarounds
See handover §6 (BDN source edits mid-run, nested worktree, background runs dying with subagents, static init order, internal MessagePack API, CRLF/BOM edits, blocked `rm -rf`, E9 index crash).

## Key Exchanges
- Ported `fix/message-identity-and-simplification`, simplified via 4 review agents.
- Owner: "Go with A and also use ByteAether"; "Plain by default"; "Adopt PooledPreparedNoReset and PooledPreparedLaneConnection as separate classes … consider this matter closed"; "Breaking changes don't matter at all"; "Separate retry".
- Three external reviews pasted and merged into the backlog; E1 "clear win" claim corrected (coalesce starves retries).
- Owner questioned INCLUDE payload (Jovanović); fact-checked against article, PG docs and PG source; E9 built to measure.

## Custom Notes
Owner asked for a document another agent can continue from, detailed on what was explored, changed, best ideas, and next steps: `Outbox-alloc/docs/handover-2026-11-09.md`.

---

## Quick Resume Context
Work lives in `C:\Users\tamas\source\repos\Outbox-alloc` on `perf/dispatch-allocations` (HEAD `1189479`, plus uncommitted parallelism-16 and experiment harnesses). The next big change is a separate retry lane with two partial indexes (E1: 7x faster under mass failures, no starvation); first read the E9 results and run E2 300 s. Everything is in `docs/handover-2026-11-09.md`.

---

## Raw Session Log
The full conversation transcript is at:
`C:\Users\tamas\.claude\projects\C--Users-tamas-source-repos-Outbox\94edff88-4f7c-4688-87e7-53ff7f210a93.jsonl`
(the earlier part of this session, before compaction, is summarized in `08-11-2026-16_31-unpinned-command-pool-benchmarks.md`).
