# Outbox merge review and compaction handoff

Latest request was to write a summary for compaction. Before this checkpoint the user asked to continue the EGM review, assess whether to commit the local changes, and determine whether the branch can merge. [Previous runtime and integration checkpoint](SESSION-SUMMARY-2026-12-04-local-validation.md) · [Original cross-session handoff](SESSION-SUMMARY-2026-12-04.md)

## Branch and pull request

- Authoritative checkout is `C:/Users/tamas/source/repos/Outbox`, branch `core-review-fixes`, local HEAD `96b6d60b06e32e58437e383f31d440355b64f2be`. The `fd6f` worktree holds an older experimental branch at `c1ce58e` with earlier copies of these changes.
- The four local commits above remote `c1ce58e` are `cc4c65c` (original handoff), `f9b2a47` (local batching, EF correctness, dispatch tracing, samples and E12), `75c314a` (benchmark-only FIFO lock and notice), and `96b6d60` (results, diagrams, runbook, and checkpoint). `git diff --check c1ce58e..HEAD` passes.
- Live remote `main` was `aadb59a77217e7da278d7e9ebee7d04e13b92564`. The local branch contains it and is 17 commits ahead. `git merge-tree --write-tree origin/main HEAD` completed cleanly and returned the exact local HEAD tree. The index is empty.
- GitHub [PR #29](https://github.com/tamasprincz97-dot/Outbox/pull/29) is open and reported `mergeable=true`, `mergeable_state=clean`. Its published head is `c1ce58e` with five successful GitHub jobs for SingleTable, Split, the MassTransit version floor, packing, and BenchmarkDotNet dry runs. Three Latchkey checks were neutral or skipped. The four local commits have no remote CI evidence. The solution and dry-run jobs do not directly exercise the stand-alone E2E harness or the Shipping broker replay. Prior isolated Release builds and scoped runtime evidence are linked below.
- Recommendation for a merge that includes this work. Finish the scoped documentation review, commit those docs on their own, update PR #29 with the intended commits, and wait for CI on that exact head before merging. The current published PR would omit the local work if merged as it stands. No commit, push or merge was performed in this review turn.

## Local changes and commit recommendation

Prepare one documentation commit for the EGM runbook and ledger, the two repaired first-pass references in the original handoff, and this checkpoint if the user requests a commit. These are this turn's changes. Keep the existing dirty edits outside the PR update.

| Group | Verified disposition |
| --- | --- |
| Codec, comparison, and producer benchmark changes | All 13 dirty benchmark files in the three directories match blobs in the published `f6ce56e381da611d97e442d483a24050f7be5db9`. Port selected paths separately if these tools are needed on core, then verify builds and CLI entry points. A whole-branch merge preview exposed eight conflicts, including four in the newer E2E harness. |
| First-pass reports and data | The nine loose docs and data files and the measurement-plan link match `f6ce56e`. The handoff's writer and codec links now point to that immutable revision. The archived plan still describes the older CLI, lock, and benchmark behavior. |
| Allocation CI and UUID probe | The new workflow and probe source match `f6ce56e`. The workflow, Latchkey deletion and CI portions of release notes make a separate CI change. The new workflow's only trigger is `workflow_dispatch`, so GitHub requires its presence on the default branch before manual dispatch. The existing allocation-waiver marker in `ci/comparison-report.sh` is Latchkey-PR-specific. The UUID probe and its command registration belong together in a benchmark tooling change. |
| README chart and E10 | The README numbers match the historical matrices. Before committing that section, label the 100-event business-transaction and burst workload, and restrict the 75–80% figure to its matching historical paced comparison. Current matched-load guidance and figures are already committed. E10's warning suppression is an independent benchmark maintenance patch for the two deliberate `Lanes` calls. |
| `auto-vasarlas/` | Independent nested Git repository. Exclude from Outbox staging. |

[Published first pass](https://github.com/tamasprincz97-dot/Outbox/tree/f6ce56e381da611d97e442d483a24050f7be5db9) · [GitHub manual workflow trigger](https://docs.github.com/en/actions/reference/workflows-and-actions/events-that-trigger-workflows#workflow_dispatch)

## EGM and validation

The EGM review-loop used fresh Implementation Readiness and Codebase Details agents against the same Implementation Readiness standard. Shared reading list was the E2E README, `run-matrix.ps1`, and the local results and decisions. Rounds 8, 9 and 10 completed and had actionable findings. The revised 1,015-line runbook retains failed preflight attempts, pins retained and current EF binaries, supplies paired follow-up commands, guards Shipping replay baseline evidence, verifies ownership of the E12 database endpoint, and pins the codec driver and executable to the same published first-pass revision. It now distinguishes logical fixture versus stock settings, labels Kafka cadence 0/1 as equivalent with single-record polls, and explains E12's early-settlement observed p99 and approximate WAL per event.

All 32 PowerShell fences parsed, local relative document targets were checked, and `git diff --check` passed for this turn's documents. The historical EF binaries were checked read-only and retain 121 files each with matching application and provider hashes. No tests, builds, Docker changes or benchmarks ran during this review. [Runbook](e2e-local-validation-2026-12-04.md) · [Review ledger](goldfish_review_report.md)

Round 11 also completed with both reviewers. Their pending findings are to verify each timed arm against the build's canonical binary inventory, require both sides to pass every Kafka or codec confirmation pair before claiming matched-load latency rankings, identify E12's plain/partitioned results as combined layout and retention policy, and allocate and share the pause trace directory before the sampler starts. Complete E12 commit-cohort p99 requires extra capture. The report records these proposals at the user's compaction checkpoint. The fixes are pending, and EGM has yet to reach two consecutive clean rounds. On resumption resolve the applicable findings and start the next fresh review against the latest line range. [Round 11 findings](goldfish_review_report.md#round-11-and-compaction-checkpoint)

## Prior evidence and remaining work

- The prior Windows validation confirmed RabbitMQ at 1,500 offered events/s with 8 inbox workers, cap 4, 4 dispatcher batches, and 5 events per business transaction. Five of five 60-second windows passed at that rate. Median entry p99 was 38.23 ms and the worst half-window p99 was 78.36 ms. That topology passed only one of five windows at 3,000/s. The lower-concurrency configuration gave lower typical latency at 1,500/s and passed four of five. Production defaults were left as they were.
- The EF terminal-save regression tests and synthetic-context Shipping/PostgreSQL check passed in the prior scoped validation. They do not prove RabbitMQ transport settlement. Both E12 layouts passed the isolated 12-second partition smoke. This does not measure the throughput effect of partitioning. The pooled FIFO correctness check passed, and the timing/allocation A/B remains open.
- The full repository suite, live Shipping broker replay, the exact EF speed comparison, matched Kafka/Dekaf, storage layouts/writers/completions, distributed wakeups, no-reset/async-dispatch tuning, timed plain/partitioned E12, and pooled-lock timed metrics remain pending. The 1–7 s pause did not recur under the matching repeat and diagnostic arm. Its cause is still open. Keep local workloads serialized and preserve the original collision exclusion.
- Raw artifacts and focused test logs are under `C:/Users/tamas/AppData/Local/OutboxExperiments/execution-20261204T210205Z-8b19d5f6/`. Compact CSVs and diagrams are tracked. [Local measured results](e2e-local-results-and-decisions-2026-12-04.md) · [Original matrix and collision record](e2e-matrix-results-2026-12-04.md)

## Update 2026-12-06

- PR #29 was merged into `main` on 2026-12-04 at 23:43 as `2f4bc07`, with head `c1ce58e`. The four local commits `cc4c65c`, `f9b2a47`, `75c314a` and `96b6d60` are not in `main` and need a new pull request from `core-review-fixes`; updating #29 is no longer possible.
- EGM rounds 11 to 15 are resolved in the runbook ([ledger](goldfish_review_report.md#round-15)). The runbook gained canonical build inventories, per-series inventory checks, `Invoke-MatrixLogged`, the both-sides pace rule, an E12 build step pinned to `96b6d60`, and a controller-owned pause attempt directory. No round was clean yet; rounds 13 to 15 found only Minor or Nit items. Nothing was executed against Docker or the benchmark services.

