# Chapter 13: Collections and LINQ
<!-- source: performance-improvements-in-net-11.md lines 5741-6386 -->

## Core Idea
.NET 11 collections and LINQ win mostly by using facts they already have but used to throw away: the source's count, contiguous storage, its comparer, its hash-table layout, and how LINQ iterators were composed. Keep those facts visible (concrete types, compatible comparers, countable sources) and the library skips enumeration, temp storage and rehashing for you.

## Frameworks Introduced
- **Bulk copy instead of element loops**: `ImmutableArray.Create(array, start, length)` now uses `Array.Copy`.
  - When it applies: creating an `ImmutableArray<T>` slice from an array.
  - How: runtime-specialized copy (memmove for blittable data; tuned write-barrier helpers for references).
  - Gain: 2x for 1,000 ints.
- **Typed fast paths in `ImmutableArrayExtensions.SequenceEqual`**: stays on optimized paths when the other side is `T[]`, `List<T>` or any `ICollection<T>`.
- **Inline stack buffer for small results**: `Array.FindAll` gathers its first 4 matches in an inline stack buffer instead of a temp `List<T>`.
  - Gain: ~3x faster and 64-73% less allocation at 4-5 matches. Larger results still need growth storage.
- **Default-comparer value-type loop for `Dictionary.Remove`**: `Remove` gets the streamlined loop that lookup and insert already had.
  - When it applies: value-type `TKey` with the default comparer only.
  - Limits: reference-type keys and custom comparers still take the general (virtual-call) path.
- **Unsigned-compare chain walk in `HashSet<T>`**: tests entry index with `(uint)i < (uint)entries.Length`, which proves range so the JIT drops the bounds check. Small (~6%) but free.
- **Single lookup on match-and-remove**: `OrderedDictionary<TKey,TValue>` via `ICollection<KeyValuePair>.Remove(pair)` reuses the found entry index instead of hashing/walking again.
- **Compatible-hash-table clone (`HashSet<T>.UnionWith`)**:
  - When it applies: destination is empty AND source is a `HashSet<T>` with a compatible comparer.
  - How: reuses the copy-constructor fast path to clone the populated storage instead of re-inserting (no re-hash, no dup check, no resizes).
  - Gain: 19x faster, 70% less allocation for 4,096 ints.
- **Count-presized intermediate dictionary (`ToFrozenDictionary`)**: the temp `Dictionary` used to dedupe keys is now sized from the source's count when it is readily available. Allocation drops 63%.
- **Comparer-aware set equality**:
  - `ImmutableHashSet<T>.SetEquals(ImmutableHashSet<T> | HashSet<T>)` with a compatible comparer: count compare + membership probe, zero allocation.
  - `ImmutableSortedSet<T>.SetEquals(ImmutableSortedSet<T>)` with the same ordering comparer: count compare, then one lock-step linear walk of both enumerators; no temp `SortedSet<T>`.
  - Limits: arbitrary `IEnumerable<T>` or a different comparer still builds a temp set (input may be unordered or have duplicates).
- **`SortedSet<T>.GetViewBetween(...).Clear()`**: pre-sizes the to-remove list and walks it by index instead of shrinking it. Allocation drops ~46%.
- **Count flow through LINQ iterators**: `Append`/`Prepend`/`Concat` iterators can report total count when their sources can; `Skip(n).LastOrDefault()` now compares that count with `n` and returns default without enumerating.
- **Deferred overflow check in vectorized `Enumerable.Sum`**: still 4 vectors per iteration with 2 alternating accumulators. The overflow-tracking vector is now tested once after all vector loops, not after every group of 4. Checked semantics are unchanged.
- **Vector horizontal reduction for `Min`/`Max`**: for `byte`/`sbyte`/`short`/`ushort`, the final vector is reduced with shuffles instead of spilling to the stack and scanning scalars. Gain: 3.5-4x on `byte[]`.
- **`Enumerable.FullJoin` (new API)**: emits matched pairs plus unmatched elements from both sides, with `default` for the missing side.
- **Flat concatenation for `AsyncEnumerable`**: `Append`/`Prepend`/`Concat` keep one flat list of extra items/sequences instead of nesting an iterator per call. Enumeration drops from O(N²) to O(N), as sync `Enumerable` has done for years.

## Key Concepts
- **Compatible comparer**: both collections use equality (or ordering) rules that are the same, so the uniqueness/order of one is valid for the other. It unlocks the clone and `SetEquals` fast paths.
- **Iterator fact propagation**: internal `IEnumerable<T>` types in `System.Linq` expose extra facts (count, source, composed ops) that downstream operators read.
- **Inline stack buffer**: a small fixed-size buffer on the stack that holds the first few results with no heap allocation. Only the final exact-size result array is allocated.
- **Live view**: `SortedSet<T>.GetViewBetween` returns a window whose mutations hit the original set, so `Clear` must remove each node in range.
- **Checked SIMD sum**: vector adds plus a sign-based overflow mask; `Sum` must throw `OverflowException` on overflow.
- **Join family**: `Join` (matches only), `GroupJoin` (left plus a group of matches), `LeftJoin`/`RightJoin` (.NET 10), `FullJoin` (.NET 11).
- **Quadratic iterator nesting**: N wrapped iterators make yielding N values cost N + (N-1) + ... + 1 steps.

## Mental Models
- Think of every collection API as asking "what do I already know about the other argument?" Hand it a concrete `HashSet<T>`, `T[]`, `List<T>` or `ICollection<T>`, not a lazily projected `IEnumerable<T>`. A `.Select(x => x)` wrapper hides the facts.
- Use default comparers for value-type dictionary keys when you can. A custom `IEqualityComparer<T>` for a struct key turns off the streamlined `Remove`/lookup loops.
- Use `FullJoin`/`LeftJoin`/`RightJoin` when you need outer-join semantics. Hand-composed versions are both slower and easy to get wrong.
- To clone-and-extend a `HashSet<T>`, `new HashSet<T>(source, source.Comparer)` or `UnionWith` into an empty set are now both cheap. Avoid manual foreach-`Add`.

## Anti-patterns
- **Hand-rolled full outer join** (`GroupJoin` + `SelectMany` + `DefaultIfEmpty` + `Concat` + `Where(!left.Any(...))`): the `Any` re-search is O(N·M). It is 16x slower and allocates 2x more than `FullJoin`.
- **Element-by-element copy loops into immutable/array storage**: `Array.Copy`/`ImmutableArray.Create(src, start, len)` are runtime-specialized and now faster than any managed loop.
- **Repeated `AsyncEnumerable.Append` on .NET 10**: quadratic. On .NET 10, collect into a `List<T>` and enumerate once. On .NET 11 the chain is linear.
- **Mismatched comparers between sets**: e.g. `StringComparer.Ordinal` vs `OrdinalIgnoreCase`. This silently drops `UnionWith`/`SetEquals` back to the slow, allocating path.
- **Feeding `ToFrozenDictionary` an uncountable lazy query** when an array or list is available: you lose the presize and pay temp-dictionary growth (inference from the "count readily available" condition).
- **Manual `TryGetValue` + `Remove` pairs on `OrderedDictionary`**: no longer needed for performance. `ICollection<KVP>.Remove(pair)` does one lookup.

## Code Examples
```csharp
[MemoryDiagnoser(false), HideColumns("Job", "Error", "StdDev", "RatioSD", "Median")]
public class Benchmarks
{
    private readonly HashSet<int> _source = new(Enumerable.Range(0, 4_096));

    [Benchmark]
    public HashSet<int> FreshDestinationUnionWith()
    {
        HashSet<int> destination = [];
        destination.UnionWith(_source);
        return destination;
    }
}
```
- **What it demonstrates**: empty destination + same default comparer triggers storage clone instead of 4,096 hash-and-insert operations.

```csharp
private const int N = 10_000;
private List<(int Id, string Name)> _left = Enumerable.Range(0, N).Select(i => (i, $"item{i}")).ToList();
private List<(int Id, decimal Amount)> _right = Enumerable.Range(N / 4, N).Select(i => (i, (decimal)i * 1.5m)).ToList();

[Benchmark(Baseline = true)]
public int FullJoin_Manual() =>
    _left.GroupJoin(_right, l => l.Id, r => r.Id, (l, rs) => (l, rs))
         .SelectMany(x => x.rs.DefaultIfEmpty(), (x, r) => (x.l, r))
         .Concat(_right
             .Where(r => !_left.Any(l => l.Id == r.Id))
             .Select(r => (l: default((int Id, string Name)), r)))
         .Count();

[Benchmark]
public int FullJoin_New() => _left.FullJoin(_right, l => l.Id, r => r.Id).Count();
```
- **What it demonstrates**: the pre-.NET 11 workaround versus the new operator (net11.0 only).

## Reference Tables
| Method | Runtime | Mean | Ratio | Allocated | Alloc Ratio |
| --- | --- | --- | --- | --- | --- |
| ImmutableArray `CreateSlice` (1,000) | .NET 10.0 / 11.0 | 552.5 ns / 277.7 ns | 0.50 | – | – |
| `ImmutableArray.SequenceEqual(List)` | .NET 10.0 / 11.0 | 925.8 ns / 122.2 ns | 0.13 | – | – |
| `Array.FindAll` Size=4 | .NET 10.0 / 11.0 | 27.61 ns / 9.212 ns | 0.33 | 112 B / 40 B | 0.36 |
| `Dictionary<Guid,int>.Remove` | .NET 10.0 / 11.0 | 5.285 ns / 4.321 ns | 0.82 | – | – |
| `HashSet.Contains` x4096 | .NET 10.0 / 11.0 | 7.870 μs / 7.388 μs | 0.94 | – | – |
| `OrderedDictionary` ICollection Remove x10k | .NET 10.0 / 11.0 | 220.7 ms / 179.0 ms | 0.81 | – | – |
| `HashSet.UnionWith` into empty | .NET 10.0 / 11.0 | 46.207 μs / 2.433 μs | 0.05 | 252.27 KB / 76.07 KB | 0.30 |
| `ToFrozenDictionary` (4,096) | .NET 10.0 / 11.0 | – | – | 347.17 KB / 127.16 KB | 0.37 |
| `ImmutableHashSet.SetEquals(HashSet)` 10k | .NET 10.0 / 11.0 | 478.6 μs / 230.9 μs | 0.48 | 157.99 KB / – | 0 |
| `ImmutableSortedSet.SetEquals` 10k | .NET 10.0 / 11.0 | 767.7 μs / 117.6 μs | 0.15 | 430.02 KB / – | 0 |
| `SortedSet` view `Clear` 10k | .NET 10.0 / 11.0 | – | – | 193.15 KB / 103.93 KB | 0.54 |
| `Append(6).Skip(10).LastOrDefault()` | .NET 10.0 / 11.0 | 44.89 ns / 16.32 ns | 0.36 | 144 B / 112 B | 0.78 |
| `int[32].Sum()` | .NET 10.0 / 11.0 | 5.609 ns / 4.731 ns | 0.84 | – | – |
| `byte[64].Max()` | .NET 10.0 / 11.0 | 7.827 ns / 2.059 ns | 0.26 | – | – |
| FullJoin manual vs new (10k) | .NET 11.0 | 27.615 ms / 1.702 ms | 0.06 | 3.23 MB / 1.56 MB | 0.48 |
| AsyncEnumerable 1,000 Appends + `SumAsync` | .NET 10.0 / 11.0 | 8.253 ms / 28.49 μs | 0.00345 | 187.57 KB / 136.77 KB | 0.73 |

Fast-path preconditions:

| API | Fast path requires |
| --- | --- |
| `HashSet.UnionWith` | destination empty + source `HashSet<T>` with compatible comparer |
| `ImmutableHashSet.SetEquals` | other is `ImmutableHashSet<T>`/`HashSet<T>` with compatible comparer |
| `ImmutableSortedSet.SetEquals` | other is sorted set with same ordering comparer |
| `Dictionary.Remove` streamlined loop | value-type key + default comparer |
| `ToFrozenDictionary` presize | source count readily available |
| `Skip(n).LastOrDefault()` short-circuit | upstream `Append`/`Prepend`/`Concat` over countable sources |

## Worked Example
**AsyncEnumerable Append chain (dotnet/runtime#122389)**
```csharp
var seq = AsyncEnumerable.Empty<int>();
for (int i = 0; i < 1_000; i++) seq = seq.Append(i);
return await seq.SumAsync();
```
- .NET 10: each `Append` wraps the previous iterator. Yielding item 0 traverses 1,000 wrappers, item 1 traverses 999, and so on. That is about 500,000 `MoveNextAsync` hops: **8.253 ms**.
- .NET 11: `Append` recognizes an existing append iterator and adds to one flat representation. That is about 1,000 hops: **28.49 μs** (290x faster), with 27% less allocation (fewer wrapper objects).
- Lesson: async LINQ in the box (since .NET 10) is catching up on the algorithmic specializations that sync `Enumerable` has had for years. Concat-style chains are now safe.

## Key Takeaways
1. Pass concrete collections (`T[]`, `List<T>`, `HashSet<T>`, `ICollection<T>`) to collection APIs. Fast paths key off runtime type and count.
2. Keep comparers consistent across sets you union/compare. Matching comparers unlock clone and zero-allocation `SetEquals`.
3. Replace hand-written outer joins with `FullJoin` (.NET 11) or `LeftJoin`/`RightJoin` (.NET 10+).
4. Stop hand-vectorizing `Sum`/`Min`/`Max` over primitive arrays. `Enumerable` already uses SIMD and is faster again in .NET 11.
5. Building long `AsyncEnumerable` concat/append chains is now linear. On .NET 10, buffer into a list instead.
6. Measure with `[MemoryDiagnoser]`: many wins here are allocation-only (`ToFrozenDictionary`, `SortedSet` view `Clear`).

## Connects To
- **Ch02**: devirtualized default-comparer paths (`EqualityComparer<T>.Default`) are what make value-type `Dictionary` loops cheap.
- **Ch04**: the `HashSet<T>` unsigned-compare trick is the canonical bounds-check-elimination idiom.
- **Ch06**: vectorized `Sum`/`Min`/`Max` and horizontal shuffle reductions.
- **Ch12**: `SequenceEqual` and other comparison fast paths over spans.
- **Ch20**: `AsyncEnumerable` iterators are async state machines. Nesting multiplies `MoveNextAsync` cost.
- **`Enumerable.FullJoin`**: https://learn.microsoft.com/dotnet/api/system.linq.enumerable

## Key PRs
- `dotnet/runtime#119896`: `ImmutableArray.Create` uses `Array.Copy`.
- `dotnet/runtime#118932`: `ImmutableArray.SequenceEqual` fast paths for arrays/lists/`ICollection<T>`.
- `dotnet/runtime#120336`: `Array.FindAll` inline stack buffer for first 4 matches.
- `dotnet/runtime#125884`: `Dictionary.Remove` value-type default-comparer loop.
- `dotnet/runtime#122952`: `HashSet.UnionWith` clone into empty compatible destination.
- `dotnet/runtime#128300`: `ToFrozenDictionary` presizes temp dictionary.
- `dotnet/runtime#126309` / `#126549`: `ImmutableHashSet`/`ImmutableSortedSet` `SetEquals` fast paths.
- `dotnet/runtime#123306`: `Skip` + `LastOrDefault` uses `Append`/`Concat` count.
- `dotnet/runtime#127429` / `#127995`: `Sum` deferred overflow check; `Min`/`Max` vector reduction.
- `dotnet/runtime#127236` / `#122389`: `FullJoin`; flat `AsyncEnumerable` concatenation.
