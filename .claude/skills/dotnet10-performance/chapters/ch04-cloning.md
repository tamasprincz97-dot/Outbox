# Chapter 4: JIT: Loop Cloning
<!-- source: performance-improvements-in-net-10.md lines 1263-1767 -->

## Core Idea
When the JIT cannot prove every access safe, it duplicates the code into a fast path (no bounds checks / devirtualized / stack-allocated) and a slow fallback, selected by one upfront check; .NET 10 extends cloning to straight-line write sequences, span loops, `try/finally` regions, and PGO type-test paths, which together let `foreach` over an `IEnumerable<T>` that is really a `T[]` run allocation-free.

## Frameworks Introduced
- **Cloning**: emit two copies of a region; one specialized for the common case (e.g. `Length >= needed`) with checks removed, one fully checked; a single guard picks the path.
  - Why the JIT cannot just coalesce checks: optimizations must not change observable behaviour; on a 4-element array the original code writes 4 elements then throws. Cloning preserves that because the slow path is the original code.
- **Cloning of write sequences** (`#112595`): consecutive constant-index stores `arr[0]=...; ... arr[7]=...;` get a `Length > 7` fast path with no checks, and stores get merged (eight 4-byte writes become four 8-byte writes).
- **Loop cloning for spans** (`#113575`): `for (i = 0; i < count; i++) span[i] = ...` with unrelated `count` now gets the same cloned check-free loop arrays always had.
- **Cloning `try/finally` regions** (`#110020`, `#108604`, `#110483`): the JIT no longer bails on regions containing `try/finally`, which matters because `foreach` over an enumerable emits a hidden `try/finally` to call `Dispose`.
- **Conditional escape analysis** (`#111473`, `#116978`, `#116992`, `#117222`, `#117295`): escape analysis decides an object escapes *only when the GDV type test fails*; on the guarded fast path it is stack allocated.
  - When it applies: `foreach` over `IEnumerable<T>` where PGO sees one dominant concrete type (e.g. `int[]`).
  - How: PGO, then GDV clone for `int[]`, then devirtualize + inline `GetEnumerator`/`MoveNext`/`Current`, then enumerator does not escape on that path, so it is stack allocated.
  - Impact: flagged a large number of benchmark improvements across dotnet/runtime's perf lab.
- **Return-type retyping** (`#111948`): if a `static readonly IEnumerable<T>` field is provably always a `T[]`, the JIT retypes it and stack-allocates the enumerator without needing PGO.
- **Cloning size heuristic** (`#108771`): decides whether a cloneable loop *should* be cloned; larger loops are less likely to be cloned, to cap code growth.

## Key Concepts
- **Fast path / slow path**: specialized copy vs original fully checked copy.
- **Cloning guard**: the single upfront test (`cmp [arr+8],count / jl slow`) selecting the path.
- **Observable behaviour**: partial writes before an exception; the JIT must preserve them, which rules out naive check coalescing.
- **Store coalescing**: merging adjacent constant stores into wider writes on the fast path.
- **GDV clone**: PGO-driven type-test split, a form of cloning.
- **Conditional escape**: object escapes only on the fallback path; stack allocated on the fast path.
- **Hidden `try/finally` in `foreach`**: compiler-emitted `Dispose` call on the enumerator; previously a cloning blocker.
- **Code-size tradeoff**: cloned methods grow (114 B to 179 B for the write sequence) in exchange for fewer branches on the hot path.

## Mental Models
- Think of cloning as "the JIT writes the `if (arr.Length >= N) {fast} else {original}` for you": never write it by hand.
- Use spans freely in loops on .NET 10; they get the same loop cloning arrays always had.
- Think of PGO + GDV + inlining + escape analysis as a chain: break any link (opaque type, huge loop, non-inlinable call) and allocation comes back.
- Expect larger code size in `[DisassemblyDiagnoser]` with faster `Mean`; that is cloning working, not a regression.

## Anti-patterns
- **Manually duplicating code under an `if (arr.Length >= N)` guard**: the JIT clones it for you on .NET 10 (and the source explicitly says you should not need to).
- **Reordering stores (`arr[7]` first) to coalesce checks**: changes observable behaviour on short arrays; unnecessary now.
- **Converting span loops back to arrays for perf**: .NET 9-era workaround; .NET 10 clones span loops.
- **Exposing `IEnumerable<T>` parameters then hand-special-casing `if (values is int[] arr)` just to avoid the enumerator allocation**: PGO + conditional escape analysis does it on .NET 10 when one type dominates (still valid on Native AOT / no-PGO, or for polymorphic call sites).
- **Huge loop bodies on hot paths**: the size heuristic may refuse to clone them; extract the cold parts.

## Code Examples
```csharp
private int[] _values = Enumerable.Range(1, 100).ToArray();

[Benchmark]
public int Sum() => Sum(_values);

[MethodImpl(MethodImplOptions.NoInlining)]
private static int Sum(IEnumerable<int> values)
{
    int sum = 0;
    foreach (int value in values)
    {
        sum += value;
    }
    return sum;
}
```
- **What it demonstrates**: PGO sees `int[]`, GDV clones a fast path, enumerator is devirtualized, inlined, and stack allocated there: 109.86 ns / 32 B to 35.45 ns / 0 B.

```csharp
private int[] _arr = new int[16];
private int _count = 8;

[Benchmark]
public void WithSpan()
{
    Span<int> span = _arr;
    int count = _count;

    for (int i = 0; i < count; i++)
    {
        span[i] = i;
    }
}
```
- **What it demonstrates**: span loop cloning; .NET 10 adds `cmp count,len / jg slow` upfront and a check-free inner loop, matching the array version.

```csharp
private static readonly IEnumerable<int> s_values = new int[] { 1, 2, 3, 4, 5 };

[Benchmark]
public int Sum()
{
    int sum = 0;
    foreach (int value in s_values)
    {
        sum += value;
    }
    return sum;
}
```
- **What it demonstrates**: no PGO needed; JIT retypes the field as `int[]` and stack-allocates the enumerator (16.341 ns to 2.059 ns, 32 B to 0 B).

## Reference Tables
| Benchmark | .NET 9 | .NET 10 | Ratio | Alloc 9 | Alloc 10 | Enabler |
| --- | --- | --- | --- | --- | --- | --- |
| `foreach` over `IEnumerable<int>` param (actually `int[100]`) | 109.86 ns | 35.45 ns | 0.32 | 32 B | – | GDV clone + conditional escape analysis |
| `foreach` over `static readonly IEnumerable<int>` (`int[5]`) | 16.341 ns | 2.059 ns | 0.13 | 32 B | – | return-type retyping |

Code shape vs cloning:

| Code shape | .NET 9 | .NET 10 |
| --- | --- | --- |
| `for (i < count) arr[i] = ...` (array, unrelated `count`) | cloned, fast path check-free | same |
| `for (i < count) span[i] = ...` (span) | not cloned, check every iteration | **cloned** |
| `arr[0]=..; ... arr[7]=..;` (instance-field array) | 8 checks | **cloned**: 1 guard, merged 8-byte stores |
| Region containing `try/finally` (e.g. `foreach` over enumerable) | cloning bails | **cloneable** |
| `foreach` over `IEnumerable<T>`, PGO sees one type | GDV, enumerator heap allocated | **GDV + stack-allocated enumerator** |
| `static readonly IEnumerable<T>` that is always `T[]` | interface enumerator allocated | **retyped, stack-allocated** |
| Very large loop | may clone | **heuristic may skip** |

## Worked Example
Eight stores into an instance-field `int[]`:
- **.NET 9**: JIT cannot know `_arr.Length`, and must not coalesce checks (a length-4 array must still receive 4 writes before throwing). Result: 8 x (`cmp ecx,N` / `jbe RNGCHKFAIL` / `mov dword ptr`), 114 B.
- **Manual workaround (don't)**: wrap in `if (arr.Length >= 8) { same 8 stores } else { same 8 stores }`. The JIT knows the length in the `if` branch, removes all checks, and merges stores into four `mov [rax+10..28], imm64`; the `else` keeps the original. 177 B.
- **.NET 10** (`#112595`): JIT does exactly this transformation itself on the original code: `cmp edx,7 / jle slow` guard, four 8-byte stores on the fast path, original checked sequence on the slow path. 179 B, one branch on the hot path.

## Key Takeaways
1. Delete hand-written clone-style `if (len >= N) {...} else {...}` duplication; .NET 10 generates it.
2. Use `Span<T>` in indexed loops without fear of losing loop cloning.
3. Keep dynamic PGO enabled; `foreach` over `IEnumerable<T>` backed by arrays becomes allocation-free on monomorphic sites.
4. Keep hot loop bodies compact; the cloning heuristic skips large loops.
5. Accept larger code size in disassembly when `Mean` drops; cloning trades bytes for fewer runtime branches.
6. On Native AOT or megamorphic call sites, keep explicit `is T[]` / span fast paths where measured.

## Connects To
- **Ch 2**: escape analysis, GDV, and array devirtualization that cloning builds on.
- **Ch 3**: static bounds-check elimination; cloning covers what cannot be proven statically.
- **Ch 5**: inlining feeds the devirtualize-inline-stack-allocate chain.
- **Ch 6**: code layout and size impact of cloned regions.
- **Ch 7**: Native AOT, where dynamic PGO (and thus GDV cloning) is unavailable.
- **Ch 9**: collection enumeration and LINQ gain from enumerator stack allocation.
- **Dynamic PGO**: https://devblogs.microsoft.com/dotnet/performance-improvements-in-net-8/#tiering-and-dynamic-pgo

## Key PRs
- `dotnet/runtime#112595` — clone straight-line write sequences.
- `dotnet/runtime#113575` — loop cloning for spans.
- `dotnet/runtime#110020`, `#108604`, `#110483` — clone regions containing `try/finally`.
- `dotnet/runtime#111473`, `#116978`, `#116992`, `#117222`, `#117295` — conditional escape analysis on GDV paths.
- `dotnet/runtime#111948` — retype `IEnumerable<T>` to `T[]`, stack-allocate enumerator without PGO.
- `dotnet/runtime#108771` — size heuristic for whether to clone a loop.
