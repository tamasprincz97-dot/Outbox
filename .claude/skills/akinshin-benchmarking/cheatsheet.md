# Cheatsheet: Pro .NET Benchmarking

## Decision Rules
- When a result surprises you, assume a methodology bug, and explain it with ASM, a profiler or counters before believing it.
- When the difference is below the noise threshold, report "no significant difference", not a winner.
- When mean ≠ median or the mvalue is > 3.2, drop mean-based reasoning and report percentiles and modes.
- When one iteration takes < 100 ms, add invocations (double until ≥ 100 ms, ideally 1 s).
- When a benchmark contains branches, run constant, random and real inputs.
- When it touches memory, sweep working sets past L3 and avoid pure powers of two.
- When it allocates, report GC counts, run under the production GC mode, and don't exclude GC.
- When comparing runtimes or JITs, report the full environment; expect rankings to flip.
- When a tiny edit changes time by multiples, inspect inlining (InliningDiagnoser) and register allocation (DisassemblyDiagnoser).
- When an anomaly appears in CI, rule out test changes, test order, the agent and the external world before debugging code.
- When alarms fire daily and are ignored, raise thresholds; trust beats sensitivity.
- No red performance test means no optimization (PDD).

## Which Tool?
| Need | Pick |
|---|---|
| Interval timing | `Stopwatch` (never `DateTime.Now`) |
| Log timestamp | `DateTime.UtcNow` |
| Cheap coarse ticks | `Environment.TickCount64` (32-bit wraps at 49.7 d) |
| Microbenchmark | BenchmarkDotNet |
| Hot path in an app | dotTrace sampling / VS profiler |
| Production | PerfView / ETW, perfcollect |
| Why slower at the instruction level | DisassemblyDiagnoser → VTune (CPI, cache misses) |
| Leak | dotMemory, WinDbg+SOS |

## Which Statistical Test?
- n ≥ 30–40, roughly unimodal → Welch's t-test.
- n ≥ 5, skewed or unknown → Mann–Whitney U.
- Need "equal within X%" → equivalence test / TOST with a threshold.
- Many comparisons → Holm–Bonferroni.
- Huge effect (≥ 2–3×) → a heuristic range test is enough.
- α = 0.01 or 0.001, never raised. Repeat on several samples.

## Thresholds & Defaults
| Item | Value |
|---|---|
| Iteration duration | ≥ 100 ms (1 s better) |
| Warm-up | 4–5 iterations (10 safe; big apps 100+) |
| Sample size | 15 basic, 30 tests, ≥ 30–40 for multimodality |
| Outliers | Tukey 1.5·IQR |
| mvalue | < 2.8 uni, 2.8–3.2 ?, 3.2–4.2 bi, > 4.2 multi |
| CI | 99.9%, t* ≈ 3.6 (n > 30) |
| Accuracy gain | √(n₂/n₁): 4× iterations = 2× accuracy |
| Stop cap | 100 iterations, then look at the distribution |
| Implicit perf test | test > 10 ms |
| I/O outliers | 10–15 per 1000 normal; 40–50 is a signal |
| Hang guard | generous absolute timeout (e.g. 1 min for a test that takes seconds) |
| Cache line / false sharing gap | 64 B / > 64 B |
| LOH | ≥ 85,000 B |
| Struct promotion | ≤ 4 primitive fields, ≤ 32 B (RyuJIT 2.x) |
| Windows timer | 15.625 ms default, 0.5 ms min |
| Stopwatch | 0.07–2 µs resolution; on HPET ≈ 2 µs and about 1 µs latency |
| Timer error | ±2 × resolution per interval |

## Strategy of Defense
| Ring | Catches | When |
|---|---|---|
| Pre-commit | 50–100% cliffs | before merge |
| Daily | 5–10% | next day |
| Retrospective | < 1% inclines | weeks |
| Telemetry | real-user issues | post-release |

## Tells & Smells
- Time ≈ 0 or negative → DCE or constant folding.
- Constant N ×3 faster than N+1 → loop unrolling.
- Benchmark order changes results → conditional jitting or a dispatch stub; isolate processes.
- Bimodal result → two code paths, alignment, or GC; investigate, don't average.
- Huge variance in a test → a race, or a deadlock hitting a timeout.
- Test pinned at exactly the timeout (300.0 s) → a missed assert.
- 100 tests red together → one shared cause (suite or setup moved).
- One test faster, a neighbor slower → setup moved between tests (paired anomaly).
- "10× faster" from a ratio of means → check the ratio distribution.
- Log-scale plot or a highlighted box in a report → read with System 2.
- N = 1024 slower than 1023/1025 → critical stride.
- Multithreaded counters slower than single-threaded → false sharing.
- Timings that wobble with background apps on Windows → the CTI was changed (`powercfg -energy`).
