# Chapter 5: Performance Analysis and Performance Testing

## Core Idea
One-off benchmarks don't protect a product. You need a performance testing system with clear goals, the right kinds of tests, an anomaly taxonomy, layered defenses, sensible thresholds, a development discipline (PDD) and a team culture that keeps everything green.

## Frameworks Introduced
- **Performance Testing Goals**:
  1. Prevent (accidental, meaningful) performance degradations.
  2. Detect degradations that weren't prevented, before users do.
  3. Detect other kinds of performance anomalies.
  4. Reduce the Type I error rate.
  5. Reduce the Type II error rate.
  6. Automate everything.
- **Kinds of Benchmarks and Performance Tests**:
  - **Cold Start**, at these levels: method, feature, application, OS, fresh OS image.
  - **Warmed Up**, with three state strategies: recover state in Setup/Cleanup; prepare many initial states in advance; recover state inside the benchmark.
  - **Asymptotic.**
  - **Latency and Throughput**: latency fixes N and measures T; throughput fixes T and measures N (capacity planning).
  - **Unit and Integration**: Explicit, Implicit, Mixed.
  - **Monitoring and Telemetry**: common trends, thresholds, manual watching.
  - **External dependencies**: services and devices.
  - **Other**: stress/load, UI, fuzz.
- **Performance Anomalies**:
  - Temporal (across revisions) vs spatial (within one revision).
  - **Degradation**: *Cliff* (one commit, catchable pre-merge) vs *Incline* (many small drops, visible only in retrospect).
  - **Acceleration**: expected, or unexpected (often a bug, such as a feature accidentally disabled).
  - **Temporal clustering**: suite degradation; paired degradation/acceleration; correlated time series.
  - **Spatial clustering.**
  - **Huge duration, huge variance, huge outliers, multimodal distributions.**
  - **False anomalies**: changes in tests, test order, CI agent hardware/software/pool, the external world.
- **Strategies of Defense** (Duffy's "test rings"): see the table below.
- **Performance Subspaces**: Metric, Iteration, Test (whole/stage/suite), Environment, Parameter, History (single moment, linear, treelike).
- **Performance asserts vs performance alarms**: an assert fails the build (needs a low Type I rate); an alarm asks for a human (a few false alarms are OK; lowers the Type II rate).
- **Threshold kinds**: Absolute, Relative, Adaptive, Manual (the **dashboard-oriented approach**: a daily "worst of the worst" top 10).
- **Performance-Driven Development (PDD)**: Define a task and performance goals → Write a performance test → Change the code → Check the new performance space. Task codenames: Optimizations, Feature, Refactoring.
- **Performance Culture** (Duffy): Shared performance goals; Reliable performance testing infrastructure; Performance cleanness (Broken Windows); Personal responsibility.

## Reference Tables

| Strategy | Detection | Analysis | Degradation it catches | Process |
|---|---|---|---|---|
| Pre-commit tests | on time | short (hours) | huge (50–100%) | automatic |
| Daily tests | 1 day late | ≤ 1 day | medium (5–10%) | semiautomatic |
| Retrospective analysis | late | varies | small (<1%) | semiautomatic |
| Checkpoint testing | on time | until merge deadline | small | mostly manual |
| Pre-release testing | very late | varies | varies | mostly manual |
| Manual testing | late | varies | huge | manual |
| Post-release telemetry | too late for this release | varies | varies | varies |

| Threshold | Problem |
|---|---|
| Absolute | Not portable (slow/virtual agents), flaky near the real value, maintenance churn (5000→3000→7000→4562→5000) |
| Relative | Fixes portability; still flaky and hardcoded |
| Adaptive | Needs a smart algorithm, reacts slowly to intended changes, exposed to optional stopping |
| Manual | No automation; never use it alone |

## Key Concepts
- **Explicit / implicit performance test**: built to measure / a functional test whose duration is reused as data.
- **Test stage**: a sub-measurement inside a long integration test, reusing its expensive setup.
- **Paired degradation/acceleration**: one test speeds up while another slows, usually because setup moved after a test-order change.
- **Performance cleanness**: zero tolerance for new problems and an empty queue of unexamined anomalies.
- **Alert fatigue**: too many false alarms, so all alarms get ignored.

## Mental Models
- **Define "degradation" in business terms.** On a cloud bill 1% matters; a nightly job going from 1 to 6 min may not.
- **Weaken criteria rather than flood the team.** Missing a few real problems beats teaching people to ignore red tests.
- **Prefer stable metrics over time.** `GC.CollectionCount(0)` was 16,263 on all 5 runs while time varied 6241–7312 ms.
- **Benchmark the use case, not the operation.** An Add/RemoveAt pair suits stack-like use, not "add N items".
- **Pick latency or throughput from the business goal**, or report the model (T = C·log₂N). The same change looks 2× or 32× worse depending on the metric.
- **Rule out false anomalies first**: changes to the test → test order → CI agent history → known sources such as retry logs.

## Anti-patterns
- **Missed asserts**: a history of 12.6 s, 300.0 s, 14.3 s, 300.0 s is a test that hits a 5-minute timeout and still passes. Look for extreme outliers.
- **Thread.Sleep "fixes"** for flaky tests: they hide races, but show up on performance plots.
- **Setup inside the first test**: a 400 ms setup hides a 30 ms regression (30% of the test, 6% of the total). Move initialization out.
- **Testing servers only without load**; **parallel test runs** used as performance data; **one person** watching the dashboards.
- **"Crazy hacks"** for a 5% gain with no business value.
- **Exact asserts on telemetry**: telemetry is not repeatable.

## Worked Example
**PDD, writing the test**:
1. **Target method**: isolate only the in-scope logic and parameterize it (file sizes, datasets).
2. **Collect metrics**: duration at minimum; better, also hardware counters and GC counts. Many iterations, on colleagues' machines and the server.
3. **Look at the space**: modes, variance, dependence on parameters, the largest parameter that keeps the test fast.
4. **Write asserts** that encode the business goal (e.g. "2× faster") *before* changing code. Editing them later is a slippery slope.
5. **Play with the status**: for Optimizations, comment out the heavy code and check the test turns green; for Refactoring, add `Thread.Sleep` and check it turns red; for Feature, try an empty implementation and a Sleep implementation.

No red test, no optimization. Use PDD selectively, because it's expensive.

**Big upgrade check (Mono in Rider)**: two builds differing only in the runtime → run the full suite dozens of times on identical hardware per OS → dashboards ranking the biggest metric differences (*variance* differences were most productive) → manual review of the top entries. About 1 in 100 was a real problem.

**First anomaly analyzer**: built in about 4 hours; only the "Huge variance" and "Clustering" checks were needed to find real problems every week.

## Key Takeaways
1. Use existing tests longer than about 10 ms as free implicit performance tests. Most regressions are huge and simple.
2. Explicit tests need dedicated, persistent, non-virtual agents and multiple iterations.
3. Layer the defenses: pre-commit catches cliffs, daily and retrospective analysis catch inclines.
4. Absolute timeouts only as generous hang guards (1 min for a test that takes seconds); use alarms for tight limits.
5. Automate the investigation: auto-reports, auto-bisect (log₂N), before/after profiler snapshots, continuous profiling (e.g. 10% of servers for 30 s).
6. Write a monthly report of problems caught before release, after release, and by users.
7. Normal I/O outlier rate is about 10–15 per 1000; 40–50 is a signal. Huge variance usually means a race or a deadlock timeout.
8. Agree on a team-wide way to mark intentional performance changes.
9. Culture beats skill: each developer owns their code's performance.

## Connects To
- **ch04**: Type I/II errors, optional stopping, thresholds.
- **ch03**: false anomalies from environment changes.
- **ch06**: profilers for the automated investigation.
