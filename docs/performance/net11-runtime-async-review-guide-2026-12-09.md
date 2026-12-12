# Review guide: .NET 11 runtime-async results (2026-12-09)

This guide is for a reviewer, human or agent, who has not seen the session. The job is to check, independently,
whether the results and recommendations of the .NET 11 runtime-async experiment follow from the data. You need no
benchmark host: every number can be re-derived from files committed on branch `perf/net11-runtime-async`.

## 1. Background in five sentences

Princz.Outbox publishes stored messages through transport publishers. Stage 1 (merged to `main`) gave three
publishers (RabbitMQ AMQP 1.0, Kafka via Dekaf, NATS) a vendored shared-pool async method builder instead of the BCL
`PoolingAsyncValueTaskMethodBuilder`; 76 other library methods keep pooled builders too (at the session; 75 at HEAD since
155fb1f). .NET 11 adds "runtime async"
(`<Features>runtime-async=on</Features>`), where the JIT lowers async methods instead of the compiler. A probe showed
that under runtime async Roslyn ignores `[AsyncMethodBuilder]` unless the method also has
`[RuntimeAsyncMethodGeneration(false)]`. The experiment asks whether Stage 1 still pays on .NET 11 (Q1) and whether
runtime async could replace the pool on the publishers (Q2), and what else changes.

## 2. Materials

All paths are relative to the repository root on branch `perf/net11-runtime-async`.

| What | Path |
| --- | --- |
| Plan: arms, lanes, rules, implementation notes I1-I12 | `docs/performance/net11-runtime-async-plan-2026-12-09.md` |
| First-pass summary (has a corrections note at the top) | `docs/performance/net11-runtime-async-results-2026-12-09.md` |
| `analyze.py` output: C1-C5, Q1/Q2, lane C table | `docs/performance/net11-runtime-async-results-2026-12-09-tables.md` |
| Second-pass analysis and recommendations (the main thing to review) | `docs/performance/net11-runtime-async-analysis-2026-12-09.md` |
| Data snapshot (see 2.1) | `docs/performance/data/net11-runtime-async-2026-12-09/` |
| Driver, analysis (`--rule plan` is the first pass), second-pass reproduction, exact statistics, arm-integrity verifier, tests, arm check | `benchmarks/net11-runtime-async/{matrix.py,analyze.py,reanalyze.py,stats.py,verify_arms.py,test_analysis.py,test_matrix.py,ArmCheck.cs}` |
| Review of the experiment (verdicts, backlog B1-B23) | `docs/performance/net11-runtime-async-review-2026-12-09.md` |
| Build switches for the arms | `Directory.Build.props`, `Directory.Build.targets`, `Princz.Outbox/Threading/*.cs` |
| Publishers | `Princz.Outbox.Transport.{RabbitMqAmqp10,KafkaDekaf,Nats}/Outbox/BackgroundService/*Publisher.cs` |
| Dispatcher window (stores publish `ValueTask`s) | `Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs` |
| Lane A harness | `benchmarks/Outbox.Comparisons/PublisherComparison.cs` |
| Lane B harness and report | `benchmarks/Outbox.EndToEnd/` (`BenchmarkReport.cs`) |
| Lane C cases | `Princz.Outbox.Benchmark/Benchmarks/Micro/RuntimeAsyncBenchmarks.cs`, `P01`, `P04`, `P07` |

### 2.1 Data snapshot layout

`docs/performance/data/net11-runtime-async-2026-12-09/` holds everything except binaries and logs:

- `session.json` (seed 2136893452, commit), `runs.jsonl` (one line per run: lane, arm, transport, rate, phase, round,
  attempt, status, summary), `matrix.log` (driver log with step-downs and screen failures), `results.md`.
- `arms/<arm>/arm-check-{A,B,C}.json`: how every pooled method and publisher was actually lowered in that build
  (`stateMachine` or `runtimeAsync`), plus framework and switches.
- `laneA/<transport>/<seq>-<phase>-<arm>-a<attempt>/{samples,arm,environment}.json`.
- `laneB/<transport>/<rate>/<seq>-<phase>-<arm>-a<attempt>.json`: the end-to-end `report` (screen, p99, half-window
  p99s, GC, CPU, allocation, `postgresDisk.msPerWalSync`, box-pool counters). The per-message `results` array
  (20,000 rows, about 12 MB per run) was removed. `*.pg-io.csv` is Postgres I/O per run.
- `laneC/<arm>/BenchmarkDotNet.Artifacts/results/*-report-{github.md,full.json}` and `*-report.csv`.

The full session, including per-message arrays, console and build logs, stays on the WSL host in
`~/net11-runs/2026-12-09/`; you do not need it.

## 3. Reproduce first

(Updated 2026-12-09 to the current scripts, review B9, B20, B21.) Run from the repository root. None of these commands
writes into the snapshot.

```bash
S=docs/performance/data/net11-runtime-async-2026-12-09
python3 -B benchmarks/net11-runtime-async/analyze.py --rule plan --no-write $S
```

This prints the first-pass tables (the plan's half-range rule, no lane B filter). From line 2 on it must match
`net11-runtime-async-results-2026-12-09-tables.md`, apart from one trailing blank line that the printout adds; line 1 differs (the directory name against the session's absolute
path). `--out PATH` (without `--no-write`) writes a copy to PATH; inside a git work tree and without `--out`, `analyze.py` only prints. Then:

```bash
python3 -B benchmarks/net11-runtime-async/analyze.py --no-write $S
python3 -B benchmarks/net11-runtime-async/reanalyze.py $S
python3 -B benchmarks/net11-runtime-async/verify_arms.py $S
python3 -B -m unittest discover -s benchmarks/net11-runtime-async
```

- `analyze.py` with its default `--rule exact` applies the review's rule: exact signed-rank test and Hodges-Lehmann
  estimate with the exact Walsh interval, a noise floor from all 7 arms plus a per-metric minimum effect, and lane B
  runs dropped under `--clean s2c` (producer-commit p99 > 20 ms or dropped offers), in rounds and A/A runs alike.
- `reanalyze.py` (default `--clean s2c`) prints the second-pass numbers: disturbed runs, screen failures and WAL sync
  per run under the four rules, and the disturbance episodes; paired effects for all pairs and for undisturbed pairs
  (Hodges-Lehmann, exact interval with its achieved level, signed-rank p, signs, min..max, n, dropped run ids); the
  lane B arm-effects model (section 2b); undisturbed lane B medians per arm; lane A CPU per round; the batch-1 rows,
  per-sample CPU and outlier samples (4b); the lane C launch-to-launch table (4c); and the step-down events. Run it
  also with `--clean screen`, `--clean p99` and `--clean wal`: the analysis doc's original "clean" lane B figures used
  p99 <= 25 ms (differences of per-arm medians), and its Q2 latency figure used msPerWalSync <= 1.0 ms; see the note
  at the top of the analysis doc. Whether any of these rules is the right one is itself a review question.
- `verify_arms.py` checks the 21 arm-check files against the arm table and every `runs.jsonl` line against its
  build, re-derives the seeded orders, counts the builds, and compares the method lists with the working tree. It
  ends with `OK`.
- The 85 unit tests cover the statistics in `stats.py` and include golden tests: `analyze.py --rule plan` equals the
  committed tables from line 2 on, and the lane A and lane B summaries equal their raw files.

Do not trust the scripts blindly: read them and recompute at least a few numbers yourself from `runs.jsonl`.

## 4. Design in brief

| Arm | TFM | Publishers | Runtime async |
| --- | --- | --- | --- |
| n10-bcl | net10.0 | BCL pooling builder | n/a |
| n10-shared | net10.0 | shared pool (reference) | n/a |
| n11-bcl | net11.0 | BCL | off |
| n11-shared | net11.0 | shared pool | off |
| ra-all | net11.0 | n/a, every method runtime async | on |
| ra-keep | net11.0 | shared pool; every pooled method opted out (79 at the session) | on |
| ra-keep-pubra | net11.0 | the 3 publishers runtime async; the rest opted out | on |

- **Lane A** (decides): in-process publisher comparison, closed loop, parallelism 16, 8,192-byte payload; allocation
  B/msg is the primary metric, plus CPU µs/msg and throughput.
- **Lane B** (guards): end to end with Postgres and the broker at a paced rate, 20,000 messages per run; p99, GC,
  whole-process CPU and allocation, sustainability screen.
- **Lane C** (explains only): BenchmarkDotNet micro cases, one in-process job per arm.
- 7 rounds, arm order shuffled per round with a fixed seed; effects are paired by round.
- First-pass rule: a metric moves when |median paired effect| > noise, noise = max(A/A difference, half the range),
  and at least 6 of 7 effects share the sign (`analyze.py --rule plan`). The review's rule is `--rule exact` (section 3).
- Comparisons: C1 n11-shared vs n11-bcl (Q1), C2 n11-shared vs n10-shared, C3 ra-keep vs n11-shared, C4 ra-all vs
  n11-shared, C5 ra-keep-pubra vs ra-keep (Q2).

## 5. Claims to check

Mark each **confirmed**, **weakened** (give the corrected claim) or **refuted**, with the evidence you used.

The claims stay as first written. Corrections the review made (`net11-runtime-async-review-2026-12-09.md`, backlog
B9) are marked inline.

### 5.1 Decisions

- **D1** Q1: the shared pool still saves 262 / 201 / 114 B/msg against the BCL builder on .NET 11 (AMQP 1.0 / Dekaf /
  NATS), 7/7 pairs each; adopt.
- **D2** Q2: runtime async on the publishers costs +535 / +517 / +410 B/msg against the shared pool, 7/7; worse; keep
  the pool with `[RuntimeAsyncMethodGeneration(false)]`.
- **D3** Runtime async everywhere (C4) costs +539 / +557 / +406 B/msg in lane A and loses every pool.
- **D4** The opt-out is free: ra-keep matches n11-shared in lane A (C3), and the arm checks show all pooled methods
  lowered as state machines in the n10, n11 and ra-keep arms. (Corrected 2026-12-09, review B9: free in lane A only;
  lane B NATS +90 [+40, +140] B/msg.)
- **D5** Lane B confirms the C5 cost on stall-free runs (+574 / +529 / +398 B/msg whole process). (Corrected
  2026-12-09, review B9: those are per-arm-median differences under p99 <= 25 ms; the arm-effects model under `--clean s2c` gives
  +530 [+370, +691] (+549 to +550 adjusted for commits per message) / +542 [+515, +568] / +415 [+367, +464] B/msg.)

### 5.2 Second-pass findings

- **F1** NATS uses about 10% more CPU per message on .NET 11 (lane A +7.4 / +10.5 µs/msg, 14/14 pairs; lane B clean
  812-831 vs 893-907 µs/msg). The half-range noise rule hid it because of one outlier run. (Corrected 2026-12-09,
  review B9: exact 95.3% Hodges-Lehmann intervals [+5.0, +10.7] and [+4.8, +35.9]; lane B 814-831 vs 898-907 under
  p99 or s2c; lane A covers a start-up window. See section 2 of the analysis doc.)
- **F2** Dekaf CPU is about 4% lower on .NET 11 (14/14); the reported -7% throughput is inconclusive.
- **F3** Most lane B screen failures coincide with WAL sync excursions (2.4-11.7 ms per sync against a 0.78 ms
  median); the producer schedule lag stays flat.
- **F4** The step-downs (AMQP 1.0 3,000 to 2,500, Dekaf 1,500 to 1,000) were one-strike reactions to single reference
  failures, not capacity limits.
- **F5** C2 and C3 AMQP 1.0 lane B allocation verdicts are stall artefacts; C4 AMQP 1.0 is inflated about twofold but
  real (+990 B/msg clean).
- **F6** Q2's AMQP 1.0 p99 check is stall-contaminated in 2 of 7 pairs, but the other 5 are still all positive; the
  latency effect is unresolved. (Corrected 2026-12-09, review B9: not established; run 0126 is disturbed by
  producer-commit p99, and the run order is unbalanced.)
- **F7** Pools only break when the library itself is compiled with runtime async on; a net10.0 build keeps them on
  a .NET 11 or 12 runtime. The opt-outs are needed at the library's TFM bump. (Corrected 2026-12-09, review B9: the
  trigger is `runtime-async=on` in the library's own compilation, the feature flag, not the TFM bump.)
- **F8** A runtime-async caller awaiting a pooled method costs +10 to +44 ns per suspension and about +1 µs (+47%)
  per exception against all-classic; invisible end to end.
- **F9** Lane C single launches vary 15-25% for identical code at InFlight=1 cross-thread.
- **F10** The non-publisher pools are worth about 240-440 B/msg whole process (clean lane B) but only 0-40 B in
  lane A, because lane A uses an in-memory store. (Corrected 2026-12-09, review B9: model +444 / +268 / +229 B/msg,
  the Dekaf figure on 2 ra-all runs; lane B loads 74 non-publisher pools; lane A's batch-100 figure is small mainly
  because a per-batch cost is divided by 100.)

### 5.3 Recommendations

Check each for whether the evidence supports it and whether it is the smallest change that does the job: L1-L6
(library), H1-H11 (harness) and N1-N6 (next experiments) in sections 4-6 of the analysis doc.

## 6. Where to push hardest

- **Pairing and noise.** Is pairing by round valid when the arm order is shuffled? Does dropping screen-failed pairs
  bias the result (stalls hit arms unevenly)? Is a 7-sample sign test plus bootstrap honest, or does it overstate?
- **The stall attribution (F3).** Can WAL sync latency be told apart from a WSL2 VM or virtual-disk freeze with this
  data? Look at runs that fail with normal `msPerWalSync` (0068, 0196) and runs that pass with high values.
  (Corrected 2026-12-09, review B9/F3: 0068 and 0196 have a near-normal run-mean `msPerWalSync` (1.01 and 1.30 ms) but
  are not normal-fsync runs: they carry about +340 ms and +3.1 s of excess sync time, and 0068 is the onset of a
  disturbance episode.)
- **The NATS CPU finding (F1).** TFM and runtime changed together. Could the shift be a build or JIT-tiering artefact,
  a NATS.Client code path, or host drift? Check per-round values and time of day in `matrix.log`.
- **Lane A as the decider.** It is closed-loop at 15-23k msg/s with parallelism 16, not paced at 3,000/s, and counts
  producer and consumer allocations together. Do the lane A allocation deltas still represent production?
- **The proposed cause of D2** (the dispatcher observes the publish `ValueTask`, so no await fusion; large live
  frame). The analysis marks it as unmeasured. Is the evidence in lane C M4 (260 B) consistent with it?
- **Arm integrity.** Do `arm-check-*.json` and `runs.jsonl` agree for every run? Any reused DLL from a different arm
  (`matrix.py` build reuse)?
- **Anything missing.** Metrics or comparisons that would change a decision but were not run.

## 7. Known limits (do not re-report unless you can sharpen them)

- WSL2 on a Windows workstation, not a production Linux host; workstation GC in every run. Production runs server GC
  (`changes-status-2026-12-02.md:126`), and no server-GC variant has run yet (corrected 2026-12-09, review B9).
- All arms built with SDK 11.0.100; net10 numbers are not directly comparable with the Stage 1 gates (SDK 10.0.404).
- Third-party clients stay classic in every arm, except Dekaf (corrected 2026-12-09, review B9): Dekaf 1.29.0's
  `lib/net11.0` asset is compiled with runtime async (599 runtime-async methods, 20 state machines), so the net11.0
  arms load a different Dekaf build from the net10.0 arms. NATS.Client.Core 3.3.2 has no net11.0 asset;
  RabbitMQ.AMQP.Client 1.4.1 ships net8.0 and netstandard2.0 only.
- Lane B measurement windows are 6.7-20 s.
- The nine allocation-budget test failures under ra-all were seen in the session but no test log was kept.
- Wolverine's pooled method is in neither harness, so 77-78 of 79 opt-outs are verified by the arm checks
  (79 pooled methods at the session; 78 at HEAD since 155fb1f removed the builder from `OutboxNotifier.WaitAsync`).

## 8. Rules for the reviewer

- Read only. Do not build, run benchmarks, start containers, or change files other than your own report. The commands
  in section 3 do not write into the snapshot.
- Cite file paths with line numbers, run ids (`seq-phase-arm`) and numbers for every claim.
- Separate what the data shows from what you infer.

## 9. Expected output

1. One line per claim (D1-D5, F1-F10): verdict, evidence, corrected claim if weakened or refuted.
2. One line per recommendation (L, H, N): keep, change (how) or drop, with the reason.
3. New findings not covered above, each with evidence, and with a severity: changes a decision, changes a number,
   or cosmetic.
4. A short list of the three things you would do next, in order.
