Status: resolved

# Goldfish Annotated Review Report

**Target** [PR 40 six-commit diff](https://github.com/tamasprincz97-dot/Outbox/compare/41ccb943cc744d0e3c4d438416f6d89110158479...6b230c4c56e69da2220619e9e842788773980277), lines 1–2,989. Base `41ccb943cc744d0e3c4d438416f6d89110158479`. Reviewed head `6b230c4c56e69da2220619e9e842788773980277`. All six commits carry the provided Claude session ID. [PR 40](https://github.com/tamasprincz97-dot/Outbox/pull/40)

Both fresh reviewers completed the full target against the EGM Implementation Readiness Standard. Implementation Readiness audited the measurement and decision paths. Codebase Details audited the notifier tests, N30 and its reporting. The user accepted all 11 findings. The implementation and validation below apply to the local changes based on `6b230c4`.

**Landing recommendation.** Hold adoption decisions, production promotion and the next full quiet-host matrix until the Lane B admission and analyzer blocker are fixed. The six commits provide useful measurement fields and focused tests. They do not change the production notifier, pooled AMQP wait, or phase deadline source.

## Prioritized findings and AI suggestions

### implementation-readiness-1-1 · Blocker · Final overload failures can disappear before the binary guard

**Reviewer** Implementation Readiness

**Discrepancy and evidence** Matrix stores a final run flagged for drops or a high scheduled-to-producer-commit p99 in `raw` and sets `summary=null`. The loader discards its outcome before the binary guard can see it. One final disturbed candidate round with drops and both screens false, paired with six passing rounds, gave six matched passes and `adopt` in both plan and exact modes. This reproduces the failure through the updated loader and classifier. [Disturbance classification](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/net11-runtime-async/matrix.py#L599) · [Ledger write](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/net11-runtime-async/matrix.py#L878) · [Loader](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/net11-runtime-async/analyze.py#L218) · [Binary guard](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/net11-runtime-async/analyze.py#L341)

**AI suggestion** PROPOSE FIX. Retain binary outcomes for final workload attempts separately from numeric eligibility. Pair them on the scheduled rounds and report coverage and exclusions. Regression-test the real ledger format, including an exhausted dropped run.

### elephant-1-1 · Major · Lane B accepts an unclean gate and ignores durable-only overload in rate search

**Reviewer** Elephant verification

**Discrepancy and evidence** A mocked `clean=False` gate followed by a passing run produced a final `complete` entry with its summary. The inverse also fails for actual capacity. Seven clean-gate reference rounds with the first-handler screen passing and the durable screen failing never step down. Drops send a reference run to `disturbed` and also prevent step-down. [Rate trigger](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/net11-runtime-async/matrix.py#L626) · [Pre-run check and admission](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/net11-runtime-async/matrix.py#L855)

**AI suggestion** PROPOSE FIX. Use gate validity for measurement eligibility. Retain the workload outcomes and let valid reference drops, sustained backlog or durable-screen failures drive the rate search. Preserve diagnostics for failed host probes.

### implementation-readiness-1-2 · Major · Verdict coverage counts pairs the decision cannot use

**Reviewer** Implementation Readiness

**Discrepancy and evidence** Q2 compares median relative CPU and p99 using fewer pairs than its coverage count can imply. With seven absolute p99 pairs and only one nonzero reference, both modes said `at least as good`. Independently, exact Q1 adopted when five of seven p99 effects were +10 ms and two were zero. That guard was marked `inconclusive` with p=0.0625 and a +10 ms median, but coverage only checked its raw pair count. [Pair construction](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/net11-runtime-async/analyze.py#L276) · [Exact verdict](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/net11-runtime-async/analyze.py#L319) · [Coverage](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/net11-runtime-async/analyze.py#L404) · [Q2 relative checks](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/net11-runtime-async/analyze.py#L455)

**AI suggestion** PROPOSE FIX. Track relative-pair counts for every relative decision and require effective guard coverage. Handle all-zero observed effects explicitly. Add tests for one usable relative pair and mixed ties with a material, inconclusive effect.

### implementation-readiness-1-3 · Major · The notifier summary compares different process windows

**Reviewer** Implementation Readiness

**Discrepancy and evidence** The new headline allocation and CPU cover load plus drain. The fixed 2026-12-09 baseline includes database verification. The quiet-host notifier summary still prints a numeric before/after B/msg delta and adjacent CPU figures directly from those fields. The analyzer's scope check does not protect this separate output. [Headline metric boundary](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/Outbox.EndToEnd/BenchmarkReport.cs#L282) · [Standalone summary](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/run-quiet-host.sh#L772)

**AI suggestion** PROPOSE FIX. Use verification-inclusive fields for both arms if their documented boundaries match, or print scopes and suppress unlike deltas. Keep workload and rate matching explicit.

### implementation-readiness-1-4 · Major · Async-commit diagnostics can pass a durable screen

**Reviewer** Implementation Readiness

**Discrepancy and evidence** The supported paced `--async-commit 1` experiment sets producer and inbox `synchronous_commit=off`. The durable gate checks pacing, counts and latency, so this run can report a durable pass on transaction return before a guaranteed WAL flush. This is a report-contract defect in a diagnostic configuration. [Durable screen](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/Outbox.EndToEnd/BenchmarkReport.cs#L178) · [Commit settings](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/Outbox.EndToEnd/Program.cs#L75) · [Diagnostic arm](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/Outbox.EndToEnd/run-quiet-session.ps1#L597) · [PostgreSQL asynchronous commit](https://www.postgresql.org/docs/current/wal-async-commit.html)

**AI suggestion** PROPOSE FIX. Emit an explicit not-applicable status for the durable gate when producer or inbox durability is disabled and retain timing as diagnostic.

### implementation-readiness-1-5 · Major · Provenance omits the SQL that creates the measured schema

**Reviewer** Implementation Readiness

**Discrepancy and evidence** Changing the copied `outbox.sql` without changing the DLLs or JSON sidecars leaves the output digest unchanged. The application loads that file or `outbox-split.sql` at startup. Reuse and verification can therefore certify binaries running a different workload. [Output hash](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/net11-runtime-async/matrix.py#L381) · [Copied SQL](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/Outbox.EndToEnd/Outbox.EndToEnd.csproj#L25) · [Schema selection](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/Outbox.EndToEnd/Program.cs#L92)

**AI suggestion** PROPOSE FIX. Fingerprint runtime assets used by each lane, including both schema files. Verify a changed copied schema invalidates a reused build and the verifier.

### implementation-readiness-1-6 · Major · Forced resume can lose historical provenance

**Reviewer** Implementation Readiness

**Discrepancy and evidence** `--force-resume` with matching inputs and changed output hashes bypasses the stop and replaces the stored output ID. History is appended only for input mismatches, so the verifier rejects earlier rows. A forced session upgrade from a provenance-less archive also leaves earlier untagged rows outside the accepted history. Both follow-up checks matter only on the explicit override path. [Resume update](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/net11-runtime-async/matrix.py#L445) · [Accepted history](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/net11-runtime-async/verify_arms.py#L447)

**AI suggestion** PROPOSE FIX. Record prior IDs, the override reason and the exact boundary for every override. Mark mixed segments and exclude cross-segment decision pairs. Either implement a narrowly scoped legacy prefix or refuse that override up front.

### codebase-details-1-1 · Major · The informational DotNext arm can flip the N30 headline

**Reviewer** Codebase Details

**Discrepancy and evidence** The item-level aggregate picks the best timing state among all arms before detailed advice marks DotNext informational. A synthetic report with WakeEvent 20% slower at equal allocation and DotNext 25% faster read `faster` at item level while all four WakeEvent cases said `revert`. [Timing aggregate](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/Outbox.Micro/micro.py#L347) · [Headline and row advice](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/Outbox.Micro/micro.py#L430)

**AI suggestion** PROPOSE FIX. Exclude informational arms from an item's decision aggregate when decision-bearing arms exist. Keep their per-case results and test the opposite-sign example.

### codebase-details-1-2 · Major · Four N30 lanes exercise four notifiers

**Reviewer** Codebase Details

**Discrepancy and evidence** N30 creates a notifier per lane. Production with `ConcurrentBatches > 1` uses one notifier through `OutboxWakeRelay`. Four independent streams are a useful scale measurement, but cannot establish multi-batch relay behavior. [Topology claim](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/Princz.Outbox.Benchmark/Benchmarks/Micro/NotifierArmsBenchmarks.cs#L32) · [Benchmark setup](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/Princz.Outbox.Benchmark/Benchmarks/Micro/NotifierArmsBenchmarks.cs#L210) · [Production topology](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/Princz.Outbox/Outbox/BackgroundService/OutboxBackgroundService.cs#L36)

**AI suggestion** PROPOSE FIX. Label the multi-lane case independent notifier streams. Use a shared relay case such as N27 for production multi-batch timing or topology-specific decisions.

### codebase-details-1-3 · Major · Inline-continuation tests can pass because xUnit posts the continuation

**Reviewer** Codebase Details

**Discrepancy and evidence** Both `WaitThenBlock` methods await with scheduling-context capture enabled. The reviewer verified that the pinned xUnit 2.9.3 test invoker installs `AsyncTestSyncContext`, whose `Post` queues the work. That can keep the signal or cancel thread unblocked even if the source's asynchronous-continuations option is switched off. The regression test for the separate cancellation-before-registration ordering also remains open. [Inline tests](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/Princz.Outbox.Test/TestCases/AsyncWakeEventContractTests.cs#L333) · [Registration race stress](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/Princz.Outbox.Test/TestCases/AsyncWakeEventContractTests.cs#L159) · [Waiter publication](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/Princz.Outbox/Threading/AsyncWakeEvent.cs#L95)

**AI suggestion** PROPOSE FIX. Register the test awaits without capturing the scheduling context. Assert the exact continuation contract and prove the test catches a source configured to run inline. Add a barrier case that orders cancellation completion before signal and before registration.

### codebase-details-1-4 · Nit · N30's stated keep/revert rule disagrees with the reporter

**Reviewer** Codebase Details

**Discrepancy and evidence** The source and guide say a slower arm or extra allocation means revert. The reporter leaves slower-but-smaller and faster-but-larger trade-offs to the owner, and it can issue a verdict when A/A is missing. [Stated rule](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/Princz.Outbox.Benchmark/Benchmarks/Micro/NotifierArmsBenchmarks.cs#L36) · [Advice rules](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/Outbox.Micro/micro.py#L191) · [A/A threshold](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/Outbox.Micro/micro.py#L291)

**AI suggestion** PROPOSE FIX. Describe the actual trade-off policy and make the lack of same-cell A/A explicit. If A/A is mandatory for a decision, withhold advice when the control is absent.

## Earlier review status and next steps

1. Fix the ledger-to-analysis blocker and the host-gate/rate-search path together. Expand the regression test from synthetic summaries to the ledger emitted by the runner. Cover seven rounds with an exhausted final drop, a valid durable-only failure, a pre-run gate failure and a retry that succeeds. Preserve failed attempts in the report.
2. Require decision-specific coverage and comparable measurement windows. Keep the 2026-12-09 snapshot as legacy evidence and replay it to establish the migration result. The revised exact/s2c replay says AMQP 1.0 `do not adopt` (3/7 screen failures versus 0/7), Dekaf `inconclusive` (3 Lane B pairs) and NATS `adopt` under the implemented rule. Lane A still shows 262.3, 201.4 and 114.5 B/msg savings respectively. These are legacy session results, with no durable screen in that session. [Analyzer at the reviewed revision](https://github.com/tamasprincz97-dot/Outbox/blob/6b230c4c56e69da2220619e9e842788773980277/benchmarks/net11-runtime-async/analyze.py)
3. Complete the provenance fixes before reusing a benchmark session. The prior simple changed-source/DLL reuse hole is addressed by build and session digests. The findings above apply to output assets and explicit overrides. Keep the existing immutable analysis snapshot for replay.
4. Fix and prove the notifier contract tests, then run a scoped N30/P08/N27 comparison. The new randomized registration stress accepts either winner. It leaves the deterministic cancellation-before-signal case and the public completed-but-unread wait behavior from the previous review unresolved. Preserve the existing channel as the baseline. The pooled AMQP wait and real broker coverage remain a separate decision.

## Verification

- At head `6b230c4`, both GitHub workflows passed, including MassTransit floor, both storage variants, packaging, and the benchmark dry run. The previously observed phase-deadline failure did not recur at this head. [Build, test and pack](https://github.com/tamasprincz97-dot/Outbox/actions/runs/48960512276) · [Benchmark dry run](https://github.com/tamasprincz97-dot/Outbox/actions/runs/48960512263)
- Locally, .NET 10 passed all 31 targeted notifier contract, phase deadline and `DeadlineWait` tests. Python discovery ran 145 runtime-async tests with 139 passing and six skips, and 34 micro-reporter tests passed. The original snapshot verified 371 Lane A/B records and 45 seeded orders. The focused analyzer, gate, provenance and N30 examples were in-memory or scratch probes. No fresh broker throughput or quiet-host measurements were made.

## EGM checkpoint

One round completed with one Blocker, nine Major findings and one Nit. The frozen target records the findings at the reviewed head. All 11 repairs were applied in the attached Outbox worktree, with zero contested, escalated, declined or unaddressed Round 1 findings. Round 2 requires an explicit instruction after this resolution checkpoint.

## Resolution verification

- **Admission and decisions.** The analysis reads final eligible screen outcomes from the ledger even when a workload overrun excluded its numeric summary. The exhausted dropped-message regression now reports 1/7 candidate failures versus 0/7 reference failures under both rules. A successful retry supplies that round's verdict, with its earlier attempt in diagnostics. An unclean host gate withholds eligibility. A valid reference drop or durable-screen failure counts toward the rate threshold. Relative inputs now need six usable relative pairs, and materially inconclusive exact guards with too few nonzero effects block an affirmative verdict.
- **Reports and provenance.** The quiet-host summary displays measured scopes and suppresses allocation deltas across different windows. A synthetic report emitted `n/a` for unlike windows and `-10 B/msg` for the same windows. The end-to-end harness compiled with the durable gate marked inapplicable for async-commit diagnostic runs. Runtime fingerprints include the shipped schema files. The verifier checks IDs against historical run boundaries, and analysis excludes earlier forced-resume segments. Sessions with runs and no provenance need a new session.
- **Notifier and N30.** The notifier registers cancellation before publishing a waiter. A deterministic test orders cancellation completion before signal and registration. The two no-inline tests now await without the test runner's scheduling context. In scratch builds, both tests failed with asynchronous continuations disabled, and the barrier test failed with the old queue-before-registration ordering. N30 excludes DotNext from decision summaries and withholds WakeEvent advice without same-case A/A. Its four-lane case is documented as four independent streams.
- **Tests and replay.** All 52 focused .NET 10 tests passed. Runtime-async Python discovery passed 146 tests and skipped six. All 35 micro-reporter tests and 16 N30 BenchmarkDotNet dry cases passed. The end-to-end Release build, Bash syntax check and `git diff --check` passed. The archive verifier checked 371 Lane A/B records and 45 seeded orders. The exact/s2c replay now returns Q1 `do not adopt` for AMQP 1.0 and `inconclusive` for both Dekaf and NATS. For NATS, Gen0 has too few nonzero paired effects. The 114.5 B/msg Lane A saving is unchanged. [Replay commands](#reproduce-the-archived-replay)
- **Scope.** The evidence covers a build, tests, dry cases and archive replay. Fresh broker throughput and quiet-host timings remain follow-up measurements.


## Follow-up: rate floor and workload deadline (external review P1a, P1b)

- **No surviving rate.** Analysis no longer takes the lowest attempted rate. It rejects every rate in `session.json` `stepDowns`. The runner now also records `rateSearch` per transport, with either the accepted rate or `no sustained rate` at the floor. When the reference fails down to 500 messages/s, or the session stops between a step-down and the next rate's first round, every lane B input is `no rate` and Q1/Q2 are `inconclusive`.
- **Exhausted workload deadline.** The end-to-end partial report records `incompleteReason` (`workloadDeadline` or `error`). For a deadline, it also records `workloadDeadline` with the phase, the limit, and the settled and unfinished counts. The runner stores the class of every run without a report in the ledger as `workload`.
  - **Overload.** A deadline with unfinished messages after some settled, behind a clean gate, is overload. It is a failed sustainable and durable screen in that round. A reference overload also counts toward the step-down.
  - **Unresolved.** These cases are unresolved: exit 124, a partial report without the field, a deadline with no settlement, or overload behind an unclean gate. Each makes the binary guards of its arm's comparisons `inconclusive (unresolved timeout)`. If the arm is the reference, it does so for every comparison.
  - **Infrastructure.** A recorded `error` or a crash without a partial report is infrastructure. It is a missing run and never a screen failure.
- **Unchanged.** The decisions above still hold: strict binary outcomes, at least six usable pairs, "not recorded" for an absent guard, and no mixed scopes. The 2026-12-09 snapshot replay is unchanged under both rules. The reviewer's floor and timeout sessions now give `inconclusive` and the control still gives `adopt`. These cases, the overload, infrastructure and reference cases, and a stop after a step-down are regression tests in `test_sessions.py` (`DecisionRegressionTests`) and `test_verdicts.py`.

## Follow-up: the external review's contract and tooling findings

- **Signal after a completed wait (P2).** `AsyncWakeEvent` now resets the event when the woken wait *completes*, not when its result is read. A signal hands the waiter to the thread pool as an `IThreadPoolWorkItem`, which resets the state with a full fence and then completes the wait, so a signal that sees the wait completed wakes the next one, read or not. It still allocates nothing per suspended wake (N30 smoke: 0 B, against the channel's 96 B). This closes point 4's completed-but-unread case above. `AsyncWakeEventContractTests` case 10 runs the review's sequence through `IOutboxNotifier` against `OutboxNotifier` and the ab913e8 channel baseline, and adds a 10,000-round cross-thread stress.
- **Canceled task's exception (P2).** `DeadlineWait` passes on the same `OperationCanceledException` instance a suspended task was canceled with, as `Task.WaitAsync` and its own fast path do. `DeadlineWaitTests` checks suspended and completed tasks with `Assert.Same` against BCL `WaitAsync`.
- **Forced rebuild (P2).** `verify_arms.py` checks each run against the arm checks of its own build generation. `matrix.py` keeps the arm checks of a generation that a `--force-resume` ends. An unexplained rebuild is still rejected.
- **Crash, then a successful retry (P2).** An attempt that crashed without output and is followed by the next attempt of the same cell is a printed note. Attempt order is checked for every cell, and a cell whose final attempt has no artifacts still fails.
- **Outer resume across sources (P2).** `run-quiet-host.sh` records each step's commit and dirty-tree digest in `sources.tsv`. `--resume` exits 2 before it skips a step from another source, and the manifest names each step's source.
- **Verdict after a failed verification.** When `verify_arms` fails, the wrapper writes `analyze-exact.UNVERIFIED.md` ("NOT A VALID VERDICT") instead of `analyze-exact.md`, and the step fails.
- **Open.** These have no quiet-host timing yet: the wake's thread-pool hop moved into the waiter's own work item, which could shift N30, P08 or N27 latency. The partial report's new fields have not come from a real broker run yet. The archived f1-tier-on session needs its raw tarball to re-verify.

## Reproduce the archived replay

Run from the repository root at the revision containing this report.

~~~sh
python -B benchmarks/net11-runtime-async/verify_arms.py docs/performance/data/net11-runtime-async-2026-12-09
python -B benchmarks/net11-runtime-async/analyze.py docs/performance/data/net11-runtime-async-2026-12-09 --rule exact --clean s2c --no-write
~~~
