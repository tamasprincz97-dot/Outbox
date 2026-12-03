# Dispatcher simplification and row-lock pilot — 2026-11-04

Status (2026-12-02): a dated record; the measurements below are unchanged. The renewal timer and the leases it
renewed are gone, and row locking is no longer experimental: since `b1c94aa` (2026-11-05) the row-lock dispatcher is
the only one.

Working tree based on PR #4, `codex/performance-options` at `8b9207cdc38301286f482aa431f00e6fb58b3705`. These measurements cover the local changes described here, not an unchanged build of that commit. Defaults remain unchanged.

## Implemented production changes

- Dispose the renewal timer before cancelling and awaiting renewal. Successful shutdown no longer throws cancellation exceptions; an in-flight renewal is still cancelled and awaited before outcomes.
- Directly await a single publish, and use a sequential loop at parallelism one. Keep bounded parallel publication and isolated retries for larger concurrent batches.
- Create polling tokens only when polling; queued committed batches reuse their producer token. Create committed-writer tokens only after queue reservation succeeds.
- Replace the internal processor wrapper/obsolete delivery implementation with the dispatcher result in the background worker. Normal and overlapping dispatch share reporting/outage handling; overlapping dispatch no longer needs an outer DI scope.
- Include the permanent-failure predicate in lease renewal, matching pending-index eligibility.
- Move the legacy contract tests onto the active dispatcher without removing their delivery, retry, lease and ordering assertions.

The public dispatcher constructors, custom store/publisher contracts, initial-save durability, broker confirmation behavior, retention, and default concurrency are preserved.

## Validation

- Release solution build with analyzers: passed, with analyzer and NuGet warnings.
- Full library regression suite: **222 executed, 222 passed, 0 failed, 0 skipped**.
- Added checks cover exception-free healthy completion, sequential order, in-flight renewal cancellation/await before outcomes, interrupted/deferred publication, and committed-token reuse.
- Tuning project build: passed.
- Row-lock database checks: **8 passed**. They cover competing workers/eligibility, successful publish without commit, mixed success/poison outcomes, deferred commit failure, aborted transactions, blocked-query cancellation, terminated-session recovery, and empty acquisition.
- The benchmark completed all **60 samples**, verifying decoded payloads, identities, duplicate/missing receipt checks and processed-row totals for every case.

The optional private CommandPool suite was not run. None of these checks simulates a network partition, power loss or a replicated broker failover.

## Actual compiled-code allocation comparison

The archived PR-head DLL and the modified Release DLL ran the same standalone runner in separate processes. Each case used 1,000 warmups and three samples of 3,000 operations. Allocation is process-wide across async threads; cancellation throws were counted in a separate pass with no exception subscriber during allocation measurement.

| Workload | PR-head B/batch | Modified B/batch | Reduction |
|---|---:|---:|---:|
| Empty poll | 208.2 | 208.0 | Unchanged |
| Batch 1 | 13,633.4 | 1,208.0 | **91.1%** |
| Batch 100 | 13,088.6 | 1,564.4 | **88.0%** |

Healthy nonempty batches went from two cancellation throws to zero. At batch 100 the modified dispatcher amortizes to **15.6 B/message** in this diagnostic.

This is warmed, no-I/O orchestration with a synchronous memory store and no-op publisher. It excludes persistence, broker/client confirmation state, receiver decoding, DI scopes, actual committed-queue handoff and pipeline overhead. It does not establish near-zero allocation for the complete application or any competitor throughput advantage. Timing results are diagnostic only.

Raw allocation results, both actual DLLs, runner source, exact production diff and source/binary hashes are under ignored `artifacts/allocation-simplification/run-20261104T100448Z/`. The runner and method are in `artifacts/allocation-simplification/README.md`.

## Benchmark-only row-lock design

`RowLockOutboxStore` owns one connection and READ COMMITTED transaction per acquired batch:

1. Select eligible rows with `FOR UPDATE SKIP LOCKED`, respecting live leases, retry deadlines, processed and dead-letter state.
2. Materialize payloads and close the reader while retaining the transaction.
3. Publish using the existing confirmed dispatcher.
4. Buffer owned copies of completion/retry outcomes.
5. Send outcomes and COMMIT in one NpgsqlBatch round trip, exposing acknowledgements only after successful finalization.

An intervening SELECT rejects an already-aborted transaction before COMMIT can silently become ROLLBACK. Disposal rolls back unfinished work. There is no reconnect/write-old-outcome path. The terminated-session check verifies that the original session cannot finalize and a replacement can reacquire.

The prototype rejects publish-after-commit, single-dispatcher mode and `ConcurrentBatches>1`. The shared dispatcher still creates token/renewal scaffolding, and prototype ownership sets/commands are unpooled. Baseline dispatch/store commands are reused; row-lock construction happens per batch. Keep these costs in the initial result rather than attributing the allocation difference solely to SQL.

A row lock can generate WAL, and a connection/transaction stays open across broker waits. This is not a zero-write SELECT or an instantaneous recovery guarantee. Broker confirmation followed by commit failure still permits duplicates.

## Live pilot against claiming

Same modified implementation, compatibility writer, JSON, four publisher channels, persistent mandatory confirms, durable classic queues, production migrations/indexes, `fsync=on`, `synchronous_commit=on`, and one work batch per operation. Payload labels are text lengths, not exact wire lengths. Cases run in randomized order within five passes; each case/pass has ten warmups and forty measured operations. The workload uses repetitive text.

The ratio below is the median of five paired **whole-operation throughput** ratios, including save, dispatch and receiver verification. It is not the quotient of two independently computed medians. A ratio above one favors row locks.

| Text bytes | Batch | Publish parallelism | Row-lock/claim ratio | Range across five passes | Row-lock faster |
|---|---:|---:|---:|---:|---:|
| 512 | 1 | 4 | 1.30× | 0.75–2.46× | 4/5 |
| 512 | 100 | 4 | 1.01× | 0.72–1.13× | 3/5 |
| 512 | 100 | 32 | 1.07× | 0.75–1.30× | 3/5 |
| 8,192 | 1 | 4 | 1.35× | 0.90–2.78× | 4/5 |
| 8,192 | 100 | 4 | 0.86× | 0.70–1.17× | 1/5 |
| 8,192 | 100 | 32 | 1.15× | 0.85–1.40× | 3/5 |

Single-message median dispatch-to-receipt times improved from 11.37 to 8.90 ms at 512 B and 10.91 to 7.44 ms at 8 KB. Batch-100 results were mixed, including a regression at 8 KB/parallelism four.

Whole-workload median WAL B/message was about 31–39% lower for row locks across these cells. Process-wide allocation was higher for the prototype: roughly 2 KB/message more at batch one and a few hundred B/message more at batch 100. These totals include producer, driver, receiver and harness allocations.

**Decision:** keep row locking experimental. Every ratio range crosses one, and the prototype does not demonstrate a consistent throughput or allocation win. It is promising for lower commit/WAL cost and single-message latency, but this short, noisy local run does not justify replacing the default ownership model.

There is no new Wolverine/LiteBus comparison here. Do not infer a competitor win, production P99, sustained-load capacity, arbitrary payload behavior or failure-recovery timing.

## Measurement corrections and provenance

Tuning now applies the production OutboxDbContext migrations, checks both durability settings, and records migration history, column definitions, constraints and indexes. A pre-existing unmanaged table is rejected with instructions to use a fresh disposable database instead of guessing its migration history.

The older tuning reports used a reduced schema and did not record fsync. They remain historical observations; do not compare their absolute numbers directly with this run. Documentation now also distinguishes measured `85915fd` from later code changes and correctly describes manual receiver acknowledgement.

Environment: .NET SDK 10.0.403/runtime 10.0.14, Debian 13/Linux. The client and both service containers reported CPU quota `400000/100000`; they share a managed host. Docker uses vfs. No builds, test suites or other performance measurements ran during the measured runs.

Service image digests:
- PostgreSQL 17.11: `postgres@sha256:266d3c257594e195b309ae9d1805e54c788f1d7b375f56bf6c367aac6c917e7b`.
- RabbitMQ 4.4.0: `rabbitmq@sha256:21577d148f4f7563a87d761862fa353f59348a094833ca8b1b1a46a8102dffce`.

Modified core DLL SHA256: `98ab0f676ac7e0a8aece549928e836c7b956f068d52c0bfd155756e16cbacc31`.
Tuning DLL SHA256: `e3ee36504bfa0fdc8d67ec1edbf8e53f867771df908772a10ad2b8ce974b09c5`.

Ignored `artifacts/row-lock-comparison-20261104/` contains raw samples, summary, database/schema/environment evidence, source/binary hashes and the working-tree diff. `artifacts/row-lock-checks/row-lock-checks.json` contains the eight check outcomes. The source CLI and checks remain in the repository for reproduction; see [the harness README](../../benchmarks/Outbox.Tuning/README.md).

## Next useful experiment

Before adopting row locks, test transaction age, connection-pool pressure and duplicate/recovery behavior during broker stalls and session/network loss. Compare with completing batch N and claiming N+1 in one short transaction under sustained backlog. Avoid adding both ownership models to production before one demonstrates a workload-specific advantage.
