---
name: akinshin-benchmarking
description: "Knowledge base from \"Pro .NET Benchmarking: The Art of Performance Measurement\" by Andrey Akinshin. Use when applying Akinshin's frameworks for benchmark design and pitfalls, performance statistics (distributions, outliers, multimodality, hypothesis tests), performance testing in CI (anomalies, thresholds, PDD), environment effects, CPU/memory-bound microbenchmarks, and timers, studying the book, or referencing its concepts."
---

<!-- argument-hint: [topic, framework name, or chapter number] -->

# Pro .NET Benchmarking: The Art of Performance Measurement
**Author**: Andrey Akinshin (BenchmarkDotNet maintainer) | **Pages**: ~660 | **Chapters**: 9 | **Published**: 2019 | **Generated**: 2026-11-07

## How to Use This Skill

- **Without arguments**: load the core frameworks below.
- **With a topic** (e.g. `multimodality`, `false sharing`, `thresholds`): find it in the Topic Index and read that chapter file before answering.
- **With a chapter** (`ch04`): load that chapter file.
- **Browse**: see the Chapter Index.

For topics not covered below, read the relevant chapter file before answering. Runtime-specific numbers date from 2019 (.NET Core 2.x/3.0, Framework 4.8, Mono 5.x); treat them as historical examples and re-measure on current runtimes. For modern BenchmarkDotNet API usage, combine with `dotnet-benchmarkdotnet`; for GC internals, `kokosa-dotnet-memory`.

---

## Core Frameworks & Mental Models

**Thesis.** Performance is a **distribution** over a **performance space**: SourceCode × Environment × InputData → Distribution. A benchmark samples one point. "There are no incorrect benchmarks; only incorrect interpretations of their results." A benchmark answers *how long*; only analysis answers *why*.

**Performance Investigation Plan.**
1. Define the problem and goals.
2. Pick metrics.
3. Select approaches and tools.
4. Perform the experiment.
5. Analyze and draw conclusions.

Write the goal down first, and always find the **bottleneck**. Without it you can't explain or validate a result (Bottlenecks Rule: 20%→80%, 4%→64%, 0.8%→51.2%).

**Benchmark Requirements.** Repeatability (most important), Verifiability & Portability, the Non-Invading Principle, an Acceptable Level of Precision, Honesty. Judge results as **Bad** (measures the wrong thing), **Ugly** (hard to verify), or **Good** (correct, explained, verified).

**Match the tool to the duration.** About 10 s: a stopwatch. About 100 ms: a timestamp API. About 100 µs: a high-resolution timestamp. About 100 ns: repeat many times per measurement.

**Pitfall rules (Ch2).**
- Prefer Stopwatch over DateTime.
- Release, no debugger, sterile environment.
- Always analyze random errors, and always look at the distribution.
- Different approaches for cold vs warm states.
- Do many invocations; subtract infrastructure overhead.
- Measure methods with a steady state.
- Variables, not constants, in loops and inputs (prevents unrolling and folding).
- Always use results (prevents DCE).
- Consistent loop style (BCE).
- Control inlining.
- One process per benchmarked method (conditional jitting, dispatch stubs).

**Environment matters (Ch3).** Report the runtime and version, JIT/AOT, platform (watch `Prefer32bit`), the OS build including revision, and the CPU model. Match the level of detail to the bottleneck. Upgrades shift trade-offs; read changelogs, then measure anyway.

**Statistics (Ch4).**
- Never trust the mean without knowing the shape. Check multimodality first (mvalue > 3.2 suggests bi/multimodal).
- Analyze the full sample, the sample without outliers (Tukey 1.5·IQR), and the outliers themselves.
- Compare with Welch or Mann–Whitney **plus a threshold**, α ≤ 0.01, repeated on several samples. Holm–Bonferroni for many tests.
- **Adaptive benchmarking** = **Optional Stopping** on convergent metrics (never p-values; cap at about 100 iterations) + **Pilot Experiments** (double invocations until an iteration is ≥ 100 ms).
- Accuracy grows as √n: 4× the iterations gives 2× the accuracy.

**How to Lie with Benchmarking.** Small samples, percents (baseline choice, non-additivity), ratios (ratio of means ≠ mean of ratios), plots (scales, highlighting, hiding), data dredging. Indirect lies exploit intuition, so engage System 2. Defend yourself from others *and* from yourself.

**Performance testing (Ch5).**
- **Goals**: prevent degradations; detect the unprevented; detect other anomalies; reduce Type I; reduce Type II; automate everything.
- **Anomalies**: degradation (Cliff/Incline), acceleration, temporal/spatial clustering, huge duration/variance/outliers, multimodality, and **false anomalies** (rule these out first).
- **Strategies of Defense**: pre-commit (catches 50–100%), daily (5–10%), retrospective (<1%), checkpoint, pre-release, manual, telemetry.
- **Asserts** (low Type I) vs **alarms** (low Type II). Thresholds: absolute (only as a generous hang guard), relative, adaptive, manual (a daily worst-of-the-worst dashboard).
- Weaken criteria before alert fatigue sets in.
- **Performance-Driven Development**: goals → performance test → change code → check the new performance space. No red test, no optimization. Write asserts before changing code.
- **Performance Culture**: shared goals, reliable infrastructure, performance cleanness, personal responsibility.

**Tools (Ch6).** A harness (BenchmarkDotNet) is "not a silver bullet". Pair it with profilers (dotTrace sampling/tracing/line-by-line/timeline, PerfView/ETW for production), decompilers (IL/ASM via DisassemblyDiagnoser), InliningDiagnoser, and VTune (CPI) for microarchitecture questions.

**CPU-bound (Ch7).** Tiny edits flip results through register allocation, inlining (AggressiveInlining is a hint and can hurt), ILP (data dependencies, 64 B loop alignment), branch prediction (sorted vs random was 6.45×), denormals (10–100×) and intrinsics (copied BCL code loses them). Read the ASM; test several inputs and runtimes; unroll nanobenchmarks.

**Memory-bound (Ch8).** Cache lines are 64 B. Sweep working sets past L3; avoid power-of-two strides (critical stride = size/ways); pad per-thread data > 64 B (false sharing). GC is a **performance loan**: don't exclude it; run under the production GC mode; use the "ultimate GC collect" between measurements. LOH ≥ 85,000 B; finalizers cost about 68×.

**Timers (Ch9).** Distinguish nominal vs actual resolution; accuracy ≈ latency + resolution; error ≈ ±2 ticks per interval. Stopwatch resolution was 0.07–2 µs on the book's machines (HPET makes it about 2 µs with about 1 µs latency); measured on .NET 10, one tick is 100 ns on Windows 11 and nominally 1 ns on Linux (WSL2), where the smallest step was 10 ns. Pitfalls: small resolution, counter overflow (TickCount 49.7 d), `Milliseconds` vs `TotalMilliseconds`, wall-clock changes (NTP/DST), sequential reads (read elapsed time once).

---

## Chapter Index

| # | Title | Key Frameworks |
|---|---|---|
| [ch01](chapters/ch01-introducing-benchmarking.md) | Introducing Benchmarking | Investigation plan, benchmark requirements, performance space, Bad/Ugly/Good, Bottlenecks Rule |
| [ch02](chapters/ch02-common-pitfalls.md) | Common Benchmarking Pitfalls | 15 pitfalls + fixes, warm-up, overhead subtraction, noise threshold |
| [ch03](chapters/ch03-environment.md) | How Environment Affects Performance | Runtime/compilation/external layers, 13 case studies, environment detection |
| [ch04](chapters/ch04-statistics.md) | Statistics for Performance Engineers | Descriptive stats, mvalue, tests, optional stopping, pilot, How to Lie |
| [ch05](chapters/ch05-performance-testing.md) | Performance Analysis and Performance Testing | Goals, test kinds, anomalies, strategies of defense, subspaces, thresholds, PDD, culture |
| [ch06](chapters/ch06-diagnostic-tools.md) | Diagnostic Tools | 10 harness requirements, BenchmarkDotNet, profilers, decompilers, VTune |
| [ch07](chapters/ch07-cpu-bound.md) | CPU-Bound Benchmarks | Registers, inlining, ILP, branch prediction, arithmetic, intrinsics (24 cases) |
| [ch08](chapters/ch08-memory-bound.md) | Memory-Bound Benchmarks | Cache levels, associativity, false sharing, alignment, 4K aliasing, GC modes, LOH |
| [ch09](chapters/ch09-timers.md) | Hardware and Software Timers | TSC/HPET/ACPI PM, QPC, clock_gettime, .NET APIs, 5 timestamping pitfalls |

## Topic Index

- **4K aliasing** → ch08
- **Absolute / relative / adaptive / manual threshold** → ch05
- **AOT vs JIT** → ch03
- **Asserts vs alarms** → ch05
- **Bad / Ugly / Good benchmarks** → ch01
- **BenchmarkDotNet** → ch06, ch04 (statistics), ch07 (UnrollFactor)
- **Bottlenecks Rule** → ch01
- **Bound-check elimination** → ch02
- **Box plot / frequency trail / histogram** → ch04
- **Branch prediction** → ch07
- **Cache associativity / critical stride** → ch08
- **Cache levels / working set** → ch08
- **Cliff / incline degradation** → ch05
- **Cold start vs warm** → ch02, ch05
- **Conditional jitting** → ch02
- **Confidence interval / standard error** → ch04
- **Constant folding / dead code elimination** → ch02, ch07
- **Data dependencies / ILP** → ch07
- **DateTime / TickCount / Stopwatch** → ch09, ch02
- **Denormalized numbers / floating point** → ch07
- **Environment detection** → ch03
- **False anomalies** → ch05
- **False sharing** → ch08
- **GC modes / LOH / finalization** → ch08
- **HPET / TSC / QPC** → ch09
- **How to Lie with Benchmarking** → ch04
- **Inlining** → ch02, ch07
- **Intrinsics / vectorization** → ch07
- **Latency vs throughput** → ch01, ch05
- **Mann–Whitney / Welch / TOST** → ch04
- **Multimodality / mvalue** → ch04
- **Optional stopping / pilot experiment** → ch04
- **Outliers / Tukey fences** → ch04
- **Performance anomalies** → ch05
- **Performance culture** → ch05
- **Performance-Driven Development (PDD)** → ch05
- **Performance space** → ch01, ch07
- **Performance subspaces** → ch05
- **Profilers (dotTrace, PerfView, VTune)** → ch06
- **Strategies of defense** → ch05
- **Struct promotion / register allocation** → ch07
- **Struct alignment / cache line split** → ch08
- **Timer resolution / latency / accuracy** → ch09
- **Type I / Type II errors** → ch04, ch05
- **Warm-up / steady state** → ch02

## Supporting Files

- [glossary.md](glossary.md): key terms with definitions
- [patterns.md](patterns.md): techniques and patterns (when, how, trade-offs)
- [cheatsheet.md](cheatsheet.md): decision rules, tool and test selection, thresholds, tells and smells

---

## Scope & Limits

This skill covers the book's content: synthesized summaries, not book text. The only additions are the Stopwatch values marked "measured on .NET 10" in the Timers paragraph. Version-specific measurements (JIT quirks, runtime regressions, API resolutions) are 2019-era examples, so re-verify them on current .NET. For hands-on BenchmarkDotNet code, combine with `dotnet-benchmarkdotnet`; for deep GC topics, `kokosa-dotnet-memory`. The source was PDF-extracted markdown; figures and plots were not read.
