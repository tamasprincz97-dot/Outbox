# Chapter 9: Collections: Enumeration and LINQ
<!-- source: performance-improvements-in-net-10.md lines 4208-4924 -->

## Core Idea
In .NET 10, `foreach` over an `IEnumerable<T>` that is really a `List<T>`, `T[]`, `Stack<T>`, `Queue<T>` or `ConcurrentDictionary` usually allocates no enumerator. The JIT devirtualizes, inlines and stack-allocates it, and the library enumerators were rewritten to let that happen. LINQ now short-circuits whole operator chains (`OrderBy/Distinct/Union/Reverse…` + `Contains`) and adds `Shuffle`, `Sequence`, `LeftJoin`/`RightJoin` that beat hand-rolled versions.

## Frameworks Introduced
- **Enumerator stack allocation via PGO + escape analysis**
  - When it applies: `foreach` over an `IEnumerable<T>`-typed field/param whose dominant concrete type is a BCL collection.
  - How: dynamic PGO sees the hot concrete enumerator type. Guarded devirtualization then inlines `GetEnumerator/MoveNext/Current/Dispose`. If nothing escapes, the boxed enumerator lives on the stack. `IEnumerator<T>` is now `[Intrinsic]` (dotnet/runtime#116978).
  - Limits: every enumerator member, including the no-op `Dispose`, must inline, or the enumerator escapes and is heap-allocated. Custom enumerators with large or cold-split `MoveNext` still allocate.
- **Re-merged `MoveNext` (no `MoveNextRare`)** (dotnet/runtime#118425, `PriorityQueue` #118467)
  - Why: on long lists PGO saw `MoveNextRare` as cold and would not inline it, so the enumerator escaped. A single combined `MoveNext` inlines with or without PGO.
- **PGO inference for OSR methods** (dotnet/runtime#118461)
  - Why: long loops transition to OSR-compiled code, which carries no PGO probes. Without probes the tail `Dispose` call was not devirtualized, so the enumerator escaped. The JIT now infers `Dispose`'s profile from the other enumerator probes.
- **Branch-minimal enumerators** (`Stack<T>` #117328, `Queue<T>` #117341, `ConcurrentDictionary` #116949)
  - `Stack<T>`: start index = count, decrement; one `(uint)index < (uint)array.Length` check covers first-call, ended, empty and bounds. That cuts 5 branches to 2.
  - `Queue<T>`: `if ((uint)index < (uint)array.Length) read; else { index -= Length; read; }`. The bounds check disappears for the head→end segment; only the wrapped segment pays it.
  - `ConcurrentDictionary`: `switch`/`goto` state machine (an irreducible loop) rewritten as a plain `while` (reducible). Smaller code inlines, and the enumerator can be stack-allocated.
- **Iterator-specialized `Contains`** (dotnet/runtime#112684)
  - How: ~30 `Contains` overrides on LINQ's internal iterators. `OrderBy`, `Distinct`, `Union`, `Reverse`, `Append`, `Concat`, `SelectMany` and `DefaultIfEmpty` followed by `Contains` search the source directly, with no sort, set or buffer.
- **`Shuffle` with reservoir sampling + hypergeometric `Contains`** (dotnet/runtime#112173)
  - `Shuffle().Take(n)`: single pass, O(n) memory (reservoir), same distribution as full shuffle-then-take.
  - `Shuffle().Take(n).Contains(x)`: count matches, then compute P(no match) = Π (total−i−equal)/(total−i) and draw once.
  - `Shuffle().First()` on `IList<T>` picks a random index. `Shuffle().Count()` and `Shuffle().Contains()` delegate to the source.
- **`Enumerable.Sequence<T>(start, endInclusive, step)`** (any `INumber<T>`)
  - How: when `step == 1` it reuses `Range`'s implementation, now generic internally, so it inherits all of `Range`'s fast paths.
- **`LeftJoin` / `RightJoin`** (dotnet/runtime#110872): native outer joins, ~2× faster and ~45% less allocation than `GroupJoin + SelectMany + DefaultIfEmpty`.
- **Span-based `Skip/Take` → `ToArray/ToList`** (dotnet/runtime#112401): if the source is `T[]` or `List<T>`, slice the span and `CopyTo` (vectorizable).
- **`UseSizeOptimizedLinq` feature switch** (dotnet/runtime#111743, #109978, #118156)
  - Native AOT historically got a size-optimized `System.Linq` without most specializations. It is now a switch, and the high-value specializations are back in the size build.

## Key Concepts
- **Struct enumerator**: `public Enumerator GetEnumerator()` returning a struct; `foreach` on the concrete type binds to it with no allocation and no interface dispatch.
- **Guarded devirtualization (GDV)**: JIT emits `if (obj is HotType) inlined-path else interface-call`, driven by PGO data.
- **Escape analysis**: proves an object never leaves the frame, so it can be stack-allocated.
- **OSR (on-stack replacement)**: mid-execution jump from tier-0 loop code to optimized code; OSR bodies carry no PGO instrumentation.
- **Irreducible loop**: a loop with multiple entry points (e.g. `goto case` state machines). The JIT optimizes these poorly.
- **Iterator specialization**: LINQ operators return internal `Iterator<T>` subclasses carrying source info, so the next operator can shortcut (e.g. `OrderBy().First()` is O(N) min, not a sort).
- **Reservoir sampling**: fill an n-slot reservoir, then overwrite slots with decreasing probability. Gives a uniform n-sample in one pass.
- **Hypergeometric distribution**: probability of drawing k matches without replacement; used to answer `Shuffle().Take(n).Contains(x)` without shuffling.

## Mental Models
- Think of `IEnumerable<T>` parameters as "nearly free" in .NET 10 for BCL collections. Do not refactor public APIs to concrete types just to dodge enumerator allocations. Measure first.
- Write enumerators like .NET 10's `Stack<T>`: one combined `MoveNext`, one unsigned bounds compare, no cold helper split. Small enough to inline means the enumerator can be stack-allocated.
- Prefer producing LINQ pipelines over materializing (`ToList()`) inside producer methods. The consumer's `First`/`Contains`/`Count` can then shortcut the producer's `OrderBy`/`Distinct`.
- Use `Shuffle().Take(n)` for random sampling instead of shuffling an array copy.

## Anti-patterns
- **Splitting `MoveNext` into hot/`Rare` halves for inlining**: under modern PGO the cold half blocks inlining and forces a heap enumerator.
- **`switch`/`goto case` state machines in hot loops**: they create irreducible loops. Use a structured `while`.
- **`% array.Length` for ring-buffer wrap**: costs a division. Use the unsigned compare + subtract pattern so the JIT drops bounds checks.
- **Hand-rolled left join via `GroupJoin().SelectMany(DefaultIfEmpty)`**: use `LeftJoin`/`RightJoin`.
- **Manual `ToArray()` + `Random.Shuffle` + `Take`**: buffers everything. `Shuffle().Take(n)` allocates 5% as much.
- **`for` loop + `List.Add` to fill numeric ranges**: `AddRange(Enumerable.Sequence(...))` is ~40× faster.
- **Native AOT apps assuming JIT-LINQ performance**: check `UseSizeOptimizedLinq` when LINQ is hot.

## Code Examples
```csharp
// Stack<T> enumerator in .NET 10: one check replaces first-call/ended/empty/bounds checks
if ((uint)index < (uint)array.Length)

// Queue<T> wrap-around without % and with the bounds check elided on the first segment
if ((uint)index < (uint)array.Length)
{
    _currentElement = array[index];
}
else
{
    index -= array.Length;
    _currentElement = array[index];
}
```
- **What it demonstrates**: the unsigned-compare idiom that lets the JIT prove in-bounds access and fold several branches into one.

```csharp
// Shuffle().Take(n).Contains(x): hypergeometric, no shuffle needed
double probOfDrawingZeroMatches = 1;
for (long i = 0; i < _takeCount; i++)
{
    probOfDrawingZeroMatches *= (double)(totalCount - i - equalCount) / (totalCount - i);
}

return Random.Shared.NextDouble() > probOfDrawingZeroMatches;
```
- **What it demonstrates**: replacing an O(N) buffer + shuffle with closed-form probability.

```xml
<!-- Native AOT: opt back into speed-optimized LINQ -->
<UseSizeOptimizedLinq>false</UseSizeOptimizedLinq>
```

## Reference Tables
**`foreach` over `List<int>` typed as `IEnumerable<int>` (.NET 10 progression)**

| Count | Preview 7 | + #118425 (merged MoveNext) | + #118461 (OSR PGO) |
| --- | --- | --- | --- |
| 500 | 214.1 ns / 0 B | 221.2 ns / 0 B | 216.5 ns / 0 B |
| 5000 | 4,767.1 ns / 40 B | 2,153.6 ns / 0 B | 2,082.4 ns / 0 B |
| 15000 | 13,824.4 ns / 40 B | 14,724.9 ns / 40 B | 6,525.3 ns / 0 B |

**Enumerators, .NET 9 → .NET 10**

| Benchmark | .NET 9 | .NET 10 | Ratio | Alloc 9 → 10 |
| --- | --- | --- | --- | --- |
| `Stack<int>` direct (10) | 23.317 ns | 4.502 ns | 0.19 | – |
| `Stack<int>` as `IEnumerable` | 30.893 ns | 7.906 ns | 0.26 | 40 B → 0 |
| `Queue<int>` direct (wrapped) | 24.340 ns (79 br) | 7.192 ns (37 br) | 0.30 | – |
| `Queue<int>` as `IEnumerable` | 30.695 ns (103 br) | 8.672 ns (50 br) | 0.28 | 40 B → 0 |
| `ConcurrentDictionary` (1000) | 4,232.8 ns | 664.2 ns | 0.16 | 56 B → 0 |

**LINQ `X().Contains(999)` over 1000-int array**

| Chain | .NET 9 | .NET 10 | Ratio | Alloc 9 → 10 |
| --- | --- | --- | --- | --- |
| `Distinct` | 16,967.31 ns | 46.72 ns | 0.003 | 58656 B → 64 B |
| `Union` | 16,910.57 ns | 55.56 ns | 0.003 | 58664 B → 72 B |
| `OrderBy` | 12,884.28 ns | 50.14 ns | 0.004 | 12280 B → 88 B |
| `Concat` | 3,065.17 ns | 54.58 ns | 0.02 | 88 B → 56 B |
| `Append` | 2,931.97 ns | 52.06 ns | 0.02 | 88 B → 56 B |
| `SelectMany` | 2,950.64 ns | 60.42 ns | 0.02 | 192 B → 128 B |
| `Where.Select` | 1,782.05 ns | 260.25 ns | 0.15 | 104 B → 104 B |
| `Reverse` | 479.59 ns | 51.80 ns | 0.11 | 4072 B → 48 B |

**New LINQ vs hand-rolled (.NET 10)**

| Benchmark | Manual | LINQ | Ratio | Alloc ratio |
| --- | --- | --- | --- | --- |
| Fill `List<short>` 42..1042 vs `AddRange(Sequence)` | 1,479.99 ns | 37.42 ns | 0.03 | — |
| `Shuffle().Take(10).ToList()` (1000) | 4.150 µs / 4232 B | 3.801 µs / 192 B | 0.92 | 0.05 |
| `Shuffle().Take(10).Contains(2000)` | 3,900.99 ns / 4136 B | 79.12 ns / 96 B | 0.02 | 0.02 |
| `LeftJoin` vs `GroupJoin+SelectMany` | 29.02 µs / 65.84 KB | 15.23 µs / 36.95 KB | 0.53 | 0.56 |
| `Skip(200).Take(200).ToList()` (.NET 9 → 10) | 1,218.9 ns | 257.4 ns | 0.21 | — |

## Worked Example
**Why a 15,000-item `List<T>` behind `IEnumerable<T>` still allocated, and how .NET 10 fixed it.**
```csharp
private IEnumerable<int> _enumerable; // = Enumerable.Range(0, Count).ToList()
public int Sum() { int sum = 0; foreach (int item in _enumerable) sum += item; return sum; }
```
1. Count 500: PGO sees `List<int>.Enumerator`. GDV inlines everything, and the enumerator is stack-allocated (0 B).
2. Count 5000 (40 B): `MoveNextRare` ran once per 5000 calls, so PGO judged it cold and did not inline it. The enumerator escaped through that call. Fix #118425 merges it back into `MoveNext`.
3. Count 15000 (40 B): the loop ran long enough to trigger OSR. OSR code has no PGO probes, so the trailing `IEnumerator<T>.Dispose()` (a no-op) was not devirtualized. The enumerator escaped through `Dispose`. Fix #118461 infers `Dispose`'s profile from the other enumerator probes.
4. Result: 13,824 ns / 40 B → 6,525 ns / 0 B. Verify in your own code with `[MemoryDiagnoser]` (Allocated column) and `[DisassemblyDiagnoser]` (code size). On Windows, use `[HardwareCounters(HardwareCounter.BranchInstructions)]` to count branches.

## Key Takeaways
1. Stop hand-converting `IEnumerable<T>` loops to concrete-type loops for BCL collections. .NET 10 usually stack-allocates the enumerator. Confirm with `MemoryDiagnoser`.
2. For custom collections, write one compact, inlineable `MoveNext` with unsigned bounds compares. Avoid cold-helper splits and `goto case` state machines.
3. Return LINQ pipelines rather than materialized lists when consumers may only `First`/`Contains`/`Count`. .NET 10 shortcuts `Contains` after ~30 operators.
4. Adopt `LeftJoin`/`RightJoin`, `Shuffle`, and `Sequence` over hand-written equivalents. They are both faster and allocate less.
5. `Skip/Take` → `ToList/ToArray` on arrays and lists is now a span copy (~5× faster). There is no need to hand-slice.
6. In Native AOT, if LINQ is hot, measure with `<UseSizeOptimizedLinq>false</UseSizeOptimizedLinq>`.

## Connects To
- **Ch 2 (JIT deabstraction)**: escape analysis, stack allocation, and GDV are what make enumerator allocation disappear.
- **Ch 3 (Bounds checking)**: the `(uint)index < (uint)array.Length` idiom behind the `Stack`/`Queue` wins.
- **Ch 5 (Inlining)**: the enumerator must fully inline before it can avoid escaping.
- **Ch 7 (Native AOT)**: `UseSizeOptimizedLinq` and the size/speed LINQ build trade-off.
- **Ch 8 (Primitives)**: `Shuffle`'s sampling parallels `Random.GetItems`.
- **Ch 10 (Frozen/other collections)**: lookup-side collection improvements.
- **Deep .NET LINQ deep dives**: https://www.youtube.com/watch?v=xKr96nIyCFM

## Key PRs
- `dotnet/runtime#116978`: `IEnumerator<T>` marked `[Intrinsic]` for JIT reasoning.
- `dotnet/runtime#118425`: `List<T>` enumerator merges `MoveNextRare`, so it stack-allocates at larger sizes.
- `dotnet/runtime#118461`: PGO infers missing OSR instrumentation for enumerator `Dispose`.
- `dotnet/runtime#117328`: `Stack<T>` enumerator cut to 2 branches.
- `dotnet/runtime#117341`: `Queue<T>` enumerator wrap without bounds check on first segment.
- `dotnet/runtime#116949`: `ConcurrentDictionary` enumerator becomes a reducible `while` loop.
- `dotnet/runtime#112684`: ~30 specialized `Contains` implementations in LINQ.
- `dotnet/runtime#112173`: `Enumerable.Shuffle` (reservoir sampling, hypergeometric `Contains`).
- `dotnet/runtime#110872`: `LeftJoin` / `RightJoin`.
- `dotnet/runtime#111743`, `dotnet/runtime#118156`: `UseSizeOptimizedLinq` feature switch; key specializations restored in the size build.
