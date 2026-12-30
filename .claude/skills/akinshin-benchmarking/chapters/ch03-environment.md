# Chapter 3: How Environment Affects Performance

## Core Idea
"Environment matters": source code alone has no performance. Runtime version, compiler, JIT or AOT, OS build, hardware and even the physical world can change results by multiples, so always record and report the full environment.

## Frameworks Introduced
- **Source code journey**: source → IL generation (compiler + build system) → JIT or AOT → runtime → OS → hardware → physical world. Any stage can change performance.
- **Three environment layers**:
  - **Runtime**: .NET Framework, .NET Core, Mono.
  - **Compilation**: IL generation, JIT, AOT.
  - **External environment**: operating system; hardware; the physical world (temperature, vibration, location, humidity).
- **Case-study format**: each case study ends with *Conclusions* and an *Exercise*.
- **AOT vs JIT trade-off**:
  - AOT pros: faster startup, lower memory (shared images), sometimes better optimizations.
  - AOT cons: the JIT knows the runtime profile and layout; API limits (reflection, dynamic loading, generics); binding overhead; a more complex build; huge binaries.
  - Tools: NGen (+MPGO), CrossGen, Mono AOT (`--aot=full`, `--full-aot`), .NET Native, CoreRT.

## Key Concepts
- **RyuJIT / LegacyJIT / MonoJIT**: the JIT compilers. RyuJIT has been the default x64 JIT since .NET Framework 4.6, and .NET Core 2.0+ also uses it on x86.
- **.NET Standard**: an API specification, not a runtime. "Standard 1.3 is faster than 1.2" is meaningless.
- **In-place update**: every .NET Framework 4.x replaces the previous one. A 4.0-targeted app runs on the installed 4.x.
- **Prefer32bit**: a .NET Framework csproj default that makes AnyCPU run as x86 on x64 Windows. Set `PlatformTarget=x64` or `Prefer32bit=false`.
- **Compiler version ≠ language version**: `/langversion:4` on the C# 5 compiler still emits C# 5 closure semantics.
- **COMPlus_\* knobs**: environment variables that tune the runtime (e.g. `COMPLUS_useLegacyJit=1`).
- **UBR**: Windows Update Build Revision, the 4th version number, which matters for performance.
- **Thermal throttling**: the CPU slows down to limit heat.

## Mental Models
- **Assume the environment is responsible for the result until proven otherwise.** Report the runtime and version, the JIT/AOT and version, the platform, the OS including build and revision, and the CPU model. More detail is better than less.
- **Match the environment detail to the bottleneck**: CPU model for CPU-bound code, disk model for I/O-bound code, network and location for network-bound code.
- **Treat a version upgrade as a trade-off shift**: common cases get faster, rare ones may regress. Read the changelog, then measure anyway.
- **Debug is the default configuration everywhere**: `dotnet build -c Release`, `msbuild /p:Configuration=Release`, `csc /optimize`.

## Reference Tables

**Environment detection**

| What | How |
|---|---|
| .NET Framework 4.5+ | Registry `HKLM\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full\Release` (4.6 ≥ 393295; 4.7.2 ≥ 461808) |
| .NET Core version | Path of the `GCSettings` assembly after `Microsoft.NETCore.App`. In Docker, use the `DOTNET_VERSION` / `ASPNETCORE_VERSION` environment variables. `FileVersionInfo` of `typeof(object)` / `typeof(Regex)` gives the CoreCLR/CoreFX versions |
| Mono | `Type.GetType("Mono.Runtime") != null`, then `mono --version` |
| JIT | A `compatjit` module in the process means LegacyJIT-x64; only `clrjit` means RyuJIT |
| OS | `ver` / `winver` / registry `UBR`; `lsb_release -a`; `sw_vers`; `RuntimeInformation.OSDescription` |
| Force JIT early | `RuntimeHelpers.PrepareMethod` |

**Case studies**

| Case | What happened | Lesson |
|---|---|---|
| StringBuilder | CLR2 used one doubling buffer. CLR4 uses linked chunks: Append got faster, ToString and the indexer slower | Updates shift trade-offs |
| Dictionary string hashing | .NET Framework switches to randomized hashing after 100 collisions; .NET Core always randomizes | Performance can change mid-run; config can switch algorithms |
| IList.Count on Mono | 4.9 → 5.2: `string[]` as `IList<object>`.Count went from 5 ns to about 1.5–2.4 µs; Rider tests went from 4 s to 18 s | Trivial APIs can regress. Find it by sorting tests by delta and profiling the shortest regressed one |
| GetLastWriteTime (Mono 5.12) | Nanosecond timestamps didn't match the second-precision ones from 5.10, so everything rebuilt | Harmless-looking changes hurt |
| switch + compiler | Legacy compiler: static Dictionary. Roslyn: FNV hash + binary search | IL depends on the compiler version |
| params | `Foo()` allocates `new int[0]` on 4.5 and uses `Array.Empty<T>()` on 4.6+ | IL depends on the target framework |
| Swap | A tuple swap adds an IL local that the temp-variable swap doesn't | Check compiler output; intuition fails |
| Huge method | Jitting a 1M-operation method took 612 ms on the first call | JIT cost can dominate cold start |
| Windows update | A RyuJIT bug fix arrived only in 10.0.15063.608+ | The OS revision number matters |
| Meltdown/Spectre | Patches cost up to 30% | Security fixes cost speed |
| Windows Defender | Build test: 28 s with Defender on vs 4 s off. A macOS screen saver caused a 300% slowdown | Exclude work directories; watch for background activity |
| Skylake PAUSE | Went from about 10 to about 140 cycles; .NET spin-waits lost up to 50% (fixed in Core 2.1 / Framework 4.8) | A new CPU can regress |
| Physical world | An i9 MacBook throttled below the i7; shouting at HDDs causes latency spikes; drop protection parks disk heads | Control physical conditions |

## Worked Example
**Diagnosing the Mono IList.Count regression.**
1. The upgrade made the Rider completion test suite go from about 4 s to 18 s.
2. Build two revisions that differ only in the Mono version.
3. Sort all tests by the change in duration.
4. Pick the *shortest* test that regressed, since it is easiest to profile.
5. Profile it and narrow down to `IList<object>.Count` on an array (about 300× slower).
6. Write a microbenchmark that reproduces it, then report it upstream.

The cause was a "lazy array interfaces" dispatch bug.

## Key Takeaways
1. Record and share the full environment with every result.
2. Measure after any runtime, compiler, OS or hardware change, even a "minor" one.
3. Always build Release, and check `Prefer32bit` on .NET Framework.
4. Exclude work directories from antivirus and watch for background CPU, disk and network activity.
5. Benchmark on hardware similar to your users'. Remote sessions break UI and HiDPI benchmarks.
6. Compare operating systems on identical hardware (the author used three identical Mac minis).

## Connects To
- **ch02**: environment-caused pitfalls (debugger, power mode).
- **ch05**: false anomalies caused by CI agent and environment changes.
- **ch07 / ch08**: JIT- and CPU-specific effects in depth.
- **ch09**: the OS and hardware timer layer.
