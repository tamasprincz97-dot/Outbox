# Chapter 2: JIT: Deabstraction
<!-- source: performance-improvements-in-net-10.md lines 84-416 -->

## Core Idea
.NET 10 shrinks the "abstraction penalty": escape analysis now stack-allocates non-escaping delegates, arrays, and span-backed arrays, and the JIT can finally devirtualize `T[]`'s interface implementations and GDV in shared generics, so idiomatic C# (lambdas, `IList<T>`, `foreach`, `EqualityComparer<T>.Default`) runs close to hand-tuned code.

## Frameworks Introduced
- **Object stack allocation via escape analysis**: if the JIT proves an object is unreachable after the method returns (not stored in a field, not returned, not passed to an unknown callee), it allocates it on the stack instead of the GC heap.
  - When it applies: allocation whose consumers are all inlined into the allocating method.
  - How: pointer-bump on the stack frame, freed at method exit, never tracked by GC. .NET 9 had a limited version; .NET 10 extends it.
  - Limits: everything that touches the object must be inlined; a `NoInlining` or opaque callee makes it escape.
- **Delegate escape analysis** (`#115172`): the JIT knows `Delegate.Invoke` does not stash `this`, so a non-escaping delegate is stack allocated.
  - When it applies: lambda created and invoked locally (or via an inlined helper).
  - Limits: the closure "display class" object is still heap allocated in .NET 10.
- **Array stack allocation** (`#104906`, `#112250`): small non-escaping arrays (explicit `new T[]`, `params`, collection expressions) go on the stack.
  - When it applies: you are forced to build an array for an API that takes `T[]`, and that API inlines.
- **Struct-field escape analysis / span tracking** (`#113977`, `#116124`, plus `#113093`): escape analysis reasons through struct fields, including `Span<T>`'s `ref T` + length, and knows span ops like `Memmove` (used by `CopyTo`) do not escape.
  - When it applies: `someArrayReturningApi().AsSpan(...).CopyTo(dest)` patterns, e.g. `BitConverter.GetBytes(x).AsSpan(0, 3)`.
- **Array interface devirtualization** (`#108153`, `#109209`, `#109237`, `#116771`): calls through `IList<T>`/`IEnumerable<T>` etc. on an actual `T[]` can now be devirtualized.
  - When it applies: wrappers over arrays (`ReadOnlyCollection<T>` over `T[]`), LINQ `IList<T>` fast paths over arrays.
- **Guarded Devirtualization (GDV) in shared generics** (`#116453`, `#109256`): dynamic PGO type-profiles a virtual/interface call site and emits a type-checked fast path; .NET 10 extends this to calls inside shared generic code.
  - When it applies: `EqualityComparer<T>.Default.Equals` in a non-inlined generic method instantiated over reference types.
- **Late re-inlining pass** (`#110827`): after later devirtualization phases expose new direct calls, the JIT runs another (cheap) inlining pass instead of missing them.

## Key Concepts
- **Abstraction penalty**: extra allocations/indirections from interfaces, iterators, delegates, closures.
- **Escape**: object reachable after method return, or handed to code the JIT cannot track.
- **Display class**: compiler-generated closure type holding captured locals (`<>c__DisplayClass0_0`).
- **Devirtualization**: replacing an interface/virtual call with a direct (inlinable) call when the target type is known.
- **GDV**: PGO-guided devirtualization behind a runtime type check, with a fallback virtual call.
- **Dynamic PGO**: tier-0 instrumentation feeding profile data into tier-1 codegen (on by default since .NET 8).
- **Shared generic context**: one code body shared across reference-type instantiations; historically blocked GDV.
- **Phase ordering**: JIT optimizations run in phases; a later phase can expose work for an earlier phase that already ran.

## Mental Models
- Think of escape analysis as "if it all inlines, it might not allocate": keep helpers small and inlinable on hot paths and the JIT can delete the heap object.
- Use a `ReadOnlySpan<T>` overload when you own the API (zero allocation by construction); rely on .NET 10 stack allocation only when you are forced to pass `T[]`.
- On .NET 10, indexing an `IList<T>` that wraps a `T[]` is the fast path again; on .NET 9 the enumerator was faster.
- Treat `MemoryDiagnoser`'s `Allocated` column dropping to `-` as the signal that escape analysis kicked in.

## Anti-patterns
- **Rewriting lambdas into static methods + state structs purely to kill the delegate allocation**: .NET 10 stack-allocates the delegate when it does not escape (closure object still allocates, though).
- **Assuming `foreach` beats indexing on `IList<T>` wrappers**: that was a .NET 9 artifact of array interface calls not devirtualizing; on .NET 10 the `for` loop wins (624.6 ns vs 775.5 ns).
- **Hand-converting tiny temporary arrays to `stackalloc` everywhere**: if the consumer inlines, .NET 10 already stack-allocates; measure first.
- **Marking hot helpers `[MethodImpl(NoInlining)]` without reason**: blocks inlining, which is the prerequisite for escape analysis and devirtualization.
- **Expecting the closure (display class) to vanish**: it does not yet; captured-variable lambdas still cost one heap object.

## Code Examples
```csharp
[Benchmark]
[Arguments(42)]
public int Sum(int y)
{
    Func<int, int> addY = x => x + y;
    return DoubleResult(addY, y);
}

private int DoubleResult(Func<int, int> func, int arg)
{
    int result = func(arg);
    return result + result;
}
```
- **What it demonstrates**: `DoubleResult` inlines, the delegate does not escape, .NET 10 stack-allocates it: 88 B to 24 B (only the display class remains), 19.5 ns to 6.7 ns, code 118 B to 32 B.

```csharp
[Benchmark]
public void Test()
{
    Process(new string[] { "a", "b", "c" });

    static void Process(string[] inputs)
    {
        foreach (string input in inputs)
        {
            Use(input);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Use(string input) { }
    }
}
```
- **What it demonstrates**: `Process` inlines, the array never leaves the frame, so it is stack allocated (48 B to 0 B). `Use` is non-inlined but receives elements, not the array.

```csharp
private ReadOnlyCollection<int> _list = new(Enumerable.Range(1, 1000).ToArray());

[Benchmark]
public int SkipTakeSum() => _list.Skip(100).Take(800).Sum();
```
- **What it demonstrates**: LINQ's `IList<T>` fast path over a `T[]`-backed wrapper was a deoptimization on .NET 9; array interface devirtualization halves it on .NET 10.

## Reference Tables
| Benchmark | .NET 9 | .NET 10 | Ratio | Alloc 9 | Alloc 10 | Enabler |
| --- | --- | --- | --- | --- | --- | --- |
| Lambda `Sum` (delegate) | 19.530 ns | 6.685 ns | 0.34 | 88 B | 24 B | delegate escape analysis |
| `Process(new string[]{...})` | 11.580 ns | 3.960 ns | 0.34 | 48 B | – | array stack alloc |
| `BitConverter.GetBytes(v).AsSpan(0,3).CopyTo` | 9.7717 ns | 0.8718 ns | 0.09 | 32 B | – | struct/span escape analysis |
| `ReadOnlyCollection<int>` `foreach` | 968.5 ns | 775.5 ns | 0.80 | | | array interface devirt |
| `ReadOnlyCollection<int>` `for` indexer | 1,960.5 ns | 624.6 ns | 0.32 | | | array interface devirt |
| LINQ `Skip(100).Take(800).Sum()` on ROC | 3.525 us | 1.773 us | 0.50 | | | array interface devirt |
| `EqualityComparer<T>.Default.Equals` in shared generic | 2.816 ns | 1.511 ns | 0.54 | | | GDV in shared generics |

Code shape vs .NET 10 deabstraction:

| Code shape | .NET 10 result |
| --- | --- |
| Lambda passed to inlined helper | delegate stack allocated; closure still heap |
| Small array literal / `params` / collection expr passed to inlinable `T[]` method | array stack allocated |
| `api().AsSpan(..).CopyTo(dest)` with inlinable `api` | backing array stack allocated |
| Object passed to `NoInlining` / unknown callee | escapes, heap allocated |
| `IList<T>` indexer / `GetEnumerator` on actual `T[]` | devirtualized |
| Virtual call in shared generic code, monomorphic at runtime | GDV fast path |

## Worked Example
`ReadOnlyCollection<int>` wrapping `int[1000]`, `foreach` vs `for`:
- **.NET 9**: `_list[i]` goes through `IList<int>.this[int]` on `int[]`, an array interface impl the JIT cannot devirtualize, so 1,000 interface calls: 1,932.7 ns. `foreach` makes one non-devirtualized `GetEnumerator` call; the returned enumerator is a normal type whose `MoveNext`/`Current` devirtualize fine: 949.5 ns. Counter-intuitive: enumerator wins. (Swapping `ToArray` for `ToList` restores expectations: 1,542.0 vs 894.1 ns.)
- **.NET 10**: array interface methods devirtualize; indexer loop drops to 624.6 ns (0.32x), enumerator to 775.5 ns (0.80x). `for` is fastest again.
- **Knock-on**: every library that prefers `IList<T>` indexing (LINQ included) silently speeds up for array-backed collections.

## Key Takeaways
1. Keep hot helpers small and inlinable; inlining is the gate for both escape analysis and devirtualization.
2. Prefer `ReadOnlySpan<T>` / `params ReadOnlySpan<T>` overloads in APIs you own; .NET 10 array stack allocation is a fallback, not a design.
3. Stop hand-replacing local lambdas solely to avoid the delegate allocation; do still avoid captures on very hot paths (closure object remains).
4. On .NET 10, index `IList<T>` wrappers over arrays with `for`; do not keep .NET 9-era "`foreach` is faster" workarounds.
5. Leave dynamic PGO on (default); GDV now covers shared generic code like `EqualityComparer<T>.Default`.
6. Verify with `[MemoryDiagnoser]`: `Allocated` going to `-` confirms stack allocation.

## Connects To
- **Ch 1**: benchmark harness and diagnosers used here.
- **Ch 4**: conditional escape analysis plus GDV cloning stack-allocates enumerators for `foreach` over `IEnumerable<T>`.
- **Ch 5**: inlining and constant folding, the prerequisite for most deabstraction.
- **Ch 7**: Native AOT, where PGO-based GDV is not available.
- **Ch 9**: collections/LINQ benefit transitively from array interface devirtualization.
- **Dynamic PGO**: https://devblogs.microsoft.com/dotnet/performance-improvements-in-net-8/#tiering-and-dynamic-pgo

## Key PRs
- `dotnet/runtime#115172` — delegate escape analysis; `Invoke` does not capture `this`.
- `dotnet/runtime#104906`, `#112250` — stack allocation of non-escaping arrays.
- `dotnet/runtime#113977`, `#116124` — escape analysis through struct fields (incl. `Span<T>`).
- `dotnet/runtime#113093` — span ops like `Memmove` marked non-escaping.
- `dotnet/runtime#108153`, `#109209`, `#109237`, `#116771` — devirtualize `T[]` interface implementations.
- `dotnet/runtime#116453`, `#109256` — GDV in shared generic contexts.
- `dotnet/runtime#110827` — extra inlining pass after late devirtualization.
