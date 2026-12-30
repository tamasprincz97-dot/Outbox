# Chapter 6: Diagnostic Tools

## Core Idea
"A good benchmark answers *how long*, but not *why*." Pair a benchmarking harness (BenchmarkDotNet) with profilers, decompilers, debuggers and system monitors, and pick the tool by the question you're asking.

## Frameworks Introduced
- **Eight diagnostic tool kinds**: benchmarking harness, performance profiler, memory profiler, C#/VB decompiler, IL decompiler, ASM decompiler, debugger, system monitoring tool.
- **Requirements for a good benchmarking library** (BenchmarkDotNet's design philosophy):
  1. **Do all routine tasks**: iterations, invocations per iteration, warm-up hidden from the report, process isolation, multi-environment runs, subtracting its own overhead.
  2. **Protect from known pitfalls**: refuse DEBUG, apply the same inlining policy everywhere, use the best timestamp API, warm-up and isolation on by default.
  3. **Choose the best mode**: adaptive benchmarking (optional stopping + pilot).
  4. **Be highly configurable**: e.g. disable warm-up for cold start, set iteration counts.
  5. **User-friendly API**: command line, attributes, fluent API.
  6. **Know statistics**: mean, median, StdDev, CI, quartiles, percentiles, skewness, kurtosis, outliers, Welch, Mann–Whitney, multimodality.
  7. **Help analyze**: show only what matters (median only if it differs from the mean, warn on multimodality, print conclusions rather than p-values, round to significant digits).
  8. **Collect the environment**: OS, CPU, runtime, JIT.
  9. **Provide diagnostics**: allocations, hardware counters, IL/ASM, ETW, inlining and tail-call checks.
  10. **Reports and plots**: CSV/JSON/XML/HTML/Markdown/AsciiDoc; histograms, timelines, density, box, bar.
- **"Not a silver bullet"**: the harness won't design or interpret benchmarks for you. You still need to understand DCE, BCE, folding, noise and distributions.

## Reference Tables

| Question | Tool | Notes |
|---|---|---|
| How long? | **BenchmarkDotNet** | MIT, cross-platform. Diagnosers: Disassembly, Inlining, hardware counters, ETW |
| Where is time spent? | **dotTrace** | **Sampling** (lowest overhead, no call counts), **Tracing** (exact counts, distorts time), **Line-by-line** (slowest statement in a huge method, highest overhead), **Timeline** (UI freezes, GC, I/O, lock order). Compare snapshots before and after |
| Quick in-IDE profiling | VS embedded profilers | CPU, memory, XAML, GPU, network, energy. Windows only |
| Native code while debugging | VS Disassembly/Registers/Memory | **Untick "Suppress JIT optimization on module load"**, or you'll see de-optimized code |
| Memory leaks | **dotMemory** | Duplicate strings, sparse arrays, leaking event handlers and WPF bindings; opens dumps |
| What did the compiler emit? | dotPeek, ILSpy (also as a NuGet library), ReSharper IL Viewer, ildasm/monodis | |
| Edit third-party IL to test a hypothesis | **dnSpy**, ildasm → edit → ilasm | |
| Debug without symbols, cross-platform | Rider | Embedded dotTrace |
| Low-level heap, locks, threads | WinDbg + SOS (`.loadby sos clr`) | |
| OS memory | RAMMap (system-wide: Active, Standby…), VMMap (per process) | Sysinternals |
| File, registry, thread events | Process Monitor | Sysinternals |
| Per-process counters | Process Hacker / Process Explorer | GC heaps, jitted methods, exceptions |
| Production tracing | **PerfView** (ETW, very low overhead), perfcollect (Linux .NET Core → view in PerfView) | |
| Microarchitecture | **Intel VTune** | "Microarchitecture Exploration": clockticks, instructions retired, **CPI** |
| ASM highlighting | Asm-Dude | Per-instruction performance tooltips |
| Mono native code / profile | `MONO_VERBOSE_METHOD=… mono --compile …`, `mono --profile=log` | |

## Key Concepts
- **Job**: a BenchmarkDotNet environment configuration (runtime, JIT, platform).
- **Baseline**: the reference benchmark; adds a Ratio column.
- **OperationsPerInvoke**: divides the reported time by the inner-loop count.
- **UnrollFactor**: BDN calls the benchmark 16× per loop step by default.
- **Diagnoser**: a BDN plugin that collects extra data (memory, disassembly, inlining, hardware counters).
- **CPI**: cycles per instruction (VTune); lower means more parallelism.

## Code Examples
```csharp
[ClrJob(baseline: true), CoreJob, MonoJob]   // 2019-era attributes; modern BDN: [SimpleJob(RuntimeMoniker.Net80)]
[MemoryDiagnoser, DisassemblyDiagnoser]
public class Md5VsSha256
{
    private readonly MD5 md5 = MD5.Create();
    private readonly SHA256 sha256 = SHA256.Create();
    private byte[] data;
    [Params(1000, 10000)] public int N;

    [GlobalSetup]
    public void Setup() { data = new byte[N]; new Random(42).NextBytes(data); } // seeded: reproducible

    [Benchmark(Baseline = true)] public byte[] Md5() => md5.ComputeHash(data);
    [Benchmark] public byte[] Sha256() => sha256.ComputeHash(data);
}
// var summary = BenchmarkRunner.Run<Md5VsSha256>();
```
- **What it demonstrates**: multi-runtime jobs, params, seeded setup, baseline ratio, diagnosers.

## Worked Example
**Hypothesis testing with tools.** A benchmark shows method B is 3× slower after a refactor.
1. **BDN** confirms the difference is stable across runs and jobs (the *how long*).
2. **DisassemblyDiagnoser** shows a loop counter spilled to the stack in B.
3. **InliningDiagnoser** reports "Inlinee writes to an argument", so the helper was not inlined.
4. Fix the helper (copy the argument to a local) and re-run BDN to confirm.
5. If the cause were unclear at the instruction level, **VTune** CPI and cache-miss counters would be the next step. To test a fix in a third-party library without rebuilding it, patch its IL with **dnSpy**.

The warning "method duration is indistinguishable from the empty method duration" means BDN subtracted the overhead of an empty method with the same signature and found nothing left: the benchmark measures nothing, or the JIT removed it.

## Key Takeaways
1. Use a harness for *how long* and analysis tools for *why*. A conclusion needs both.
2. Sampling profilers for an overview; tracing only when you need call counts; line-by-line for one huge method.
3. Always inspect release-optimized native code; disable "Suppress JIT optimization".
4. Use PerfView/ETW in production, where overhead must be minimal.
5. Use VTune and hardware counters when timings are explained by the microarchitecture.
6. Seed your random inputs so runs are reproducible.

## Connects To
- **ch02**: pitfalls BDN automates.
- **ch04**: the statistics BDN reports.
- **ch07 / ch08**: case studies explained with these tools.
- **Related skills**: `dotnet-microbenchmarking` (modern BDN API and usage).
