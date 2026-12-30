# Chapter 10: Collections: Frozen Collections, BitArray, Other Collections
<!-- source: performance-improvements-in-net-10.md lines 4925-5292 -->

## Core Idea
.NET 10 makes the read-heavy collections faster with no code change. Frozen lookups on small integral/enum keys become array indexing. Alternate (span) lookups lose their generic-virtual cost. `Dictionary<string,…>` lookups with constant keys get JIT-folded `string.Equals`. A handful of new escape-hatch APIs (`CollectionsMarshal.AsBytes(BitArray)`, index-returning `OrderedDictionary` methods, `ImmutableArray<T>.Builder` storage, public `InlineArrayN<T>`) let you skip copies and repeated lookups.

## Frameworks Introduced
- **Dense integral/enum `FrozenDictionary` specialization** (dotnet/runtime#111886, #112298)
  - When it applies: `TKey` is an integral primitive of `int` size or smaller (`byte`, `sbyte`, `char`, `short`, `ushort`, `int`, `uint`) or an enum backed by one, *and* the key values are densely packed.
  - How: storage becomes a plain array indexed by the key value. A lookup is one bounds check plus a load.
  - Limits: used only when values are dense. Sparse keys fall back to the hashed implementations. `long`-sized keys are not covered.
- **Delegate-cached alternate lookup for Frozen collections** (dotnet/runtime#108732)
  - When it applies: `frozen.GetAlternateLookup<ReadOnlySpan<char>>()` (or any alternate key) on `FrozenDictionary`/`FrozenSet`.
  - How: the lookup was a generic virtual method (GVM), which is slow on every call. Now a single GVM call returns a lookup delegate, which is cached. Each later lookup is a delegate invoke with no GVM dispatch.
  - Limits: getting the alternate lookup still pays the GVM cost once. Hoist `GetAlternateLookup` out of hot loops.
- **`CollectionsMarshal.AsBytes(BitArray)`** (dotnet/runtime#116308)
  - How: returns a `Span<byte>` over the `BitArray`'s live backing storage, now `byte[]` instead of `int[]`. You can feed it to vectorized helpers such as `TensorPrimitives.HammingBitDistance`, or mutate bits in place.
  - Side effects: the `byte[]` constructor now uses vectorized copy, about 2× faster.
- **Dictionary constant-string lookup folding** (dotnet/runtime#117427)
  - When it applies: `dict["literal"]` / `TryGetValue("literal", …)` on `Dictionary<string, TValue>` with the default comparer.
  - How: the inlined `TryGetValue` fast path now calls the `string` helpers the JIT already specializes for constants (e.g. `string.Equals`). The literal flows in as a constant and the comparison is unrolled.
- **`List<T>.InsertRange` single-copy growth** (dotnet/runtime#107683)
  - How: when an insert forces growth, the elements below and above the insertion point are copied straight to their final slots in the new array, then the gap is filled. The old path copied everything and then shifted again.
- **`ConcurrentDictionary.Clear` keeps initial capacity** (dotnet/runtime#108065)
  - How: `Clear` must allocate a fresh bucket array. That array now uses the user's constructor `capacity` instead of the default size, so refilling does not re-grow.
- **Index-returning `OrderedDictionary` APIs** (dotnet/runtime#109324)
  - How: `TryAdd(key, value, out int index)` and `TryGetValue(key, out value, out int index)`. Then use `SetAt(index, …)` / `GetAt(index)` to skip a second hash lookup.
- **`ImmutableCollectionsMarshal.AsMemory(ImmutableArray<T>.Builder)`** (dotnet/runtime#112177): exposes the builder's backing store as `Memory<T>`. Complements the existing `AsArray`.
- **Public `InlineArray2<T>` … `InlineArrayN<T>`** (dotnet/runtime#113403)
  - Why: collection expressions into spans and `params ReadOnlySpan<T>` make the C# compiler emit private `<>y__InlineArrayN<T>` types into each assembly. The .NET 9 shared framework had about 140 of them, all of size ≤ 8. The public types let a future compiler reuse them and shrink binaries.

## Key Concepts
- **Frozen collection**: `FrozenDictionary`/`FrozenSet`. It is expensive to build and picks a specialized implementation for the data shape, so it is optimized for long-lived, read-mostly use.
- **Alternate lookup**: a proxy (`GetAlternateLookup<TAlt>()`) that queries a `string`-keyed collection with e.g. `ReadOnlySpan<char>` and no string allocation.
- **GVM (generic virtual method)**: a virtual method with its own generic parameter. The runtime resolves it slowly at each call, and it is hard to devirtualize.
- **Dense keys**: integral key values that cluster in a small range, so an array indexed by value wastes few slots.
- **Hamming distance**: the number of differing bit positions. It is the standard distance metric for binary embeddings.
- **`InlineArray`**: a struct with one field replicated N times contiguously. It converts to `Span<T>` and backs stack buffers emitted by the compiler.
- **`CollectionsMarshal` / `ImmutableCollectionsMarshal`**: unsafe-ish accessors to a collection's internal storage. Mutating that storage bypasses the collection's invariants and version checks.

## Mental Models
- Use `FrozenDictionary<TEnum, TValue>` for enum → metadata maps (status codes, error descriptions). In .NET 10 it is essentially an array lookup (0.87 ns).
- Think of `GetAlternateLookup` as "get once, use many". Cache the returned struct in a field or local outside the loop.
- Use `CollectionsMarshal.AsBytes` whenever you would `CopyTo` a `BitArray` into a buffer to do bulk bit math.
- Use the `out int index` overloads whenever an `OrderedDictionary` operation is "look up, then modify the same entry".

## Anti-patterns
- **`switch` statements or `Dictionary` for dense enum/byte → value maps**: a `FrozenDictionary` built once is now about as fast as a hand-written array and stays readable.
- **Per-bit `BitArray` indexer loops for bulk operations**: about 20× slower than `HammingBitDistance(AsBytes(a), AsBytes(b))`.
- **`BitArray.CopyTo(rentedArray)` just to read bits**: an extra copy plus a rent/return. Use the span view.
- **`TryGetValue` then `d[key] = …` on `OrderedDictionary`**: two hash lookups. Use `TryGetValue(..., out index)` + `SetAt`.
- **Recreating a `ConcurrentDictionary` instead of calling `Clear()` to "keep capacity"**: no longer needed. `Clear` now honors the original capacity.
- **Hand-written `[InlineArray(N)]` structs for small fixed buffers**: prefer the public `InlineArrayN<T>` types where they fit.

## Code Examples
```csharp
private static readonly FrozenDictionary<HttpStatusCode, string> s_statusDescriptions =
    Enum.GetValues<HttpStatusCode>().Distinct()
        .ToFrozenDictionary(status => status, status => status.ToString());

public string Get(HttpStatusCode status) => s_statusDescriptions[status]; // 2.0660 ns -> 0.8735 ns
```
- **What it demonstrates**: a dense, int-backed enum key automatically hits the array-indexed frozen specialization in .NET 10.

```csharp
public long HammingDistanceTensorPrimitives() =>
    TensorPrimitives.HammingBitDistance(
        CollectionsMarshal.AsBytes(_bits1),
        CollectionsMarshal.AsBytes(_bits2));
```
- **What it demonstrates**: a zero-copy `BitArray` → `Span<byte>` that plugs into vectorized `TensorPrimitives` routines.

```csharp
if (d.TryGetValue(key, out int existing, out int index))
{
    d.SetAt(index, updateFunc(key, existing));
}
else
{
    d.Add(key, addFunc(key));
}
```
- **What it demonstrates**: `OrderedDictionary` AddOrUpdate with a single hash lookup on the update path.

## Reference Tables
| Benchmark | .NET 9 | .NET 10 | Ratio | Alloc 9 → 10 |
| --- | --- | --- | --- | --- |
| `FrozenDictionary<HttpStatusCode,string>` get | 2.0660 ns | 0.8735 ns | 0.42 | — |
| `FrozenDictionary<string,int>` alternate lookup ×12 | 133.46 ns | 81.39 ns | 0.61 | — |
| `new BitArray(byte[512])` | 160.10 ns | 83.07 ns | 0.52 | — |
| `List<int>.InsertRange(0, 4 items)` into full list | 48.65 ns | 30.07 ns | 0.62 | — |
| `ConcurrentDictionary` Clear + 1024 `TryAdd` (cap 1024) | 51.95 µs | 30.32 µs | 0.58 | 134.36 KB → 48.73 KB |
| `Dictionary<string,int>` 5 constant-key lookups | 33.81 ns | 14.02 ns | 0.41 | — |

Same-runtime (.NET 10) comparisons:

| Method | Mean | Ratio |
| --- | --- | --- |
| Hamming distance, `BitArray` indexer loop (1024 bits) | 1,256.72 ns | 1.00 |
| `TensorPrimitives.HammingBitDistance(AsBytes, AsBytes)` | 63.29 ns | 0.05 |
| `OrderedDictionary` AddOrUpdate, keyed update | 6.961 ns | 1.00 |
| `OrderedDictionary` AddOrUpdate, `out index` + `SetAt` | 4.201 ns | 0.60 |

## Worked Example
**Frozen alternate lookup: why .NET 9 lost most of the benefit.**
```csharp
private static readonly FrozenDictionary<string, int> s_d = /* 12 entries */ .ToFrozenDictionary();

public int Get()
{
    var alternate = s_d.GetAlternateLookup<ReadOnlySpan<char>>();
    return alternate["one"] + alternate["two"] + /* ... */ alternate["twelve"];
}
```
- .NET 9: every `alternate[...]` went through a generic virtual method parameterized on `ReadOnlySpan<char>`, overridden per frozen specialization. Each of the 12 lookups paid GVM resolution: 133.46 ns.
- .NET 10: `GetAlternateLookup` makes one GVM call, which returns a lookup delegate cached inside the lookup struct. The 12 indexer calls are plain delegate invocations: 81.39 ns (0.61×).
- Action: nothing to change. Still, hoist `GetAlternateLookup` out of per-item loops, because the remaining GVM cost sits there.

## Key Takeaways
1. Retarget to .NET 10 for free wins: dense-enum `FrozenDictionary` (2.4×), constant-key `Dictionary<string,…>` lookups (2.4×), frozen alternate lookups (1.6×), `InsertRange` and `ConcurrentDictionary.Clear` reuse.
2. Use `FrozenDictionary` for static enum/small-integer → value maps. Dense keys now compile down to array indexing.
3. Call `GetAlternateLookup` once and reuse it. Per-call construction still pays the GVM cost.
4. Use `CollectionsMarshal.AsBytes(BitArray)` + `TensorPrimitives` for bulk bit operations (≈20× faster than indexer loops).
5. On `OrderedDictionary`, use the `out int index` overloads with `GetAt`/`SetAt` to avoid a second lookup.
6. Construct `ConcurrentDictionary` with a realistic `capacity`. In .NET 10 that sizing survives `Clear()`.

## Connects To
- **Ch 5 (Inlining / constant folding)**: the `Dictionary` constant-string win depends on `TryGetValue` inlining so the literal reaches the JIT's constant-aware `string.Equals`.
- **Ch 8 (Numerics)**: `TensorPrimitives.HammingBitDistance` and the wider `TensorPrimitives` surface.
- **Ch 9 (Enumeration/LINQ)**: the iteration side of the same collections, including `ConcurrentDictionary`'s enumerator rewrite.
- **Ch 12 (SearchValues/MemoryExtensions)**: span-keyed lookups pair with alternate-lookup APIs.
- **Ch 2 (Deabstraction)**: why GVMs resist devirtualization while `static readonly` frozen fields devirtualize well.
- **`CollectionsMarshal`**: https://learn.microsoft.com/dotnet/api/system.runtime.interopservices.collectionsmarshal

## Key PRs
- `dotnet/runtime#111886`, `dotnet/runtime#112298`: `FrozenDictionary` specializations for small integral and enum keys, array-backed when dense.
- `dotnet/runtime#108732`: alternate lookup via a cached delegate instead of a GVM per lookup.
- `dotnet/runtime#116308`: `CollectionsMarshal.AsBytes(BitArray)`, `byte[]` backing, vectorized `byte[]` ctor.
- `dotnet/runtime#107683`: `List<T>.InsertRange` growth without double copy.
- `dotnet/runtime#108065`: `ConcurrentDictionary.Clear` reuses the initial capacity.
- `dotnet/runtime#117427`: `Dictionary<string,…>` constant-key lookup folding.
- `dotnet/runtime#109324`: `OrderedDictionary` `TryAdd`/`TryGetValue` with `out int index`.
- `dotnet/runtime#112177`: `ImmutableCollectionsMarshal.AsMemory` for `ImmutableArray<T>.Builder`.
- `dotnet/runtime#113403`: public `InlineArray2<T>`… types to deduplicate compiler-emitted inline arrays.
