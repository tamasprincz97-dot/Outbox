# Chapter 14: Peanut Butter (many small wins) and What's Next
<!-- source: performance-improvements-in-net-10.md lines 7374-7475 -->

## Core Idea
"Peanut butter" means many small overheads spread thinly across the stack. .NET 10 scrapes them off: GC (DATAS tuning), interop (FCALL to QCALL), formatting, conversions, enum/type plumbing and polyfills. Each gain is small, but together they lower the baseline cost of every app. Most arrive on upgrade. The adoptable ones are `PinnedGCHandle<T>`/`GCHandle<T>`/`WeakGCHandle<T>`, UTF-8 hex `Convert`, `DefaultInterpolatedStringHandler.Text`, and the DATAS gen0 knobs. The section closes with a call to measure: run your own workloads on .NET 10, compare, and report regressions.

## Frameworks Introduced
- **DATAS tuning** (#105545, knobs in #118762)
  - What: Dynamic Adaptation To Application Sizes. It was introduced in .NET 8 and is the default for Server GC since .NET 9.
  - How: .NET 10 cuts unnecessary GC work, smooths pauses under high allocation rates, and fixes fragmentation accounting that caused extra gen1 GCs.
  - Result: fewer collections, steadier throughput, more predictable latency.
  - New config knobs control how gen0 grows.
- **Strongly typed GC handles** (#111307): `GCHandle<T>`, `PinnedGCHandle<T>` and `WeakGCHandle<T>`. They are safer than the untyped `GCHandle` and cheaper: pin + free is 27.80 ns to 22.73 ns.
- **FCALL elimination**: runtime-internal managed-to-native calls moved to QCALLs (P/Invoke style). QCALLs avoid helper method frames.
  - PRs include #107218 (`Exception`/`GC`/`Thread`), #106497 (`object`), #107152 (profiler), and #108415/#108535 (reflection).
  - Every FCALL that touched managed memory or threw is now gone, which helps reliability as well as speed.

## Small wins at a glance
| Area | Change | PR |
| --- | --- | --- |
| Mono interpreter / Wasm | Optimized opcodes (switch, newarr, memory barriers); vectorized shifts, `Abs`/`Divide`/`Truncate`; `PackedSimd` in `Convert` hex/base64 | #107423, #107430, #107325, #114669, #113743, #115062 |
| Hex conversion | UTF-8 overloads of `Convert.FromHexString` / `TryToHexStringLower` etc. | #117965 |
| Formatting | `DefaultInterpolatedStringHandler.Text` exposes the formatted `ReadOnlySpan<char>` with no `string` | #112171 |
| String interpolation | Fewer null checks for nullable inputs: `$"{v} {v} {v} {v}"` 34.21 ns to 29.47 ns | #114497 |
| Enum plumbing | `EnumConverter` uses `MemoryExtensions.Split`, so no `string[]` or substrings | #118288 |
| NRBF decoding | `decimal` ctor array replaced by a span collection expression (stack) | #107797 |
| TypeConverters | `Size`/`SizeF`/`Point`/`Rectangle` parse with span `Split` + interpolation | #111349 |
| Generic math | The remaining `TryConvertXx` methods marked `AggressiveInlining` | #112061 |
| `ThrowIfNull` polyfill | C# 14 static extension members let netstandard/netfx-targeting libraries use `ThrowIfNull`; ~2,500 call sites | #114644 |
| FileProviders | `PollingWildCardChangeToken` hashes with no allocations; `CompositeFileProvider` skips `NullChangeToken`s | #116175, #115684 |
| Reflection | `Type.AssemblyQualifiedName` is cached: 132.345 ns / 712 B to 1.218 ns / 0 B | #118389 |

## Mental Models
- Think of each of these as a tax cut on every app. You get it by upgrading, not by changing code. Measure the whole app (throughput, p99, working set, gen0/gen1 counts), not micro-benchmarks, to see the sum.
- Use `PinnedGCHandle<T>` (with `Dispose`) instead of `GCHandle.Alloc(obj, GCHandleType.Pinned)`/`Free` in new interop code. You get type safety and lower cost.
- Use DATAS knobs only after measuring. The .NET 10 defaults already fix the extra-gen1 and pause-spike behavior.

## Anti-patterns
- **Untyped `GCHandle` in new code**: it is easy to misuse and slower. Prefer the generic handle types.
- **Caching `AssemblyQualifiedName` yourself**: the runtime caches it now.
- **Transcoding UTF-8 to UTF-16 just to call `Convert.FromHexString`**: use the UTF-8 overloads.
- **`handler.ToStringAndClear()` just to inspect formatted text in a custom handler**: read `DefaultInterpolatedStringHandler.Text` instead.

## Code Examples
```csharp
private byte[] _array = new byte[16];

[Benchmark(Baseline = true)]
public void Old() => GCHandle.Alloc(_array, GCHandleType.Pinned).Free();

[Benchmark]
public void New() => new PinnedGCHandle<byte[]>(_array).Dispose();
```
- **What it demonstrates**: the strongly typed pinning handle is the cheaper, safer replacement (0.82x).

## Reference Tables
| Method | .NET 9 | .NET 10 | Ratio | Alloc |
| --- | --- | --- | --- | --- |
| `typeof(Dictionary<int,string>).AssemblyQualifiedName` | 132.345 ns | 1.218 ns | 0.009 | 712 B to 0 B |
| `$"{_value} {_value} {_value} {_value}"` | 34.21 ns | 29.47 ns | 0.86 | - |
| `GCHandle.Alloc(Pinned).Free()` vs `PinnedGCHandle<T>` (.NET 10) | 27.80 ns | 22.73 ns | 0.82 | - |

## What's Next
- The author's thesis: .NET performance comes from relentless iteration and many targeted improvements that compound. Micro-benchmarks only illustrate it. The real target is responsiveness, scalability and cost of whole applications.
- Action: run your real workloads on .NET 10 against .NET 9. Measure, and file issues or PRs for regressions or missed opportunities.

## Key Takeaways
1. Upgrade to get DATAS tuning (fewer gen1 GCs, smoother pauses), FCALL removal, and dozens of allocation trims, all with zero code change.
2. Adopt `GCHandle<T>`/`PinnedGCHandle<T>`/`WeakGCHandle<T>` for new interop and pinning code.
3. Use the UTF-8 `Convert` hex overloads and `DefaultInterpolatedStringHandler.Text` to avoid transcoding and string materialization.
4. Validate with app-level metrics (GC counts, p99, RSS). Tune the DATAS gen0 knobs only when the data says so.

## Connects To
- **Ch 1**: BenchmarkDotNet `--runtimes net9.0 net10.0` comparisons to validate these gains.
- **Ch 7**: VM, threading and Native AOT. FCALL to QCALL and GC handles are runtime/VM work.
- **Ch 8**: reflection and primitives. The `AssemblyQualifiedName` cache and generic-math conversion inlining extend it.
- **Ch 12**: `MemoryExtensions.Split` replaces `string.Split` in `EnumConverter`/TypeConverters.

## Key PRs
- `dotnet/runtime#105545`: DATAS tuning.
- `dotnet/runtime#118762`: DATAS gen0 configuration knobs.
- `dotnet/runtime#111307`: `GCHandle<T>`, `PinnedGCHandle<T>`, `WeakGCHandle<T>`.
- `dotnet/runtime#107218`: FCALL removal (one of a dozen-plus PRs).
- `dotnet/runtime#117965`: UTF-8 hex `Convert`.
- `dotnet/runtime#112171`: `DefaultInterpolatedStringHandler.Text`.
- `dotnet/runtime#118389`: cached `AssemblyQualifiedName`.
- `dotnet/runtime#114644`: `ThrowIfNull` polyfill via C# 14 static extensions.
