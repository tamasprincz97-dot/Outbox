# Outbox handover, 2026-12-06

This is the starting point for the next agent. It supersedes the merge advice in the [2026-12-04 merge review](SESSION-SUMMARY-2026-12-04-merge-review.md). For older context, read the [original 2026-12-04 handoff](SESSION-SUMMARY-2026-12-04.md) and the [local validation checkpoint](SESSION-SUMMARY-2026-12-04-local-validation.md).

## Repository state

- Checkout: `C:/Users/tamas/source/repos/Outbox`. This handover is committed on branch `docs/handover-2026-12-06`, cut from `main`.
- `main` is at `563aae0`. That commit merged **PR #30** (https://github.com/tamasprincz97-dot/Outbox/pull/30, head `76b0f44`) on 2026-12-06. Before it, `2f4bc07` merged PR #29 at `c1ce58e`. `core-review-fixes` has nothing beyond `main`.
- PR #30 brought in these five commits:

  | Commit | Content |
  | --- | --- |
  | `cc4c65c` | docs: benchmark session handoff |
  | `f9b2a47` | perf: Windows validation of batching and delivery, EF terminal-save correctness, dispatch tracing, samples, E12 |
  | `75c314a` | perf: benchmark-only pooled FIFO lock, with its MIT notice |
  | `96b6d60` | docs: results, diagrams, runbook, compaction handoff |
  | `76b0f44` | docs: runbook review rounds 8–15 resolved, merge review, first-pass links pinned to `f6ce56e` |

- The owner merged #30; this session did not see its CI result. `gh` is not installed on this machine, so the desktop app cannot track the PR, and `gh pr` commands fail. Read remote state with `git fetch` and `git ls-remote origin 'refs/pull/30/head'`, or install the CLI (`winget install --id GitHub.cli`, then `gh auth login`).

## What this session did

1. Applied the round 11 review findings to [the runbook](e2e-local-validation-2026-12-04.md), then ran rounds 12 to 15. Each round used two fresh reviewers: one for implementation readiness and one for codebase details.
2. The runbook gained the following. All are logged in [the review ledger](goldfish_review_report.md#round-15).
   - Canonical binary inventories (relative path plus SHA-256):
     - The build step writes `build-inventory.csv` next to a read-only snapshot.
     - `Invoke-PinnedArm` checks each direct arm against that inventory.
     - `Assert-SeriesInventory <roots> [dll]` checks every executed matrix invocation's `manifest.json` inventory and the snapshot. It warns on `failed-preflight` and throws once at the end.
   - `Invoke-MatrixLogged`. `run-matrix.ps1` throws when any arm fails to reconcile. The wrapper logs the failure to `failed-matrix-invocations.csv` and lets paired loops continue.
   - A setup flag, `$executing = $false`. Every closing inventory check runs only when it is `$true`. Set it at the same time as removing `-PlanOnly`.
   - A both-sides pace rule. A confirmed same-load p99 ranking (codec, Kafka setting, Kafka client) needs both arms to pass pace in all five valid pairs.
   - E12:
     - It has its own build step, pinned to `96b6d60` with a clean-checkout guard.
     - Plain-versus-partitioned results count as a combined layout-and-retention effect, because the purge cadence (30 s against 10 s) is hard-coded.
     - The E12, codec and micro binaries are re-hashed after each series with `Assert-SavedInventory`.
   - Pause diagnosis:
     - The controller allocates the trace attempt directory before the sampler starts, and waits for the first sample.
     - Container identity is compared against the raw Docker `StartedAt` text.
3. Verification:
   - All 35 PowerShell blocks in the runbook parse.
   - The new inventory helpers were exercised on temporary directories.
   - **Nothing was run against Docker, builds, tests or benchmarks.**
4. The owner stopped the review loop after round 15, before two consecutive clean rounds. Rounds 13 to 15 found only Minor or Nit items, most of them side effects of the previous round's fix. Each round cost about 250k subagent tokens. Do not restart the loop without the owner asking.

## Uncommitted working tree, deliberately left out of #30 and of this branch

These were already dirty before this session. They are not from this session.

| Group | Files | Disposition from the merge review |
| --- | --- | --- |
| Benchmark tools | `benchmarks/Outbox.CodecComparison/*`, `benchmarks/Outbox.Comparisons/*`, `benchmarks/Outbox.ProducerComparison/*`, `Princz.Outbox.Benchmark/Program.cs` | Match the published `f6ce56e`. Port only selected paths if needed on core, then build and check the CLI entry points. A whole-branch merge of `f6ce56e` produced eight conflicts. |
| Allocation CI | `.github/workflows/benchmark-allocations.yml` (new), `.latchkey/workflows/counters.yml` (deleted), CI parts of `docs/performance/release-notes.md` | Own PR. The workflow only has `workflow_dispatch`, so it must be on `main` before it can be dispatched. |
| UUID probe | `Princz.Outbox.Benchmark/Benchmarks/Utils/UuidOrderProbe.cs` and its registration in `Program.cs` | Commit together, as benchmark tooling. |
| README chart | `README.md` | Before committing, label the 100-event business-transaction and burst workload, and restrict the 75–80% figure to its matching historical paced comparison. |
| E10 | `benchmarks/Experiments/e10-pooled-vs-lanes/Program.cs` | Warning suppression for the two deliberate `Lanes` calls; independent maintenance. |
| First-pass docs | `docs/performance/first-pass-summary-2026-12-03.md`, `benchmark-plan-message-sizes-2026-12-03.md`, `faster-variant-reevaluation-2026-12-03.md`, `data/first-pass-2026-12-03/`, `measurement-plan-2026-12-02.md` | Match `f6ce56e`; the handoff already links to that revision. |
| `auto-vasarlas/` | nested Git repository | Unrelated. Never stage it. |

## Next steps, in order

1. **CI on `main` after #30.** Check that it passed; it is the first remote evidence for the five commits.
2. **Full test suite locally.** It has not run on this code. It needs Docker.
   - Run it alone.
   - Another session's test runs lock `Princz.Outbox.Test/bin/Release`; use `-c Debug` for a filtered run if that happens.
3. **Leftover groups above.** Each becomes a small PR if the owner still wants it.
4. **Timed runs from the runbook.** Only with the owner's approval, one at a time, holding the run lease (`Enter-OutboxRunLease`). Pending:
   - EF terminal-save speed (control against candidate);
   - Kafka against Dekaf;
   - storage, writer and completion screens;
   - wakeup modes;
   - timed E12 plain against partitioned;
   - pooled-lock timing;
   - the 1–7 s pause trace;
   - live Shipping broker replay.
5. **Older open decisions.**
   - `ConcurrentBatches` default stays 1 until runs on a Linux host. Production is Linux.
   - ProtoPromise D1 is done: the RabbitMQ send lock is a `SemaphoreSlim` since 2026-12-02 (`RabbitMqConfirmedChannel`), and the transport no longer references DotNext.Threading. D4 is reopened and waits for a Linux run. See the `protopromise-results-2026-12-02.md` doc.
   - Core review: the F8 strict-retain opt-in, and a recheck of F9 and F14–F19. The full finding text lives in a claude.ai cloud session that needs sign-in.

## Rules and pitfalls on this machine

- No AI attribution in commits or PR text in this repository, even when a tool reminder supplies a trailer. Avoid tool names such as Codex or Claude in new docs and merge messages.
- Commit with explicit paths. Never use `git add -A`, because of `auto-vasarlas/` and the other groups above.
- Before any build or benchmark, list `dotnet.exe` processes whose command line contains `Outbox.EndToEnd`, `testhost` or `Outbox.Benchmark`. Another session has started matrices in this checkout before. The runbook's lease function performs that check.
- Port 55432 is reserved by WinNAT; the benchmark services use other ports.
- The owner judges performance by messages per second from producer business commit to inbox handler entry, not by micro benchmarks.
- The owner wants decision questions to name the business operation first, use simple terms and concrete numbers, and give reasons and evidence for each option.
