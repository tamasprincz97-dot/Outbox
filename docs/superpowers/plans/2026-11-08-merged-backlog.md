# Merged backlog: reviews, research corpus and experiments (2026-11-08)

Sources merged here:
- the storage/limiter review (prepared-batch reuse, stale message lists, retry isolation, empty reads);
- the research-corpus evaluation (corpus vs. implementation, factual corrections, DEV-1009/1018 cross-checks);
- the exploration review (priorities after the November 7 plans and experiments E1-E4);
- `docs/reviews/2026-11-08-research-corpus-vs-code.md` and the experiment results in `benchmarks/Experiments/*/results`.

Status words: **done** (in the working tree, built and tested), **queued** (agreed, starts after the current experiment run), **experiment** (needs a measurement first), **decision** (needs the owner's call), **separate track** (owner chose to build it, outside this optimization effort), **dormant** (do not revive without new evidence).

## 0. Already done in the working tree

| Item | Evidence |
|---|---|
| Prepared `NpgsqlBatch` reuse across connections removed | `NpgsqlBatchBuffers` deleted; saves are one multi-statement `NpgsqlCommand`; `NpgsqlCommandReuseTests` moves commands A to B and asserts `26000` for a moved batch |
| Pooled retry value lists, no release closure, typed parameters | `NpgsqlOutboxCommands.cs` |
| One message id end to end; `OutboxEvent` base with ordered ByteAether ids | `OutboxEvent.cs`, `OutboxMessageIds.cs`, `MessageIdentityTests` |
| Empty ids rejected in code and by CHECK constraints | `OutboxEventId`, migration `RejectEmptyIds` |
| All-returned publish counts as an outage | `RabbitMqOutboxPublisher`, `SharedChannelDispatchTests` |
| Retention validated (> 0, inbox >= failed) | `OutboxOptionsValidatorTests` |
| Cleanup uses MATERIALIZED + `FOR UPDATE SKIP LOCKED` | `OutboxCleanupService` |
| `outbox.oldest_pending_age` gauge (cached, 5 s refresh) | `OutboxInstrumentation`, `OutboxOldestPendingAgeTests` |
| Redis inbox layer and every `[Obsolete]` API deleted | breaking, allowed |
| LZ4 chosen per payload (`lz4MinBytes`, default 1 KiB) | MessagePack serializer |
| Two store modes: `NpgsqlPooledOutboxStore` (default) and `NpgsqlLaneOutboxStore` | contract tests run against both |
| `UseOutboxDispatchSettings(concurrentBatches)` | min/max pool, No Reset On Close, Enlist=false, no multiplexing, keepalive, app name |

## 1. Correctness first (done in the working tree, 2026-11-08)

Status (one line each; details in the items below):
1. **done**: `RabbitMqOutboxPublisher.PublishAloneAsync` holds back every send, from all batches; a send held back to its deadline throws `OutboxPublishNotSentException` (released, no retry, not an outage); a host stop is never counted as an outage. Tests: `IsolatedRetry_IsNotChargedWhenAnotherBatchClosesTheSharedChannel`, `SendHeldBackUntilTheDeadline_ReportsNotSent`, `HeldBackMessages_AreReleasedWithoutARetryOrAnOutage`. Known ceiling (ponytail note): one channel close serializes the interrupted retries publisher-wide.
2. **done**: fresh per-batch owner over pooled arrays; `StaleMessageList_NeverReadsTheNextBatch` on all three store variants.
3. **done**: empty `SaveAsync` returns zero outcomes; empty reads return a shared empty batch and keep the lane (`EmptyRead_KeepsTheLane`).
4. **done**: descriptors above 1024 go back to the pool on reset (`OutboxMessageBatchTests`).
5. **done**: `ConcurrentBatches` capped at 16 (`MaxConcurrentBatches`); no `Task.Run` in the finite wave.
6. **done**: `Overlap(3)` gate replaces `InRange`; overlap test checks overlap and classification.
7. **done**: options, `options.md`, release notes and README now describe the publisher-wide hold, the cap and per-batch stall charging.
8. **done**: `outbox.unknown_type` counter, log once per type, alert guidance in the README; `Released` excludes those rows (documented).
9. **done**: README wire-contract rule; the test event has no `required` members.
10. **done**: `UseOutboxDispatchSettings(concurrentBatches, connections)`; Lanes sets `Minimum Pool Size=0`.


1. **Retry attribution across batches.** An isolated retry can be interrupted by another batch closing the shared channel; `when (!alone)` then charges the healthy message a retry and can dead-letter it. Preferred fix: publisher-wide isolation inside `RabbitMqOutboxPublisher`, held only during an interrupted retry; ordinary publishes stay uncapped. Alternative: accept and document the weaker semantics. Required test: batch A in an isolated retry, batch B closes the channel, repeated through retry exhaustion. Settle before raising `ConcurrentBatches` or parallelism.
2. **Stale message lists.** `OutboxMessageBatch.Lease()` resets the state to Live, so a captured reference reads the next batch. Fix: fresh owner per batch over pooled arrays (or a generation-checked view). Test the stale reference while the second batch is active.
3. **Empty reads.** Today they build and immediately dispose a read-batch owner and return it disposed. Decide: empty `SaveAsync` returns zero outcomes (recommended). Then return a shared empty batch and rent no arrays until the first row.
4. **Bounded descriptor arrays.** `Lease` grows them and nothing shrinks them; drop above a capacity limit like the payload slab.
5. **Explicit work budget for `ConcurrentBatches`.** Restore an upper bound (or another explicit budget): tasks are created before connection waits, so the pool size does not bound task, queue, confirm or memory growth. Remove `Task.Run` from the finite wave (`OutboxPipeline.cs:43`): the work is async I/O.
6. **Tests that prove too little.** Replace `Assert.InRange(publisher.MaxActive, 1, 4)` with a gated publisher that requires more than two concurrent calls; make `OverlappingBatches_RetryInterruptedRowsInIsolation` check overlap and classification.
7. **Stale comments and docs.** `IOutboxPublisher` coordinator wording; "isolated failure = message fault"; `OutboxOptions` "a stall charges a retry to all of them" (outages are classified per batch); distinguish a per-pipeline bound from a deployment-wide one.
8. **Skipped-type counter + alert**, so rows whose `type_id` no relay knows are visible instead of leaking.
9. **Wire-contract rule** in the README: no `required` members on events, explicit MemoryPack versioning; fix the test event that uses `required`.
10. **`UseOutboxDispatchSettings` is mode-aware**: in Lanes mode the lanes hold connections outside the pool, so `Minimum Pool Size = lanes` doubles them.

## 2. Experiments (priority order)

| # | Experiment | State | Next step |
|---|---|---|---|
| E1 | Retry index | **Ran (11-08); two-stream smoke only (11-09).** Coalesce key starves retries (200/200 unserved). Two-stream prototype (fresh rows and due retries claimed in one statement from two partial indexes) in a 1-process smoke at W = 0 and 50k: claim 0.16 to 0.18 ms vs 4.17 ms current at 50k, 0/200 retry probes unserved, no fresh starvation in a retry storm. **Confirmatory run did not complete** (2026-11-09: `reads.csv` header only, empty log, no process). Library unchanged. | Relaunch `dotnet run -c Release --project benchmarks/Experiments/e1-retry-index -- --reps 5 --seconds 40` with output captured; must include W = 200k. Recheck the drain gap at 50k (20.5k vs 29.3k msg/s for coalesce, one process) and the 0.16 vs 0.06 ms claim at W = 0. If the claim stays flat with no unserved probes and no fresh starvation: swap `NpgsqlOutboxStore.ReadSql` for the arm statement (already `statement_timestamp()`), add the two partial-index migration and three tests. |
| E2 | Broker stall | Ran 10/60 s, CB 1 and 4: transaction capped at 29.9 s by `PublishBatchTimeout`; xmin age ~6k; dead tuples ~12.8k outbox / ~6k business; commit p99 23 to 64 ms; all recovered. **300 s run (2026-11-09) produced no data**: `results/stall300/timeseries.csv` header only, `raw/` empty, no process alive at 08:40. Harness now supports `--post` and early/late dead-tuple windows for the bounded check. | Relaunch `-- --reps 5 --stalls 300 --post 45 --output benchmarks/Experiments/e2-broker-stall/results/stall300` (~66 min) on an otherwise idle host (no test suite in parallel). Then the budget, 5 processes, network RTT, quorum queue, separate data sources and the `idle_in_transaction_session_timeout` backstop. Decides whether the row-lock design needs mitigation. |
| E3 | Publish parallelism | Ran, 5/5 processes per arm: p16 2.0x, p32 2.45x, p64 2.83x; confirm p99 0.85 to 2.43 ms; stall duplicates grow with p. **Adopted (2026-11-09, uncommitted): default `OutboxProcessorMaxParalleism` 4 to 16**, with docs, README, release notes and the default-value test (`DefaultOptions_PublishSixteenPerBatch_AsMeasuredInE3`). | p32 stays a candidate. Repeat on a quorum queue and remote broker; sweep batch size, parallelism, channels and overlap jointly; scale instances. |
| E4 | Delete on complete | Ran (results in `e4-delete-on-complete/results`). | Read with 512 B / 8 KiB / 128 KiB sustained; keep opt-in; needs an API decision since processed retention must be positive today. |
| E5 | Autovacuum under churn | Running. | Likely operational guidance; partitioning/reindexing waits for it. |
| E6 | Open-loop latency | Queued in the current run. | Foundation for every throughput claim: 50/90/110 % of capacity, p99/p99.9, sparse/full/overload/backlog, clock error stated. Run before any broad config sweep. |
| E7 | LISTEN/NOTIFY | Queued in the current run. | Adopt only if sparse cross-process latency violates a stated SLO; polling stays the recovery path. |
| E8 | 128 KiB allocations | Queued in the current run. | Part of allocation attribution below. |
| E9 | Pooled vs lane, end to end | New. | Full read, publish, save flows; cold/warm; CB 1 and 4; small/large payloads; admin headroom; idle drops, failover, restarts; poolers; whether keepalive prevents idle-lane failures. Change the default only on this evidence. |
| E10 | Allocation attribution (current code) | New. | GCAllocationTick + ArrayPool events by stage: producer, DB, dispatch scheduling, RabbitMQ direct, MassTransit, consumer. Name the mechanism before touching pool sizes; includes the +27 KB at batch 50,000, 2x payload at 128 KiB, slab regrowth, confirm-frame allocations, producer bursts. Paired A/B with `GC.GetTotalAllocatedBytes`, not only per-thread counters. |
| E11 | Empty-read and EF allocations | New. | Controlled before/after for item 1.3 and the EF registration path. |

Second tier (after the above): codec policy (savings-aware threshold vs fixed; resolvers vs JSON/MemoryPack; mixed rows); ArrayPool retention settings (process-wide trade, measure drops first); writer selection with real business statements (no universal COPY, no retiring it); one-trip producer commit under cancellation and lost replies (an uncertain-outcome evaluation); completion fused with the next acquisition (private prototype only); continuous drain vs finite waves; pooled async builders only if profiles show cost; CommandPool only against a reconciled adapter or as a frozen baseline.

## 3. Decisions for the owner

Experiment verdicts that need a call (full write-up: `docs/performance/experiments-2026-11-08.md`):
- **E2 broker stall.** During a stall the dispatch transaction stays open up to `PublishBatchTimeout` and blocks VACUUM database-wide, including business tables; `ConcurrentBatches` does not help. The report recommends committing the claim before publishing, which is the lease design this repo measured worse and retired. Options: keep row locks with a stopgap (`PublishBatchTimeout` 5 s and a documented `idle_in_transaction_session_timeout`), or reopen the ownership model. Needs the 300 s run and a budget first.
- **E3 default parallelism 16** (2x p4 throughput at about the same p99). After item 1.1.
- **E4 delete-on-complete** as an opt-in when `ProcessedRetention = 0` (512 B: 35-47 % less WAL; 8 KiB: drain 12 % slower).
- **E7 LISTEN/NOTIFY** as an opt-in after reconnect handling (p50 2.5 s to 4.5 ms, about 6 ms/s more CPU while messages flow).
- Re-run: **E5** (full run wrote nothing) and **E6** (bimodal 0.25-2 s tail episodes, likely WAL/checkpoint, log them).
- **E8**: no change; dispatch allocates about 0.02x the payload per message at 128 KiB, not 2x.


- **Compression default: decided, plain by default.** `useLz4` now defaults to false on every MessagePack entry point; with `useLz4: true`, LZ4 applies from `lz4MinBytes` (1 KiB). Reason: high-entropy 8 KiB measured 3,207 msg/s plain vs 2,438 LZ4. Done.
- **Retry attribution contract** (item 1.1): publisher-wide isolation vs documented weaker semantics.
- **Empty `SaveAsync`**: zero outcomes vs documented error.
- **Delete-on-complete API** if E4 favors it.

## 4. Separate tracks (owner decision, outside this optimization effort)

The owner chose to build these despite all three reviews recommending deferral. Each runs as its own worktree session after the Outbox-alloc work is committed; briefs carry these caveats:

| Track | Caveats to carry |
|---|---|
| Time partitions + keyset cursor | Time-based, not UUIDv7 range; retention guard against dropping pending rows; keyset cursor has a commit-order hazard; E5 evidence first |
| Inbox `message_id` uuid + pooled inbox command | ~96 B gen0 per consume today; breaking PK change |
| Pool library swap (Reservoir etc.) | Same mechanism as `ObjectPool`; prefer one vetted dependency over vendored code |
| Kafka, NATS, SQL Server stores/transports | `Guid.CreateVersion7` sorts badly in SQL Server (needs a SQL Server byte layout) |
| CDC/WAL publishing | Only if polling stays the bottleneck after E1/E5 |
| zstd dictionaries | Static .NET 11 `ZstandardEncoder.TryCompress` allocates a context per call; use `ZstdSharp.Port` until GA |
| RabbitMQ 7.3 `bodyOwner` | Beta; owner released after the wire write, not the confirm; issue #2101 (owner leak) open |

## 5. Conditional (prerequisite first)

Adaptive broker concurrency (a static limit demonstrably fails); in-flight byte budget (measured memory pressure); chunked read/prefetch (whole-batch materialization proven the bottleneck); payload layout (TOAST/copy proven the cost); paced cleanup/archival/reindex (maintenance measurements); trace propagation (a user asks); MassTransit TypeId version gate (mixed deploys hit it); durable dead-letter count in `OutboxSavedOutcomes` (API change accepted); migration squash (all databases migrated); MassTransit/MemoryPack package split (major version); read-batch owner pooling (after 1.2); ConfirmWaiter redesign (keep two-owner protection); lane idle trimming (observed idle drops).

## 6. Dormant

Leases/heartbeats/owner partitions/leader election; post-commit in-memory handoff; reader held open across broker waits; TRUNCATE rings and hot/cold split; mimalloc/native bridges; InlineArray payload slots, stackalloc descriptors, ref-struct or unmanaged DTOs; moving prepared batches between connections; shared static prepared-command pool; default `STORAGE EXTERNAL` / `COMPRESSION lz4`; Brotli/zlib; universal COPY or retiring COPY; unsafe message-id string mutation; pooled CTS with `TryReset`; module-wide `SkipLocalsInit`; pooling cold admin commands; legacy readers; `IN (subquery) … FOR UPDATE SKIP LOCKED` claims; weakening durable commits, confirms, logged tables or ambiguous-write recovery.

## 7. Housekeeping

Resync the November 7 plans with the multi-statement-command and pooled/lane architecture; correct stale claims (disposed lists, lane evidence); mark CommandPool/lease comparisons as frozen historical baselines; keep scratch benchmark sources where results must stay reproducible; watch `RetentionTests` under full-suite parallelism; validate the consolidated tree (current: 296/297, the one failure pre-existing).

## 8. Not for this repo (IQR)

FoB dedup keyed on a fresh `ReconciliationEventId` (use business fields); missing `UseInMemoryOutbox` on `TransactionSearchReconConsumer`; `CancellationToken.None` after persist must be bounded by the `-fob` client's total timeout; `required` / MemoryPack contract rule team-wide.

## Starting sequence

1. Section 1 items 1-4 (retry attribution, stale lists, empty reads, bounded arrays), then 5-10.
2. E1 redesign with two fair streams.
3. E2 extension (300 s, budget, quorum, backstop) and E6 open-loop latency.
4. E9 pooled vs lane end to end.
5. E10/E11 allocation attribution.
6. Then choose the next configuration, cleanup or allocation change from those results.
