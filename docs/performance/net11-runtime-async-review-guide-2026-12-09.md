# Review guide: .NET 11 runtime-async results (2026-12-09)

This guide is for a reviewer, human or agent, who has not seen the session. The job is to check, independently,
whether the results and recommendations of the .NET 11 runtime-async experiment follow from the data. You need no
benchmark host: every number can be re-derived from files committed on branch `perf/net11-runtime-async`.

## 1. Background in five sentences

Princz.Outbox publishes stored messages through transport publishers. Stage 1 (merged to `main`) gave three
publishers (RabbitMQ AMQP 1.0, Kafka via Dekaf, NATS) a vendored shared-pool async method builder instead of the BCL
`PoolingAsyncValueTaskMethodBuilder`; 76 other library methods keep pooled builders too. .NET 11 adds "runtime async"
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
| Driver, first-pass analysis, second-pass reproduction, arm check | `benchmarks/net11-runtime-async/{matrix.py,analyze.py,reanalyze.py,ArmCheck.cs}` |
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

```powershell
python -B benchmarks/net11-runtime-async/analyze.py docs/performance/data/net11-runtime-async-2026-12-09
```

This rewrites `results.md` in the snapshot. It must match `net11-runtime-async-results-2026-12-09-tables.md` except
the first line (the path). Then:

```powershell
python -B benchmarks/net11-runtime-async/reanalyze.py docs/performance/data/net11-runtime-async-2026-12-09
```

This prints the second-pass numbers: screen failures and WAL sync per run, paired effects with and without
screen-failed pairs (sign test, bootstrap CI, surviving n), clean lane B medians per arm, the NATS CPU pairs, and the
step-down events. Run it three times with `--clean screen`, `--clean p99` and `--clean wal`: the analysis doc's "clean" lane B figures use p99 <= 25 ms (differences of per-arm medians), its Q2 latency figure uses msPerWalSync <= 1.0 ms; see the note at the top of the analysis doc. Whether any of these rules is the right one is itself a review question. Do not trust either script blindly: read them and recompute at least a few numbers yourself from
`runs.jsonl`. Revert the snapshot's `results.md` afterwards (`git checkout -- <path>`).

## 4. Design in brief

| Arm | TFM | Publishers | Runtime async |
| --- | --- | --- | --- |
| n10-bcl | net10.0 | BCL pooling builder | n/a |
| n10-shared | net10.0 | shared pool (reference) | n/a |
| n11-bcl | net11.0 | BCL | off |
| n11-shared | net11.0 | shared pool | off |
| ra-all | net11.0 | n/a, every method runtime async | on |
| ra-keep | net11.0 | shared pool; all 79 pooled methods opted out | on |
| ra-keep-pubra | net11.0 | the 3 publishers runtime async; the rest opted out | on |

- **Lane A** (decides): in-process publisher comparison, closed loop, parallelism 16, 8,192-byte payload; allocation
  B/msg is the primary metric, plus CPU µs/msg and throughput.
- **Lane B** (guards): end to end with Postgres and the broker at a paced rate, 20,000 messages per run; p99, GC,
  whole-process CPU and allocation, sustainability screen.
- **Lane C** (explains only): BenchmarkDotNet micro cases, one in-process job per arm.
- 7 rounds, arm order shuffled per round with a fixed seed; effects are paired by round.
- First-pass rule: a metric moves when |median paired effect| > noise, noise = max(A/A difference, half the range),
  and at least 6 of 7 effects share the sign.
- Comparisons: C1 n11-shared vs n11-bcl (Q1), C2 n11-shared vs n10-shared, C3 ra-keep vs n11-shared, C4 ra-all vs
  n11-shared, C5 ra-keep-pubra vs ra-keep (Q2).

## 5. Claims to check

Mark each **confirmed**, **weakened** (give the corrected claim) or **refuted**, with the evidence you used.

### 5.1 Decisions

- **D1** Q1: the shared pool still saves 262 / 201 / 114 B/msg against the BCL builder on .NET 11 (AMQP 1.0 / Dekaf /
  NATS), 7/7 pairs each; adopt.
- **D2** Q2: runtime async on the publishers costs +535 / +517 / +410 B/msg against the shared pool, 7/7; worse; keep
  the pool with `[RuntimeAsyncMethodGeneration(false)]`.
- **D3** Runtime async everywhere (C4) costs +539 / +557 / +406 B/msg in lane A and loses every pool.
- **D4** The opt-out is free: ra-keep matches n11-shared in lane A (C3), and the arm checks show all pooled methods
  lowered as state machines in the n10, n11 and ra-keep arms.
- **D5** Lane B confirms the C5 cost on stall-free runs (+574 / +529 / +398 B/msg whole process).

### 5.2 Second-pass findings

- **F1** NATS uses about 10% more CPU per message on .NET 11 (lane A +7.4 / +10.5 µs/msg, 14/14 pairs; lane B clean
  812-831 vs 893-907 µs/msg). The half-range noise rule hid it because of one outlier run.
- **F2** Dekaf CPU is about 4% lower on .NET 11 (14/14); the reported -7% throughput is inconclusive.
- **F3** Most lane B screen failures coincide with WAL sync excursions (2.4-11.7 ms per sync against a 0.78 ms
  median); the producer schedule lag stays flat.
- **F4** The step-downs (AMQP 1.0 3,000 to 2,500, Dekaf 1,500 to 1,000) were one-strike reactions to single reference
  failures, not capacity limits.
- **F5** C2 and C3 AMQP 1.0 lane B allocation verdicts are stall artefacts; C4 AMQP 1.0 is inflated about twofold but
  real (+990 B/msg clean).
- **F6** Q2's AMQP 1.0 p99 check is stall-contaminated in 2 of 7 pairs, but the other 5 are still all positive; the
  latency effect is unresolved.
- **F7** Pools only break when the library itself is compiled with runtime async on; a net10.0 build keeps them on
  a .NET 11 or 12 runtime. The opt-outs are needed at the library's TFM bump.
- **F8** A runtime-async caller awaiting a pooled method costs +10 to +44 ns per suspension and about +1 µs (+47%)
  per exception against all-classic; invisible end to end.
- **F9** Lane C single launches vary 15-25% for identical code at InFlight=1 cross-thread.
- **F10** The non-publisher pools are worth about 240-440 B/msg whole process (clean lane B) but only 0-40 B in
  lane A, because lane A uses an in-memory store.

### 5.3 Recommendations

Check each for whether the evidence supports it and whether it is the smallest change that does the job: L1-L6
(library), H1-H11 (harness) and N1-N6 (next experiments) in sections 4-6 of the analysis doc.

## 6. Where to push hardest

- **Pairing and noise.** Is pairing by round valid when the arm order is shuffled? Does dropping screen-failed pairs
  bias the result (stalls hit arms unevenly)? Is a 7-sample sign test plus bootstrap honest, or does it overstate?
- **The stall attribution (F3).** Can WAL sync latency be told apart from a WSL2 VM or virtual-disk freeze with this
  data? Look at runs that fail with normal `msPerWalSync` (0068, 0196) and runs that pass with high values.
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

- WSL2 on a Windows workstation, not a production Linux host; workstation GC in every run.
- All arms built with SDK 11.0.100; net10 numbers are not directly comparable with the Stage 1 gates (SDK 10.0.404).
- Third-party clients stay classic in every arm.
- Lane B measurement windows are 6.7-20 s.
- The nine allocation-budget test failures under ra-all were seen in the session but no test log was kept.
- Wolverine's pooled method is in neither harness, so 77-78 of 79 opt-outs are verified by the arm checks.

## 8. Rules for the reviewer

- Read only. Do not build, run benchmarks, start containers, or change files other than your own report. If you run
  `analyze.py`, revert the snapshot's `results.md`.
- Cite file paths with line numbers, run ids (`seq-phase-arm`) and numbers for every claim.
- Separate what the data shows from what you infer.

## 9. Expected output

1. One line per claim (D1-D5, F1-F10): verdict, evidence, corrected claim if weakened or refuted.
2. One line per recommendation (L, H, N): keep, change (how) or drop, with the reason.
3. New findings not covered above, each with evidence, and with a severity: changes a decision, changes a number,
   or cosmetic.
4. A short list of the three things you would do next, in order.
