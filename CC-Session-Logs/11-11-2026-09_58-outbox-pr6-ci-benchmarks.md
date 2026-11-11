# Session Log: 11-11-2026 09:58 - outbox-pr6-ci-benchmarks

## Quick Reference (for AI scanning)
**Confidence keywords:** Outbox, Princz.Outbox, PR #6, PR #8, perf/dispatch-allocations, CI, GitHub Actions, compare, benchmarks-dry, Outbox.Comparisons, run-ci.sh, compare_results.py, allocation gate, BrokerComparison, PrinczAdapter, PrinczDispatcher-p4, NpgsqlOutboxUnitOfWork, OutboxContentMetadata, ArrayPool, RabbitMQ 504, MissingExchange, SteadyStateReadAndSave, flaky test, Actions minutes, benchmark-base-broken
**Projects:** tamasprincz97-dot/Outbox (private repo), PR #6 `perf/dispatch-allocations` -> `main`, PR #8 `ccr-e691e94d-9pkks7` -> `perf/dispatch-allocations` (merged)
**Outcome:** All CI on PR #6 is green at merge commit `53bc3f9` (tests both layouts, benchmarks-dry, compare); PR #6 is mergeable and waits only on the owner merging it to `main`.

## Decisions Made
- Fixes went into PR #8 (session branch `ccr-e691e94d-9pkks7`, based on #6's head) instead of pushing to #6's branch directly; the owner then asked to merge #8 into #6 (merge commit, history kept).
- Did not add the `benchmark-base-broken` label (gate waiver is the owner's call); merging #8 into #6 let the full gate run against `main` instead.
- Did not loosen the allocation gate for the noisy `read/Princz*/8192B/batch100` cell; left as an owner decision (options: higher limit for 8 KB reads, more iterations for the read lane, or leave it).
- Flaky tests were made robust, never skipped or disabled.

## Key Learnings
- A CI job that fails in 1–3 s with `runner_id: 0` and no logs = GitHub Actions minutes / spending limit on the private repo, not code. Runners came back around 08:57 UTC on 11-11-2026.
- The `compare` job had been failing since `e8d5e9e` on a harness bug, so the allocation gate had not actually run for many commits; once fixed it exposed real regressions.
- RabbitMQ: a publish already on the wire when the broker closes a channel (404 missing exchange) hits a closed channel; the broker replies 504 `CHANNEL_ERROR - expected 'channel.open'` and closes the whole connection. Autorecovery restores it.
- `GC.GetTotalAllocatedBytes` is process-wide: leftover work from earlier tests and async-completion timing move it. Paired, interleaved rounds cancel that; min or median of sequential per-layout rounds do not.
- 8 KB bytea reads via `SequentialAccess` + `GetStream` allocate depending on whether column reads complete synchronously (packet timing): 15–28 KB/batch on identical code. Both `main` and the branch read the same way.
- Comparison results (local, noisy, 512 B, batch 100): PrinczDispatcher-p64 end-to-end ~14.9k msg/s vs Wolverine-native-confirmed ~3.6k, MassTransit ~650; Princz allocates far less almost everywhere; Wolverine is faster at the complete lane (it deletes; Princz updates).

## Solutions & Fixes
All in commits merged into `perf/dispatch-allocations` via PR #8 (merge commit `53bc3f9`):
- `86be712` fix(bench): broker lane compared delivered ids with the ids it generated, but `PrinczAdapter.Write` stores fresh `Guid.CreateVersion7()` ids (since `1189479`) -> `PrinczDispatcher-p4: duplicate, unexpected identity or payload mismatch`. Caller now sees the stored id.
- `344a73f` + `23211ad` test: `SteadyStateReadAndSave_AllocatesTheSameInBothLayouts` now alternates SingleTable/Split rounds and asserts on the median of paired differences (3% bound). Planted +240 B/batch still fails (median ~256 B).
- `3d99934` test: `MissingExchange_PausesWithoutSpendingRetriesAndResumesOnceDeclared` uses a separate admin connection and dispatches until the publisher connection recovers (30 s deadline), still asserts RetryCount 0.
- `5825880` perf: `NpgsqlOutboxUnitOfWork` rents row metadata (`OutboxContentMetadata[]`) from `ArrayPool` instead of growing a `List` (~18 KB per 100 rows); returned cleared on dispose. PrinczCopy 23.4 -> 7.2 KB/batch, Princz Batch 57.5 -> 41.3 KB.
- `b36a0b4` fix(bench): `ComparisonMessage.OutboxMessageId` is settable so `Write` renews ids in place instead of a `with` copy inside the clock (~4 KB/batch charged to the library).

## Files Modified
- `benchmarks/Outbox.Comparisons/ComparisonHarness.cs`: `PrinczAdapter.Write` renews ids in place; `ComparisonMessage` has a settable `OutboxMessageId`.
- `Princz.Outbox/Outbox/UnitOfWork/Npgsql/NpgsqlOutboxUnitOfWork.cs`: pooled `_rows`/`_count` with `GrowRows`/`ReturnRows`; `WriteCopyAsync` takes `ReadOnlyMemory<OutboxContentMetadata>`.
- `Princz.Outbox/Outbox/UnitOfWork/Npgsql/Pooling/NpgsqlBatchWriteBuffer.cs`: `Bind` takes `ReadOnlySpan<OutboxContentMetadata>`.
- `Princz.Outbox.Test/TestCases/OutboxLayoutTests.cs`: parity test rewritten with a private `AllocationLoop` class and paired rounds.
- `Princz.Outbox.Test/TestCases/RabbitMqOutboxPublisherTests.cs`: missing-exchange test hardened as above.

## Setup & Config
- .NET 10 SDK: `builds.dotnet.microsoft.com` is blocked by the proxy; install from Ubuntu apt: `apt-get install -y dotnet-sdk-10.0` (10.0.115).
- Docker: start the daemon with `dockerd &`; Docker Hub pulls work.
- Comparison containers (from `benchmarks/Outbox.Comparisons/README.md`):
  ```bash
  docker run -d --name outbox-comparisons-pg -e POSTGRES_PASSWORD=outbox_compare -e POSTGRES_DB=outbox_compare -p 127.0.0.1:55432:5432 postgres:17.11-alpine
  docker run -d --name outbox-comparisons-rabbit -e RABBITMQ_DEFAULT_USER=compare -e RABBITMQ_DEFAULT_PASS=compare -p 127.0.0.1:55672:5672 rabbitmq:4.4-alpine
  bash benchmarks/Outbox.Comparisons/reset-ci.sh <pg-container-id> <rabbit-container-id>
  bash benchmarks/Outbox.Comparisons/run-ci.sh <results-dir>
  python3 benchmarks/Outbox.Comparisons/compare_results.py <results> <report.md> --baseline <baseline-results>
  ```
  `OUTBOX_COMPARISON_LIBRARIES=PrinczCopy,...` filters adapters. Base commit measured from a worktree of `main` (`19e95a0`).
- `benchmarks-dry` job needs PostgreSQL on 5432: `docker run -d -e POSTGRES_PASSWORD=postgres -p 5432:5432 postgres:17.11-alpine`, then `dotnet run -c Release --project Princz.Outbox.Benchmark -- --job Dry --filter '*' --stopOnFirstError`.
- Tests: `OUTBOX_TEST_LAYOUT=SingleTable|Split dotnet test Princz.Outbox.Test -c Release` (Testcontainers; ~6.5 min per layout, 717 tests).
- Allocation profiling: `dotnet tool install -g dotnet-trace`, `dotnet-trace collect --profile gc-verbose -o x.nettrace -- dotnet <dll> ...`, parse GCAllocationTick with Microsoft.Diagnostics.Tracing.TraceEvent.
- Artifact blob downloads (`*.blob.core.windows.net`) are blocked by the proxy; read job logs via the GitHub MCP `get_job_logs` instead.

## Pending Tasks
- Owner: merge PR #6 into `main` (all checks green at `53bc3f9`, mergeable clean).
- Owner decision: the `read/Princz*/8192B/batch100` allocation cell is timing noise and may fail the `compare` gate on identical code. Options: raise its limit, run the read lane with more iterations, or accept occasional reruns.
- Optional: Actions minutes on the private repo were exhausted once; consider a budget, running `compare` only on demand (label or `workflow_dispatch`), or GitHub Pro.
- Session was watching PR #6 with a check-in scheduled around 10:02 UTC; a new agent should re-subscribe if it needs to follow #6.

## Errors & Workarounds
- `compare` on PR #8 failed at "Measure the base commit": the base (#6's old head `45bf50f`) still had the harness crash. Resolved by merging #8 into #6 (#6 compares against `main`).
- Taking the minimum round in the parity test failed under load (1,009 vs 1,645 B); replaced with paired, interleaved rounds. Under heavy concurrent CPU load (another benchmark on the same host) it can still fail; CI runs the job alone.
- The 504 race could not be reproduced in 40 local tries; the recovery path was verified by forcing `rabbitmqctl close_connection` on the publisher's connection after the paused dispatch.

## Key Exchanges
- User: "Fix CI/CD on this pull request, review benchmarks" (PR #6). Diagnosed three code causes plus an Actions-minutes outage.
- User asked how to get GitHub Pro; answered (Settings -> Billing and plans; budgets; public repos get free minutes; Student Pack).
- Benchmark review found 8 allocation regressions vs `main`; fixed the real one (pooled row metadata) and the harness artifact; identified the 8 KB read cell as noise.
- User: "Merge 8 into 6" -> marked ready, merged with a merge commit; #6 then went fully green.
- User asked how the library compares to others; answered with the lane-by-lane table summarized in Key Learnings.

## Custom Notes
Purpose: save this session's work and findings so another agent can resume.

---

## Quick Resume Context
PR #6 (`perf/dispatch-allocations` -> `main`) in tamasprincz97-dot/Outbox is green and mergeable at `53bc3f9`; the fixes came in through PR #8 (merged). What's left is the owner merging #6 and deciding how to handle the timing-noisy 8 KB read cell in the `compare` allocation gate. To reproduce benchmarks locally, follow Setup & Config (apt-installed .NET 10, dockerd, the two comparison containers, `run-ci.sh`, `compare_results.py`).

---

## Raw Session Log

Condensed chronological record of the session (tool output and long logs omitted; signed URLs and personal details intentionally left out).

1. User asked to fix CI/CD on PR #6 and review benchmarks.
2. All 4 checks on #6's head `45bf50f` failed in ~2 s with no runner and no logs -> Actions minutes/spending limit.
3. Earlier runs had real failures: `compare` crashed in the broker lane with `PrinczDispatcher-p4: duplicate, unexpected identity or payload mismatch` on every commit since `e8d5e9e` (last green `c7d4ab7`); tests at `f0bab2d` failed `MissingExchange_...` (AlreadyClosedException 504) and `SteadyStateReadAndSave_...` (SingleTable 1653 B vs Split 1717 B).
4. Installed .NET 10 from apt and started dockerd; reproduced the broker crash; root cause in `PrinczAdapter.Write` regenerating ids (commit `1189479`); fixed and verified the full `run-ci.sh`.
5. Diagnosed both test failures as measurement or race problems; hardened both; full suite 717/717 in both layouts; benchmarks-dry 73 benchmarks OK.
6. Pushed to `ccr-e691e94d-9pkks7`, opened draft PR #8 into `perf/dispatch-allocations`, subscribed; checks on #8 also got no runner; commented once explaining.
7. User asked about GitHub Pro; answered.
8. Local compare vs `main` found 8 allocation regressions (reproduced on recheck). Allocation tracing showed `OutboxContentMetadata[]` List growth (real) and per-message `with` copies (harness). Fixed both; the read 8192 cell proved to be noise (overlapping ranges on both commits). Remaining local result: 1 regression in 190 cells (the noisy cell).
9. The full suite revealed that min-of-rounds was not robust; switched to paired interleaved rounds; verified it detects a planted 240 B and passes in quiet runs; suite 717/717 x2; pushed and updated the PR #8 description.
10. Runners returned; #8 tests and benchmarks-dry passed; `compare` failed only because the base (#6's old head) still had the crash; commented once.
11. User: "Merge 8 into 6" -> done (merge commit `53bc3f9`); unsubscribed #8, subscribed #6; all 4 checks on #6 passed, including `compare`.
12. User asked how the library compares to others; answered from the local `results3` run.
13. User asked to save the session for another agent (this log).
