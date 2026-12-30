# Chapter 1: Benchmarking Setup (and the .NET 11 theme)
<!-- source: performance-improvements-in-net-11.md lines 1-85 -->

## Core Idea
.NET 11 is "one louder": it has no single headline feature. It has hundreds of small wins that add up: a removed bounds check, an allocation that no longer happens, a lock not taken, a comparison folded to a constant, a check hoisted out of a loop, two instructions fused into one, a syscall skipped, an array copy handed to SIMD. Check every claim with one multi-targeted BenchmarkDotNet project that runs the same code on .NET 10 and .NET 11 side by side.

## Frameworks Introduced
- **Cross-runtime comparison (same code, two runtimes)**: one console project multi-targets `net11.0;net10.0`. BenchmarkDotNet runs each benchmark once per runtime and prints Ratio and Alloc Ratio columns against the first runtime.
  - When it applies: the question "does upgrading the runtime make *this exact code* faster?". Most benchmarks in this skill use this mode.
  - How: `dotnet run -c Release -f net10.0 --filter "*" --runtimes net10.0 net11.0`. The host is built for `net10.0`, and BenchmarkDotNet builds and launches a child process for each runtime in `--runtimes`.
  - Limits: these are micro-benchmarks, often of operations that take a few nanoseconds. Results change with hardware, OS, runtime configuration and background load.
- **Single-runtime comparison (two approaches, one runtime)**: compares two source shapes on .NET 11 only. Mark the reference method `[Benchmark(Baseline = true)]`.
  - When it applies: choosing between APIs or coding patterns, or measuring a compiler switch on the same runtime (for example classic vs runtime async in Ch 3).
  - How: `dotnet run -c Release -f net11.0 --filter "*"`.
- **Per-TFM package versioning**: an MSBuild property (`SystemPackageVersion`) with a condition on `$(TargetFramework)`. Each runtime then gets the matching version of out-of-band packages (`System.IO.Hashing`, `System.Runtime.Caching`, `System.Numerics.Tensors`).
  - When it applies: any benchmark that touches a NuGet-shipped `System.*` package. Without it, one TFM measures the wrong library version.
- **JIT-first improvement model**: C#, F# and VB compile to IL, and the JIT turns IL into the native code the CPU runs. A JIT improvement therefore helps application and library code wherever the optimized pattern appears, often with no source change and no recompilation. Removing one instruction or one check matters on a hot path.

## Key Concepts
- **BenchmarkDotNet**: the micro-benchmark harness used throughout (`0.16.0-preview.1` here). It handles warmup, iteration, statistics and per-runtime child processes.
- **`BenchmarkSwitcher.FromAssembly(...).Run(args)`**: the top-level entry point in every benchmark. It passes `--filter` and `--runtimes` from the command line to BenchmarkDotNet.
- **`--runtimes net10.0 net11.0`**: runs the same benchmark on each listed runtime. The first one is the ratio baseline.
- **`[MemoryDiagnoser(false)]`**: adds the `Allocated` and `Alloc Ratio` columns but hides the GC generation columns. Use it to prove that an allocation was eliminated.
- **`[DisassemblyDiagnoser]`**: dumps the JIT-generated assembly for each benchmark. Use it to verify devirtualization, inlining, bounds-check removal or vectorization.
- **`HideColumns("Job", "Error", "StdDev", "Median", "RatioSD")`**: removes noisy columns so the table shows Method, Runtime, Mean, Ratio and Allocated.
- **`ServerGarbageCollection=true`**: the benchmark project uses Server GC, which is closer to service workloads than the console default (Workstation GC).
- **`LangVersion=preview` / `AllowUnsafeBlocks`**: let benchmarks use the newest C# features and pointer code. Runtime async (Ch 3) does *not* need `LangVersion=preview`.

## Mental Models
- Think of each benchmark as a complete `Program.cs`. Paste the whole file over the existing one, then run the command in its header comment.
- Use cross-runtime mode to decide whether you can *stop* hand-optimizing (the JIT now does it). Use single-runtime mode to decide *which source shape* to write.
- Think of a runtime upgrade as free JIT wins for unchanged IL. Re-measure your hot paths after the upgrade before you keep old manual workarounds.
- Read `Ratio 0.21` as ".NET 11 takes 21% of the .NET 10 time". Read `Alloc Ratio 0` as "the allocation is gone", not "smaller".

## Anti-patterns
- **Benchmarking a Debug build or with the debugger attached**: always use `-c Release`. Tier-0 or unoptimized code hides every JIT improvement described in this skill.
- **One package version for both TFMs**: the comparison then tests a library mismatch instead of the runtime.
- **Treating nanosecond ratios as application speedups**: a 4x faster 9 ns operation matters only if the operation is on a hot path. Profile first (Ch 17).
- **Measuring runtime async without the feature switch**: those benchmarks also need `<Features>$(Features);runtime-async=on</Features>` (Ch 3). Otherwise both methods use classic lowering.

## Code Examples
```console
dotnet new console -o benchmarks
cd benchmarks
```

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFrameworks>net11.0;net10.0</TargetFrameworks>
    <LangVersion>preview</LangVersion>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <ServerGarbageCollection>true</ServerGarbageCollection>
    <SystemPackageVersion Condition="'$(TargetFramework)' == 'net10.0'">10.0.12</SystemPackageVersion>
    <SystemPackageVersion Condition="'$(TargetFramework)' == 'net11.0'">11.0.0-rc.1.26425.128</SystemPackageVersion>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="BenchmarkDotNet" Version="0.16.0-preview.1" />
    <PackageReference Include="System.IO.Hashing" Version="$(SystemPackageVersion)" />
    <PackageReference Include="System.Runtime.Caching" Version="$(SystemPackageVersion)" />
    <PackageReference Include="System.Numerics.Tensors" Version="$(SystemPackageVersion)" />
  </ItemGroup>

</Project>
```
- **What it demonstrates**: the reusable recipe. Multi-target both runtimes and pin out-of-band package versions per TFM.

```console
dotnet run -c Release -f net10.0 --filter "*" --runtimes net10.0 net11.0
```
```console
dotnet run -c Release -f net11.0 --filter "*"
```
- **What it demonstrates**: the two run modes. The first compares the same code across runtimes. The second compares two approaches on one runtime.

```csharp
// dotnet run -c Release -f net10.0 --filter "*" --runtimes net10.0 net11.0

using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;

BenchmarkSwitcher.FromAssembly(typeof(Benchmarks).Assembly).Run(args);

[MemoryDiagnoser(false), HideColumns("Job", "Error", "StdDev", "Median", "RatioSD")]
public class Benchmarks
{
    [Benchmark]
    public object? SomeOperation() => /* code under test */ null;
}
```
- **What it demonstrates**: the skeleton every benchmark in the post follows. It has a run command in the header comment, a top-level `BenchmarkSwitcher`, diagnosers on the class and one public method per benchmark. Swap `MemoryDiagnoser` for `DisassemblyDiagnoser` when you want to see the asm.

## Reference Tables
| Goal | Command / attribute |
| --- | --- |
| Same code, .NET 10 vs .NET 11 | `dotnet run -c Release -f net10.0 --filter "*" --runtimes net10.0 net11.0` |
| Two approaches, .NET 11 only | `dotnet run -c Release -f net11.0 --filter "*"` + `[Benchmark(Baseline = true)]` |
| Prove an allocation vanished | `[MemoryDiagnoser(false)]` then read `Allocated` / `Alloc Ratio` |
| Prove devirtualization / inlining | `[DisassemblyDiagnoser]` |
| Group paired benchmarks | `[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]` + `[BenchmarkCategory("...")]` |
| Sweep inputs | `[Params(1, 10, 30)] public int Depth;` |

## Worked Example
How to check a .NET 11 claim on your own machine, end to end:
1. Install both the .NET 10 and the .NET 11 SDKs. Run `dotnet new console -o benchmarks`, then replace `benchmarks.csproj` with the recipe above.
2. Paste a benchmark (for example the nullable-boxing one from Ch 2) over `Program.cs`.
3. Run `dotnet run -c Release -f net10.0 --filter "*" --runtimes net10.0 net11.0`.
4. Read the table. For example, `FormatNullableInt | .NET 10.0 | 9.583 ns | 1.00 | 24 B` against `.NET 11.0 | 1.987 ns | 0.21 | – | 0` means .NET 11 runs in 21% of the time and the 24-byte box is gone. If your own code has the same shape, you can remove a manual workaround.
5. If the ratio is about 1.00 on your hardware, the claim does not apply to your environment. Keep the workaround, or look at the asm with `[DisassemblyDiagnoser]` to find out why.

## Key Takeaways
1. Keep a standing multi-targeted (`net11.0;net10.0`) benchmark project. Use it to decide upgrades and to retire old hand-optimizations.
2. Always use `-c Release`. Use `--runtimes` for cross-version questions and `Baseline = true` for same-runtime design questions.
3. Pin out-of-band `System.*` package versions per TFM with a conditional property.
4. Use `MemoryDiagnoser(false)` to prove allocations disappear and `DisassemblyDiagnoser` to prove code-generation changes.
5. Most .NET 11 wins come from the JIT and need no source change. Re-measure after the upgrade before you invest in manual tuning.
6. Treat micro-benchmark numbers as directional. Confirm the gain in your real workload.

## Connects To
- **Ch 2**: the first set of JIT wins (deabstraction) measured with this setup, including `DisassemblyDiagnoser` on virtual calls.
- **Ch 3**: runtime async benchmarks need the extra `runtime-async=on` feature switch and use the single-runtime mode.
- **Ch 7**: JIT throughput and register allocation, where asm inspection matters most.
- **Ch 17**: diagnostics and profiling, to confirm that a micro-win shows up in a real workload.
- **BenchmarkDotNet**: https://www.nuget.org/packages/BenchmarkDotNet
