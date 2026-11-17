# Micro-benchmark methodology review

## 1. Verdict

The paired, process-per-case design is sound for effects that are much larger than the noise between processes. Gains above about 35% gave the same verdict on CI and on the Ryzen workstation, so items of that size can be decided on a `shared` host with 10 rounds. The noise that dominates is not host drift but whole processes landing in different speed modes, which pairing by round does not cancel. So a 5-round CI result cannot settle an item whose effect is smaller than the gap between modes (about 15-35% here). The dispatcher session cannot confirm a gain below about 13%. The `dedicated` and `bare-metal` classes are assertions until an A/A arm calibrates them: no tuned host run exists yet (windows-host.md:10).

## 2. Findings, highest first

### F1 (high). Each process lands in its own speed mode, and the per-round pairing does not cancel it

**Problem.** The design assumes "a slow round lands on both" arms (MicroBenchmark.cs:18-21, docs/handover-2026-11-16-micro-results.md:45, the micro.py docstring). The data shows otherwise. Each arm runs in its own process (`--launchCount 1`), and the slow mode belongs to one arm's process, not to a moment in time. micro.py `load()` (lines 121-139) keeps one median per process and has no check for modes.

**Evidence** (results/micro/results/*-report-full.json):
- **Within a process the samples are tight.** StdErr/median is 0.04% / 0.12% / 0.6% at p10/p50/p90. Only 2 of 1010 cases have a CV above 10%.
- **Across rounds the medians are not.** The CV of the round medians is 0.12% / 1.06% / 12.5% at p10/p50/p90 over 101 cells. So the spread between processes is about 9 times the within-process error at the median, and about 20 times at p90.
- **The modes do not line up within a round:**
  - M24 OutValues runs at about 1281 ns in rounds 1, 5, 6, 8 and 9, and about 1125 ns in the other rounds. Its Control stays at 1122-1130 ns in every round.
  - M10 FetchOnce has modes at about 8.75, 10.7 and 12.2 us.
  - M07 Sequential is 17,218 ns in round 10, while Control in the same round is 4,451 ns.
  - M18 round 6: Control 440 ns against SkipInit 373 ns.
  - M19 rounds 7 and 9: Forced about 442 ns against Control about 375 ns.
  - N04 Control is about 9,340 ns in rounds 1, 5 and 9 and about 5,800 ns in the others. Rounds 3 and 7 have the same arm order, so the modes do not come from the order.
  - N04 FetchWhenRead is 5,083 ns in round 1 against about 1,280 ns in the others.
- **Consequence on CI.** The 5-round CI run needs all 5 rounds ahead (ceil(0.9 x 5) = 5).
  - M10 got "keep, record as measured" at +16.3% (+13.4 to +30.8, 5/5). The wide range points to a mix of modes, and the workstation shows -29.0% to +18.6% (5/10).
  - M24 got "reconsider" at +10.8% (5/5) on CI and -7.0% (3/10) on the workstation. Part of that flip is the host: the absolute times differ about twofold (M24 Control is 2,328 ns on CI and 1,125 ns on the workstation).

**What it can do to a verdict.** On 10 rounds the 9-of-10 allowance absorbed the single odd processes (M07 round 10, N05 round 7). The resulting errors were conservative "no difference shown" results. On 5 rounds:
- one odd process removes a real "faster";
- an arm with two speeds can come out 5/5 by chance.

The decision table (handover lines 137 and 142) already turns such 5/5 results into "keep, record as measured" (M10) and "reconsider" (M24). The median column also hides that the code really has two speeds.

**Smallest fix.**
1. In micro.py, flag an arm when the max/min of its round medians is above about 1.15, or when a round median deviates from the arm's median by more than the threshold, while every round's within-process CV is below 2%. The CV is already in the full JSON.
2. Print "launch modes: owner decides" with the round medians, and keep flagged arms out of `recommend()`.
3. Require 10 or more rounds before "keep, record as measured" or "reconsider".
4. Correct the "lands on both" sentences.
5. Investigate flagged arms only: more launches, DisassemblyDiagnoser, or a DOTNET_TieredPGO=0 sensitivity job.

### F2 (medium). The dispatcher session counts the range width twice and runs all base launches before all head launches

**Problem.**
- **The floor.** `_judge_ranges` (gates.py:173-198) needs the ranges apart and also needs the median gain to reach `max(threshold, spread(a), spread(b))`, where `spread` is (max - min)/median (gates.py:119-122). The width of the ranges is counted once in the non-overlap test and again as the floor.
- **The order.** Program.cs:24 uses `Job.Default.WithLaunchCount(5)` with no Round parameter and no orderer. results/session.log shows the order base Sync (line 14), base Async (540), head Sync (1047), head Async (1582). The two arms of one benchmark run about ten launches apart, so drift lands on one job only.

**Evidence.**
- SynchronousPublish base launches are 6540, 6542, 5802, 5797 and 5818 ns. Head launches are 5377, 5264, 5291, 5473 and 5361 ns.
- Every head launch beats every base launch: the smallest gap is 5797/5473 = +5.9%, and the median gain is 7.8%. The verdict is still "no difference shown, noise floor 12.8%" (results/micro-report.md:120).
- The two slow base launches are launches 1 and 2 of the first case in the session (session.log:98-112 and 206-219). That is a time trend, not noise of the arm.
- A complete 5-against-5 separation already has an exact Mann-Whitney p = 2/252, about 0.008.
- CI judged the same benchmark faster by 12.5% with a floor of 2.6%.
- test_gates.py:151-154 locks in the current behaviour.

**What it can do to a verdict.** It gives false "no difference" results, never a false "faster". The session is the only check that a prototype's gain reaches library code (handover lines 35, 131 and 152). On this host it denied that check its answer for one of the two rows.

**Smallest fix.**
1. Once the ranges are apart, decide on the gap between the ranges: `min(base)/max(head) - 1 >= max(threshold, min_gain)`. Update test_gates.py:151-154 to match.
2. Then interleave the jobs: give DispatchBenchmarks a Round parameter, LaunchCount 1, and an orderer that alternates base and head within a round and flips which one goes first. Judge the session paired.
   - gates.py `run` cannot be reused for this, because it is Linux-only.
   - BDN's default ordering keeps each job's cases together, so the orderer must group by everything except the job.

### F3 (medium). M15's allocation saving rests on a presized list that the store does not use

**Problem.** Both M15 arms use `new List<...>(Rows)` and the frozen literal "broker said no" (HolderBenchmarks.cs:395 and :403). The production code at NpgsqlOutboxStore.cs:257 uses `new List<OutboxDeadLetter>()`, which grows by doubling, and reads a new Error string for every row.

**Evidence.** The report shows 65,592 B against 41,016 B (-37%), recommended "apply". When the list grows by doubling from 4 to 1024, the backing arrays total 2,044 elements:
- Control: 2,044 x 8 B plus 1024 x 56 B objects, about 73.7 KB.
- ValueRows: 2,044 x 40 B, about 81.8 KB.

So a value-row port into the store as it is written today would allocate about 11% more, not 37% less. The per-row strings cost the same bytes in both arms, but they shrink the relative saving. The audit (line 27) excludes them from its estimate. Above about 2,048 rows the value array reaches the LOH. That is minor here, because the only real caller defaults to limit 50 (samples/Orders.Api/Program.cs:96).

**What it can do to a verdict.** It supports "apply" for a breaking change to a public type with an allocation number that reverses under the production growth pattern. The time result under that pattern has not been measured.

**Smallest fix.** Build both arms with `new List<...>()`. Optionally add a third arm presized from `limit`. Use a per-row string. Change the M15 rows in micro-optimization-audit.md and in the handover to say that the saving requires presizing in GetDeadLettersAsync.

### F4 (medium). The host-class thresholds are asserted, not calibrated, and the host check measures the wrong statistic

**Problem.**
- gates.py:39 hard-codes HOST_CLASSES as shared 5%, dedicated 3% and bare-metal 1%, with no measurement behind the values.
- No benchmark has an A/A arm, a second copy of Control.
- dedicated-host.md Step 7 (lines 148-153) and the handover's "How quiet the runner was" (lines 38-45) justify the class with the (max - min)/median of the controls' absolute times. The verdict, however, uses the per-round ratio. The absolute spread mostly measures the process modes from F1.

**Evidence.**
- M06 RefReadonly is ahead in 10 of 10 rounds at +1.6% to +1.9% and gets "no difference shown".
- M13 is behind in 10 of 10 rounds at -3.3% to -4.6% (micro-report.md:66 and :73).
- M06 gained +4.5% on CI and +1.8% on the Ryzen. Sending it to a 3% host (handover line 153) therefore may not settle it.

**What it can do to a verdict.** No wrong verdict is shown; the misses are conservative. But the method cannot state its false-positive rate on any host, and "move to a quieter host" is a promise that has not been tested.

**Smallest fix.**
1. Add an A/A method to 3-4 classes: a ~500 ns item (M06), a ~1.5 us item (M09), and a microsecond item with known modes (M20 or M03).
2. Report each A/A arm's per-round ratio range and verdict, and set the threshold for a host from the observed A/A median gains, for example at least twice the worst one.
3. In Step 7 and in the handover, replace the absolute spread of the controls with the A/A ratio spread. Keep the absolute spread as the diagnostic for modes.

### F5 (medium). The time budget goes into iterations within a process, where the variance is not

**Problem.** ci/micro-measure.sh:22-24 runs `--launchCount 1 --warmupCount 6 --iterationCount 12 --iterationTime 250`, plus BDN's pilot stage (about 1.75 s), jitting and process start.

**Evidence.**
- The run took "Global total time: 01:52:17 (6737.55 sec), executed benchmarks: 1010", which is 6.7 s per case (BenchmarkRun-20261116-173810.log).
- Warm-up is already flat from its first iteration (about 321.8-323.3 ns/op in warm-up against 320.6-325.4 ns/op measured in the sampled case).
- The outlier processes are flat across all 12 iterations: N04 round 1 runs 5065-5095 ns. More warm-up does not remove the modes.
- The verdict uses only the per-round ratios (gates.py:141-170).

**What it can do to a verdict.** None directly. But about two thirds of each case goes into shrinking an error that is already negligible (0.12% at the median), while the number of independent processes, which carries the decision, stays at 5 or 10.

The realistic gain is about 1.5-2.5 times as many rounds in the same wall time, because the pilot, jitting and process start do not shrink. That does not lower the fixed threshold, so M06, M09 and M21 stay unresolved on a shared host.

**Smallest fix.**
1. A/B the schedule on three items: one fast, one slow, and one with a wide spread between rounds.
2. If the round medians do not change and warm-up stays flat, switch to `--warmupCount 3 --iterationCount 6`, with `--iterationTime` between 100 and 250.
3. Raise OUTBOX_MICRO_ROUNDS to use the time saved, and keep the within-process CV in the report as a sanity column.

### F6 (medium). The CI job cannot finish the 10 rounds the rule is designed for

**Problem.** .latchkey/workflows/micro.yml:42 sets `timeout-minutes: 120`. Its `rounds` input (lines 12-14) only says "at least 5".

**Evidence.**
- README.md:68 gives 58 minutes for 5 rounds plus 9 minutes for the session.
- dedicated-host.md:121 says "plan two hours for ten".
- The workstation took 1h52m for the micro cases alone.
- 10 rounds on the hosted runner therefore comes to about 116 minutes of micro cases, plus the session, the tests, the base-commit fetch and the builds. That is over 120 minutes.

**What it can do to a verdict.** A manual run with rounds=10 is killed after about two hours, and the Report step never runs. The 5-round fallback forces the strictest form of the rule, which makes F1 worse.

**Smallest fix.** Set timeout-minutes to about 15 + 13 x rounds, with a minimum of 120. Or cap the input and state in the input description and in README.md that 10 rounds needs about 2h15m on the hosted runner. Splitting the run into shards per class that each report is the larger alternative.

### F7 (low). The rule demands every round for "slower" but only 9 of 10 for "faster", and the tests do not cover micro's edge paths

**Problem.**
- gates.py:151-154 declares WORSE only when `behind == len(gains)`. MET uses `ahead_share` (gates.py:162-164), which micro.py:150 sets to 0.9.
- An applied item that is behind in 9 of 10 rounds by 20% therefore reads LEVEL, and `recommend()` (micro.py:101-102) says "keep unless the old code reads better".
- test_micro.py builds every judged case with 5 rounds. At 5 rounds ahead_share 0.9 still needs 5 of 5, so dropping `ahead_share` at micro.py:150 would fail no test.
- No test calls `judge_session`, the session table in render, or `item_state`.

**Evidence.** No arm in either run sits in the affected band, which is behind in exactly 9 of 10 with a loss at or above the threshold. M13 (0/10, -4.1%) is under the threshold, and M24 (3/10) is outside the band.

**What it can do to a verdict.** Nothing so far. Later, it could keep a regression in the library because a single process happened to land in a fast mode.

**Smallest fix.**
1. Compute `rounds_needed` before the WORSE test and use `behind >= rounds_needed and -middle >= threshold`. The default ahead_share of 1.0 keeps the Gates unchanged.
2. Add test_micro cases:
   - 10 rounds, 1 behind, a gain of at least 5%: FASTER;
   - 10 rounds, 9 behind by 20%: SLOWER and "revert" for an applied item;
   - the candidate missing 1 of 10 rounds: judged on the 9 shared rounds;
   - `judge_session` on a temporary BDN directory.
3. Update "behind in every round" in the README and in the `render()` header.

### F8 (low). Several controls or arms are not the code they claim to be

None of these flips a current decision, but each distorts a reported size.
- **N09 JsonWriterSlot.**
  - Control's policy creates writers with default options (validation on) and returns `true` without parking (NewIdeaBenchmarks.cs:244-248).
  - The library parks every returned writer with `Reset(ParkingBuffer.Instance)` and uses SkipValidation = true (SystemTextJsonOutboxSerializer.cs:18-27 and 76-93).
  - The ThreadSlot arm leaves a `[ThreadStatic]` writer bound to the caller's buffer, and a static slot cannot honour per-instance options.
  - The two gaps pull the ratio in opposite directions, so the +6.7% is roughly unchanged. CI showed +2.6% (4/5), and the handover already says "drop, or settle on a quieter host".
  - Fix before the dedicated-host re-run: give both arms the library's options and the parking Reset, and make the slot per serializer instance.
- **N12 PhaseTimestamps.**
  - Control reads the clock nine times (NewIdeaBenchmarks.cs:335-342), because each one-argument GetElapsedTime reads it again. A committed batch in OutboxDispatcher reads it eight times; the ninth read at :236 happens only when `!saved`.
  - So the +38.9% compares 9 reads to 5, while the common path saves 3 reads, not 4.
  - Fix: put the rollback read behind a condition, or describe the result as the rollback path.
- **N07 TimeOrderedCheck.**
  - Now, Skew and MaxAge are static readonly and the same for every id (NewIdeaBenchmarks.cs:157-158). Control costs 0.585 ns per id against 0.37 ns per id for the bare clock read (M19 Control), so the bound arithmetic is hoisted out of the loop.
  - That case matches the interceptor's batch loop (OutboxSaveChangesInterceptor.cs:214-218) but not the per-call unit-of-work path.
  - Fix: add a second case with a per-id `now`. The verdict cannot flip, because a fresh `now` only raises Control's cost.
- **M12, N13, N16, N17 lock items.**
  - All run on one thread (HolderBenchmarks.cs:259-289; NewIdeaBenchmarks.cs:393-405, 553-592 and 605-633).
  - Contention would widen the gap for M12, N13 and N17. N16 stays open, because its Interlocked moves inside the lock (line 580).
  - Fix: extend the caveat at micro-optimization-audit.md:395 to these items. Optionally add one contended probe for N16 only.
- **N21 ClockPerMessage.**
  - It is measured only at 128 ids per unit (PersistenceBenchmarks.cs:92). At 1 id the arm saves nothing and adds a compare.
  - Fix: add `[Params(1, 128)]` and report the gain per message, as the audit does.
- **Ownership copies and M05.**
  - M09 and N01 throw inline and rent by hand, where the library uses SpanOwner and ThrowHelper (NpgsqlOutboxReadBatch.cs:162-184). Both arms share these sites, so no verdict moves.
  - M05's Control drops a never-taken growth compare, which slightly understates the +17.8%.
  - Fix: correct the "as the library has it" comment, or copy RequireOwned verbatim. RequireOwned is private, so InternalsVisibleTo cannot be used to call it.

### F9 (low). Rows = 1024 is described as the default batch size

**Problem.** MicroBenchmark.cs:27 says 1024 is "the batch size the dispatcher's defaults reach". OutboxOptions.cs:49 sets BatchSize = 100 and :52 sets MaxBatchSize = 1000.

**Evidence and impact.** No layout item checks whether its ratio holds at 100 rows. M20's arms sit at 64 KB and 56 KB, both above the 48 KB L1D, so the cache-edge explanation is not supported. M04 and M07 are applied, and M20 is left out for compatibility reasons, so no decision moves.

**Smallest fix.** Fix the comment so it calls 1024 the large-batch case. For layout items that will decide something, add `[Params(100, 1024)]`.

### F10 (low). `--noOverheadEvaluation` is justified by a comment that is wrong for the nanosecond classes

**Problem.** ci/micro-measure.sh:20-21 says every case is "a loop of microseconds". Several cases are single calls: N03 Count=1 (10.8 to 5.2 ns), N19 (14.5 ns), N20 (54.1 to 17.0 ns), N02 (71.4 to 26.2 ns) and M14 (74.2 to 38.5 ns).

**Impact.** The harness overhead is under about 1 ns per operation, so it shifts these ratios by well under one point. Every nanosecond arm gains 47-98%.

**Smallest fix.** Correct the comment. Loop these classes over Rows, or use OperationsPerInvoke. Do not turn overhead evaluation on globally, because it adds variance.

### F11 (low). The runtime and GC configuration are neither pinned nor recorded

**Problem.**
- micro.yml:20-21 sets only DOTNET_NOLOGO and DOTNET_CLI_TELEMETRY_OPTOUT. micro-measure.sh sets no DOTNET_ variable.
- No project file sets TieredPGO, TieredCompilation or the GC mode, while Outbox.Gates.csproj:4 does pin the GC.
- The BDN header records only "GC=Concurrent Workstation" (results/micro.log:42-43), not the tiering or PGO state.
- micro.py reads only the median and the bytes, not the Gen0/Gen1 columns. M15 Control has Gen1 0.775 per 1000 ops against 0 for ValueRows.

**Impact.** An inherited DOTNET_* variable reaches every child process unrecorded. That matters when a disagreement between CI and the workstation (F1) has to be explained afterwards. Both arms share the environment, so a verdict on one host is unaffected.

**Smallest fix.** Have micro-measure.sh write `env | grep -E '^(DOTNET|COMPlus)_'` into the results directory. Put the GC mode from the CSV into the micro-report header. Optionally carry Gen0 and Gen1 for items whose allocation changes.

### F12 (low). Documentation and host-script accuracy

- **micro.yml:3** says control and candidate run "in one process". Each case runs in its own process: the log shows 1010 launches. This sentence leads a reader to rule out F1.
- **windows-host.md:78** presents `ReservedCpuSets` as something the kernel honours. It is undocumented on client Windows; the documented route is the IoT Enterprise CSP.
  - windows-host.ps1:44-46 only decodes the registry bytes and calls logical processors "cores".
  - The class is still gated by Step 7, so no verdict depends on this.
  - Fix: reword line 78, rename the output to "logical processors", and treat the Task Manager check at lines 97-99 as required.
- **windows-host.ps1 `restore`.**
  - It runs `powercfg /setactive SCHEME_CURRENT` (line 75), which does not bring back the plan that was active before `tune`.
  - Set-Setting writes the AC value into DC as well.
  - Get-Setting matches an English powercfg string, so on a localized Windows the backup is empty and the tuned values, boost off included, stay without a warning.
  - Fix: save the active scheme GUID from `powercfg /getactivescheme` and restore it, and throw in `tune` when a value reads as null.

## 3. What the method does well

- **Pairing and order.** Each arm runs in its own process, the arms of a round run back to back, and TurningOrderer flips the order every round. Every pair, including candidate against candidate, sees both orders equally often.
- **The decision statistic is robust.** It uses the median of the per-round ratios, and the 9-of-10 allowance absorbed the single odd processes in the 10-round run (M07 round 10, N05 round 7).
- **Errors lean conservative.** Every defect found produces a false "no difference shown" rather than a false "faster", except the 5/5 case on CI in F1.
- **The evidence is visible.** The report prints the per-round range and the ahead count beside each verdict. M07's "-286.8% to +7.2%" and the 17,217.8 ns maximum are shown, not hidden.
- **The docs are honest about known limits.** The unpaired session and the items near the threshold are disclosed, the latter are routed to a quieter host, and `recommend()` is advisory, with the owner deciding.
- **The host class is gated by measurement.** It follows the Step 7 spread check, not the tuning steps.
- **Large effects reproduce across two different CPUs.** Examples: M17 +40.8% against +45.1%, M11 +36.1% against +36.4%, N21 +96.6% against +94.6%.

## 4. Fixes in order

Status (2026-11-16): fixes 1 to 20 are applied in the harness, the report script and the docs, with no measurement yet. Two parts wait for one: fix 11's switch to the shorter schedule (the knobs `MICRO_WARMUP`, `MICRO_ITERATIONS` and `MICRO_ITERATION_TIME` exist for its A/B; the defaults are unchanged), and fix 10's derivation of the host thresholds from the A/A arms (the classes keep 5%, 3% and 1% until then).

1. Correct the "slow round lands on both" sentences in MicroBenchmark.cs:18-21, the micro.py docstring and handover line 45, and the "one process" header at micro.yml:3.
2. In micro.py, flag launch modes: the max/min of the round medians above about 1.15, or a round more than the threshold from the arm's median, while every within-process CV is below 2%. Print "launch modes: owner decides" with the round medians, and keep flagged arms out of `recommend()`.
3. Require 10 or more rounds for "keep, record as measured" and "reconsider". Re-open the CI-based M10 and M24 decisions (handover lines 137 and 142).
4. In gates.py `_judge_ranges`, decide on `min(base)/max(head) - 1 >= max(threshold, min_gain)` once the ranges are apart. Update test_gates.py:151-154.
5. In HolderBenchmarks M15, build both arms with `new List<...>()` and a per-row string. Correct the M15 rows in the audit and the handover.
6. Scale `timeout-minutes` in micro.yml with `rounds`, or cap the input, and document the limit in README.md.
7. In gates.py `_judge_rounds`, use `rounds_needed` for WORSE as well. Add the four test_micro cases from F7.
8. Have micro-measure.sh write the DOTNET_/COMPlus_ environment and the GC mode into the results directory and the report header.
9. Interleave the dispatcher session: Round parameter, LaunchCount 1, an orderer that alternates base and head and flips the first job, and a paired judgement.
10. Add A/A arms to M06, M09 and M20 (or M03). Derive the host threshold from them, and change dedicated-host.md Step 7 to the A/A ratio spread.
11. A/B the shorter schedule (`--warmupCount 3 --iterationCount 6`) on three items. If the medians hold, switch to it and raise OUTBOX_MICRO_ROUNDS.
12. Before the dedicated-host re-run, give both N09 arms the library's writer options and the parking Reset, with a slot per serializer instance.
13. Put N12's rollback clock read behind a condition, so Control reads eight times on the committed path.
14. Add `[Params(1, 128)]` to N21, and a per-id `now` case to N07.
15. Fix the Rows comment, and add `[Params(100, 1024)]` to the layout items that will decide something.
16. Extend the single-thread caveat at micro-optimization-audit.md:395 to M12, N13 and N16. Optionally add one contended probe for N16.
17. Correct the "as the library has it" comment on the ownership copies, and add the growth branch to M05's Control.
18. Correct the `--noOverheadEvaluation` comment in micro-measure.sh, and loop the nanosecond classes over Rows.
19. Reword windows-host.md:78, rename "cores" to "logical processors" in windows-host.ps1, and make the Task Manager check required.
20. Have windows-host.ps1 save and restore the active scheme GUID, read the powercfg values without matching English text, and throw on a null read.

Not run: no benchmark, test or build was run; this is a read-only review. The figures come from the verified findings and the existing results files. Two figures were not reproduced here: the permutation check over round pairings, and the BDN per-invocation overhead estimate.
