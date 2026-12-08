# Goldfish review, round 3: the Stage 1 plan (2026-12-08)

**Target:** [`protopromise-stage1-plan-2026-12-07.md`](protopromise-stage1-plan-2026-12-07.md) (full file, as of 472105d)

**Reviewers:** `implementation_readiness`, `codebase_details` (both implementation-readiness standard), `design_critic`
(feature-spec standard), `zoom_out` (zoom-out standard). All four completed, each in a fresh context, on Fable 5.2. This
round also read the Stage 1 code on `perf/protopromise-stage1` (`453112b`).

All four found section 2 (the builder, box, pool and counters) sound and matching the code and the v10.0.15 sources:

- the completion-visibility window;
- the `GetResult` pre-check;
- the clear, reset and return order;
- `MoveNext` run in place;
- the pool's single lock hold.

Every Blocker and Major is in section 3, the gates. Section 3 as written cannot produce a decision.

The round is not clean: one Blocker and nine Majors. Duplicates are merged below. The separate implementation review
(`protopromise-stage1-implementation-review-2026-12-07.md` on the implementation branch) raised items 1, 6 and 8
independently.

## Blocker

| # | Raised by | Plan lines | Discrepancy | Decision |
| --- | --- | --- | --- | --- |
| 1 | all four | 301-308, 322 | The time command has no `--p99-budget-ms`. The harness computes `sustainableScreen` only when the budget is positive (`BenchmarkReport.cs:80-88`, default 0 at `Settings.cs:149`), so every run reports null and the step-down never ends | PROPOSE FIX: add `--p99-budget-ms 100`, as `run-quiet-session.ps1:284` uses. The owner may change the value in `stage1-gates.md` before any run. A null screen marks a misconfigured run |

## Major

| # | Raised by | Plan lines | Discrepancy | Decision |
| --- | --- | --- | --- | --- |
| 2 | implementation_readiness, codebase_details (Nit) | 295-303 | No `--broker` (the default `rabbitmq` is AMQP 0.9.1, which Stage 1 leaves unchanged), no `--output`, no launch form. Dekaf defaults to MessagePack while the totals lane uses JSON. Rule 2 passes vacuously with no pool record | PROPOSE FIX: run once per transport with `rabbitmq-amqp10`, `kafka-dekaf`, `jetstream`. Use `--output` with a fresh file per run, and the `dotnet run` form. Rule 2 also requires the transport's record to have `rented` ≥ the measured message count |
| 3 | implementation_readiness, design_critic (Nit) | 286-290, 313-315 | The totals run is not a full command: `--publishers`, samples, iterations and output are missing, and the row selection is ambiguous. A run writes five samples, and no rule says how they become one value | PROPOSE FIX: give the full command with one row per invocation. A run's value is the median over its samples of `AllocatedBytesPerOperation / 100` at 8,192 B and `BatchSize` 100 |
| 4 | zoom_out, design_critic, implementation_readiness (Nit) | 228, 313-322 | Regression needs only "median worse than one A/A difference": no margin, no sign agreement. That is asymmetric with improvement. With four metrics and small gen0 counts over about 7 s, a no-effect candidate fails often. How rule 1's 50 B combines with the noise is unclear | PROPOSE FIX: symmetric rules. A regression needs the median worse than the noise and at least four of five effects adverse. The noise is the larger of the A/A difference and half the range of the five baseline runs. Rule 1 becomes one inequality: the median saving is at least 50 B/message and above the noise, with all five effects positive |
| 5 | design_critic | 304-309, 322 | At a sustained paced rate, throughput equals the offered rate for both builds, so the throughput clause is satisfied by construction. If the candidate fails the screen where the baseline passes, the step-down discards that regression | PROPOSE FIX: the rate is chosen from baseline runs only. A candidate run that fails the screen where its paired baseline passes is a regression. Throughput becomes a sanity check; p99, the screen and GC decide |
| 6 | codebase_details, design_critic (Nit), implementation_readiness (Nit) | 192-203, 296, 320 | `boxPools.delta` copies `peakRetained` and `peakOutstanding` from the final snapshot, so the peaks are lifetime values that include warm-up. `retained` is a difference and can be negative. The plan calls `delta` "the measured window's differences". JSON names are camelCase under `report.` | PROPOSE FIX (text only): state which fields are differences and that the peaks count from process start. Give the JSON paths and the record lookup by `+<Method>d__` |
| 7 | zoom_out, design_critic, implementation_readiness (Nit) | 170-173, 295-297, 320, 324 | The wide-concurrency run has no threshold and no place in the adopt rules, yet it expects drops that rule 2 would reject. It stays paced at 3,000/s, so 1,024 outstanding may never occur. A transport that fails only rule 2 has no stated remedy | PROPOSE FIX: the run is diagnostic, outside rule 2, and closed-loop (`--offered-rate 0`). A lifetime `peakOutstanding` above 256 shows the overflow was exercised. A rule-2-only failure falls back in Stage 1; retuning the cap is a later step |
| 8 | codebase_details | 264-282, 340-351 | `micro.py` changed but is not in the file table. The `SharedPoolGeneric` arms inherit P01/P04's `new` decision, so the report can print "apply" or "drop" for diagnostic arms | PROPOSE FIX: add the table row and an arm-level informational set in `micro.py` (code change on the implementation branch) |
| 9 | zoom_out | 264-297, 357-358 | The box profile (about ten 12-15 min windows, including two unchanged control brokers), the micro runs and the wide run feed no adopt rule. Section 5 runs them first | PROPOSE FIX: order the runs cheapest first, with an early stop: tests, then totals (a transport that fails stops there), then time pairs. The profile and micro runs happen on demand only, and the control-broker profiles are dropped |
| 10 | design_critic | 301-306, 335 | About 6.7 s after a 500-message warm-up may never promote the pooled boxes to gen2. The risk row says these pairs mitigate the gen2 and card-marking risk, which they may not exercise | PROPOSE FIX: state the limit. Rule 3 covers a short run, and the gen2 risk counts as exercised only if `gc.gen2` ≥ 1 over warm-up plus window. Otherwise the risk row says unmeasured |

## Nits

| Finding | Raised by | Decision |
| --- | --- | --- |
| Line references drifted by one after the added `using`; the dispatcher read is in `Observe`, not `Reap` | codebase_details | PROPOSE FIX: cite member names |
| Types table: the code has `_core`, `_moveNext` plus a `MoveNextAction` property, and `FullName ?? Name`; `BoxPoolCounters`, `BoxPoolSnapshot` and `Register` are not listed | codebase_details | PROPOSE FIX |
| `BoxPool.cs` has no header and is about 160 lines, not 60 | codebase_details | PROPOSE FIX |
| The delayed-consumption test does not assert that `Retained` returns to its prior value; the tests reflect on `ValueTask<int>._obj` | codebase_details | PROPOSE FIX: add the assertion on the implementation branch; name the reflection in the plan |
| P01/P04 generic arms share one `ValueTask<int>[]` field | codebase_details | PROPOSE FIX: reword |
| "The README's 3,000 messages/s point" names the wrong README | codebase_details | PROPOSE FIX |
| No commands for the micro runs or the profile, and `micro.py report` exits 2 on a P-only run | implementation_readiness | PROPOSE FIX: link the guide's commands; note the exit code |
| No statement of what a 50 B/message saving buys | zoom_out | PROPOSE FIX: one sentence, the expected gen0 drop per 20,000 messages |
| P07's subtraction also includes the outer loop's scheduling | implementation review | PROPOSE FIX: reword as the whole-loop cost minus the source's cost |
| Delete section 7 | zoom_out | CONTEST: the review loop maps each finding to its change there. It can shrink to links once the loop converges |
| The `Total` record and `afterWarmup`/`afterFinal` feed no gate | zoom_out | CONTEST: already implemented, cheap, and `afterFinal` carries the lifetime peaks that item 7 reads |

## Contested or escalated

Two Nits contested (above). None escalated.

## Next

Apply the fixes, then run round 4. Two consecutive clean rounds are needed. The cap is five rounds, so round 5 is the
last before the owner must accept or return the plan to drafting.
