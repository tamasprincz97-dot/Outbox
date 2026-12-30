# Chapter 1: Benchmarking Setup (and the .NET 10 Theme)
<!-- source: performance-improvements-in-net-10.md lines 1-83 -->

## Core Idea
.NET 10's speedup is not one big feature but hundreds of small, compounding JIT/runtime/library optimizations; verify any of them yourself with a multi-targeted BenchmarkDotNet project that runs the same code on .NET 9 and .NET 10 side by side.

## Frameworks Introduced
- **Compounding micro-optimizations ("Ice King" theme)**: big perf leaps come from many targeted nanosecond/byte savings, each amplifying the last, not from a single sweeping change.
  - When it applies: everywhere; most wins arrive "for free" on upgrade without changing or even recompiling C#.
  - How: JIT codegen quality ripples through every app; library changes stack on top.
  - Limits: micro-benchmark numbers are hardware/OS/load dependent; expect direction, not exact values.
- **Side-by-side runtime comparison**: one `Exe` project multi-targeting `net10.0;net9.0`, run via `BenchmarkSwitcher` with `--runtimes net9.0 net10.0`.
  - When it applies: "did upgrading help this code?" questions.
  - How: build for the lowest TFM (`-f net9.0`) and let BenchmarkDotNet spawn a child process per runtime; results land in one table with a `Ratio` column baselined on the first runtime.
- **Single-runtime A/B**: `-f net10.0` only, when comparing two approaches (two `[Benchmark]` methods) rather than two versions.
- **JIT as highest-leverage layer**: every .NET app ends in JIT-produced machine code, so codegen improvements benefit the whole ecosystem; the series starts "at the bottom of the stack" with code generation.

## Key Concepts
- **BenchmarkDotNet 0.15.2**: the harness version used for every result in the series.
- **`BenchmarkSwitcher.FromAssembly(...).Run(args)`**: entry point that honours `--filter` and `--runtimes` CLI args.
- **`--filter "*"`**: run all benchmarks in the assembly.
- **`--runtimes net9.0 net10.0`**: run each benchmark on both runtimes; first listed is the ratio baseline.
- **`[DisassemblyDiagnoser]`**: dumps JIT assembly per runtime; used to spot bounds checks (`CORINFO_HELP_RNGCHKFAIL`), allocations (`CORINFO_HELP_NEWSFAST`), and code size.
- **`[MemoryDiagnoser(displayGenColumns: false)]`**: adds `Allocated`/`Alloc Ratio` columns; key for stack-allocation and escape-analysis wins.
- **`[HideColumns(...)]`**: trims noise columns (`Job`, `Error`, `StdDev`, `Median`, `RatioSD`, argument names).
- **`ServerGarbageCollection=true`**: benchmarks run with Server GC, closer to service workloads.
- **Reference box**: Linux Ubuntu 24.04.1, x64 Intel i9-11950H, AVX-512, .NET SDK 10.0.100-rc.1.

## Mental Models
- Think of the upgrade as free throughput: re-measure hot paths on .NET 10 before hand-tuning anything; the JIT may already do it.
- Use `--runtimes net9.0 net10.0` when asking "what did the runtime change"; use `-f net10.0` alone when asking "which of my two implementations is faster".
- Read `Code Size` and the disassembly, not just `Mean`: disappearing `call` / `CORINFO_HELP_*` lines explain *why* a number moved.
- Upgrading LTS-to-LTS (.NET 8 to .NET 10) stacks the .NET 9 gains on top of everything here.

## Anti-patterns
- **Treating a micro-benchmark as a production prediction**: ops measured in ns matter only when executed millions of times; confirm on real workloads.
- **Running benchmarks in Debug or under a debugger**: always `-c Release`; BenchmarkDotNet will warn otherwise.
- **Comparing numbers across machines**: only ratios within one run are meaningful.
- **Leaving `Program.cs` with multiple unrelated benchmark classes**: each sample is standalone; paste it over the whole file.

## Code Examples
Project file (replace `benchmarks.csproj` entirely):

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFrameworks>net10.0;net9.0</TargetFrameworks>
    <LangVersion>Preview</LangVersion>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <ServerGarbageCollection>true</ServerGarbageCollection>
  </PropertyGroup>

  <ItemGroup>
    <PackageReference Include="BenchmarkDotNet" Version="0.15.2" />
  </ItemGroup>

</Project>
```
- **What it demonstrates**: multi-targeting so one build can execute on both runtimes.

Create and run:

```txt
dotnet new console -o benchmarks
cd benchmarks
```

```txt
dotnet run -c Release -f net9.0 --filter "*" --runtimes net9.0 net10.0
```

```txt
dotnet run -c Release -f net10.0 --filter "*"
```
- **What it demonstrates**: first command = version comparison (most samples); second = two approaches on .NET 10 only.

Canonical `Program.cs` skeleton used throughout:

```csharp
// dotnet run -c Release -f net9.0 --filter "*" --runtimes net9.0 net10.0

using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;

BenchmarkSwitcher.FromAssembly(typeof(Tests).Assembly).Run(args);

[DisassemblyDiagnoser]
[MemoryDiagnoser(displayGenColumns: false)]
[HideColumns("Job", "Error", "StdDev", "Median", "RatioSD")]
public partial class Tests
{
    [Benchmark]
    public int Read() => 42;
}
```
- **What it demonstrates**: the header comment carries the exact run command; diagnosers expose codegen and allocations.

## Reference Tables
| Goal | Command / attribute |
| --- | --- |
| Compare .NET 9 vs .NET 10 | `dotnet run -c Release -f net9.0 --filter "*" --runtimes net9.0 net10.0` |
| Compare two approaches on .NET 10 | `dotnet run -c Release -f net10.0 --filter "*"` |
| See the asm (bounds checks, calls, code size) | `[DisassemblyDiagnoser]` |
| See allocations | `[MemoryDiagnoser(displayGenColumns: false)]` |
| Hide argument column `x` | `[HideColumns(..., "x")]` |
| Parameterize | `[Arguments(42)]`, `[ArgumentsSource(nameof(Prop))]` |

Disassembly tells to grep for:

| Asm marker | Meaning |
| --- | --- |
| `call CORINFO_HELP_RNGCHKFAIL` + `int 3` | at least one bounds check survived |
| `call CORINFO_HELP_NEWSFAST` | heap allocation |
| `call CORINFO_HELP_ASSIGN_REF` | GC write barrier |
| `push`/`pop` prologue gone | method became a leaf (no calls left) |

## Worked Example
Goal: confirm a hot-path method got faster after moving prod from .NET 9 to .NET 10.
1. `dotnet new console -o benchmarks`, paste the csproj above.
2. Copy the hot method into `Tests`, mark `[Benchmark]`, add `[DisassemblyDiagnoser]` and `[MemoryDiagnoser]`.
3. Run `dotnet run -c Release -f net9.0 --filter "*" --runtimes net9.0 net10.0`.
4. Read `Ratio` (time), `Alloc Ratio` (bytes), `Code Size`; open the disassembly report and diff for disappeared `CORINFO_HELP_*` calls.
5. If .NET 10 already removes the cost (e.g. bounds check, delegate alloc), delete the manual workaround and re-run to confirm no regression.

## Key Takeaways
1. Keep one reusable multi-target BenchmarkDotNet project (`net10.0;net9.0`, BDN 0.15.2, Server GC) for upgrade validation.
2. Build with the lowest TFM (`-f net9.0`) and pass `--runtimes` to get both columns in one table.
3. Always add `[DisassemblyDiagnoser]` and `[MemoryDiagnoser]` when probing JIT behaviour; the asm explains the numbers.
4. Treat results as directional; only ratios inside one run on one machine are comparable.
5. Before hand-optimizing, measure on .NET 10: many classic tricks are now done by the JIT.

## Connects To
- **Ch 2**: first JIT section; uses `MemoryDiagnoser` to show stack allocation and devirtualization wins.
- **Ch 3**: relies on `DisassemblyDiagnoser` and the `CORINFO_HELP_RNGCHKFAIL` tell.
- **Ch 4**: loop cloning; read code size alongside time.
- **Ch 14**: wrap-up and what's next.
- **BenchmarkDotNet docs**: https://benchmarkdotnet.org/articles/overview.html
- **Previous posts**: https://devblogs.microsoft.com/dotnet/performance-improvements-in-net-9/

## Key PRs
None in this section (setup and framing only).
