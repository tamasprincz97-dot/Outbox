# Session summary, 2026-12-11 to 2026-12-13: PR #40 follow-ups

Branch `ccr-695e1db2-i5wajc`, PR #40 into `perf/net11-runtime-async`. This session is subscribed to the PR's activity.
The cloud memory notice was already given in this conversation.

## Done and pushed

| Commit | What |
|---|---|
| `9069e03` | Outbox.EndToEnd: load, drain and verification measured as separate scopes (`processScopes`, `measurementScope: "load+drain"`). The headline CPU and allocation exclude database verification. The old window is kept as `...IncludingVerification`. `walSyncTimeShare` is renamed `walSyncTimeRatio`. (Review finding 4.) |
| `0c04ee3` | Durable capacity gate: `scheduledToBusinessCommitMs`, `scheduledToSettlementMs`, `windowBusinessCommits`, `windowSettlements`, `durableScreen` with `--durable-p99-budget-ms` (default 100), plus `durableScreenReasons` and `sustainableScreenReasons`. (Finding 2.) |
| `f69dd99` | analyze.py: binary screen guard (any extra failure in matched rounds blocks), minimum coverage of 6 pairs or the answer is "inconclusive", batch-1 rows printed, measurement scopes never mixed. (Finding 1, H1.) |
| `789171d` | matrix.py build provenance: commit, digest of uncommitted changes, SDK, build properties, DLL hashes. A build is reused only when these match, a resume is refused when the source changed, and each run records the runtime it ran on. (Finding 5, H7.) |
| `4dd62e3`, `6b230c4` | `AsyncWakeEventContractTests` (review cases 1-9) and the N30 three-arm notifier micro-benchmark (old channel, DotNext, AsyncWakeEvent), added to `run-quiet-host.sh` stage 1. |
| `d1de78a` (owner) | The owner's own review of those six commits (11 findings, all fixed). See `docs/performance/pr-40-egm-review-and-resolution-2026-12-13.md`. Binary outcomes are now kept even for disturbed final runs (strict rule). Coverage counts only the pairs a decision can use. AsyncWakeEvent registers cancellation before it publishes a waiter. Archived replay: Q1 is "do not adopt" for AMQP 1.0 and "inconclusive" for Dekaf and NATS. |
| `83ec1d3` | Fix for the Postgres 42601 partition-guard error. `outbox.partition_guard` looks up the relation's name in `pg_class` and raises 42P01 when the table is gone (a dropped regclass printed as a bare OID). Tests `PartitionGuard_Of...`, both layouts; the old SQL gives 42601. Partitioning class 46/46; `TwoStoresPurgingAtOnce` 40/40 looped runs. Release note added; issue draft marked fixed. |

## In progress (not committed)

`Princz.Outbox.Test/TestCases/OutboxWriterPerformanceContractTests.cs`,
`BatchWriter_SteadyState_AllocatesNoParameterPerMessage`:
- The measurement is wrapped in `WarmAllocation.MeasureAsync(round, Limit = 100)`.
- The first attempt built messages inside the measured window: 104 B/msg, 30 of 30 runs failed. That came from the test change, not the writer.
- The fix: each round enqueues `(Small + Large) * (Rounds + 1)` prebuilt messages before measuring.
- A 30-run verification loop was running when this summary was written. Commit and push only if it passes.
- The CI flake it fixes: 193 B/msg in `tests (Split)`, and earlier in run 46849646676.

## Decisions and state

- The owner's decision: binary screen failures count even in runs flagged as disturbed. A verdict comes from a quiet-host rerun; the 9 December AMQP 1.0 lane B data cannot decide.
- The owner's WSL machine (`DESKTOP-5T60OOJ` / `Outbox`) is not available to cloud sessions. The owner runs quiet-host benchmarks there.
- Raw data of the 10 December short run is only in the archive on the owner's machine. To rerun the analyzer on it:
  `python3 benchmarks/net11-runtime-async/analyze.py ~/quiet-host-runs/<run>/main --no-write`.
- This VM is noisy: it can prove that a harness works, not decide a benchmark gate. BenchmarkDotNet needs `--inProcess` here.
- Agent worktrees start at `main` (`e371fa7`) and must be reset to the session branch.

## Open items

- F1/N1: `run-quiet-host.sh --only matrix-f1-pgo-off`, then a profile with publisher and consumer CPU kept apart. Include batch 1.
- Quiet-host rerun of AMQP 1.0 at 3,000 and Dekaf at 1,500 with the durable gate. Then N30/P08/N27 on a quiet host.
- From the owner's review, still open: the pooled AMQP wait and real broker coverage.
- `OutboxPhaseDeadlineTests.ALimitThatPassesWhileItsPhaseStops...` flake (`masstransit-floor`). It did not recur at `6b230c4`.
- Lower priority review items: H3 (WAL tagging), H4 (several reference probes), H6 (overall cohort p99), H11 (keys), N5, finding 6 (cold/burst pool case), L4/L6 docs.
