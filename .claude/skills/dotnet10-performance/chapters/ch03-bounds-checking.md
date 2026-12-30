# Chapter 3: JIT: Bounds Checking
<!-- source: performance-improvements-in-net-10.md lines 417-1262 -->

## Core Idea
.NET 10's JIT proves many more array/string/span accesses safe from facts already in your code (value ranges of math ops, earlier length checks, `switch` cases, prior accesses, order-independent conditions), so plain safe indexing now compiles to the same code that previously required `Unsafe`/`MemoryMarshal` tricks.

## Frameworks Introduced
- **Bounds check elimination (BCE)**: the JIT omits the `cmp len / jae RNGCHKFAIL` pair when it can prove by construction the index is in `[0, Length)`.
  - Baseline that already worked: `static readonly` array with constant index (length known at JIT time, array at fixed address on non-compacting heap), canonical `for (i = 0; i < a.Length; i++)`.
  - Limits: a mutable instance field (`_array[2]`) still needs a check; the field could be swapped for a shorter array.
- **Range from bit math** (`#109900`): result of `(uint expr) >> 27` is known in `[0, 31]`, so indexing a 32-element span is check-free.
  - When it applies: De Bruijn / lookup-table tricks indexed by shifted hashes.
- **Range from `Log2`** (`#113790`): JIT knows the max value `Log2` can return (63 for `ulong`); if that max is in bounds, every result is.
  - When it applies: `table[(int)ulong.Log2(v)]` with a 64-entry table (e.g. `FormattingHelpers.CountDigits`).
- **First-access implies last-access** (`#116105`): after `a[0]` succeeds, `Length >= 1`, so `a[^1]` is in bounds.
- **Length comparison carries into indexing** (`#115980`): `s.Length < t.Length && t[s.Length] == '.'` drops the check (`string.Length` is immutable).
- **Order-independent assertion merging** (`#113233`): `pos <= span.Length - 42 && pos > 0 && span[pos - 1]` elides the check regardless of condition order.
- **Non-negativity preserved across loops** (`#113862`): in a manually unrolled loop plus remainder loop, the JIT keeps `i >= 0` into the tail loop.
- **Assertions to numeric ranges** (`#112824`): earlier checks become concrete ranges used to fold later relational tests, e.g. after `src[5] = ...`, `src.Slice(4)`'s internal length check is gone.
- **Assertions from `switch` targets** (`#113998`): in `case 3:` of `switch (span.Length)`, the body knows `Length == 3`; all in-range indexes are check-free.

## Key Concepts
- **Bounds check**: `cmp` of index vs length + `jae/jbe` to the throw path.
- **`CORINFO_HELP_RNGCHKFAIL` + `int 3`**: tail of a method with at least one surviving bounds check; throws `IndexOutOfRangeException`.
- **Assertion**: a fact the JIT has established (e.g. `i >= 0`, `len > 5`) and uses to optimize.
- **Assertion propagation**: flowing facts from conditions/accesses to later code.
- **Range check folding**: removing a comparison whose outcome is implied by known ranges.
- **Leaf method**: method with no calls; removing the last throw-helper `call` drops prologue/epilogue `push`/`pop`.
- **Frozen/non-compacting heap**: where `static readonly` arrays live at fixed addresses, enabling constant-address loads.
- **Unsigned compare trick**: a single `jae` covers both `i < 0` and `i >= len` because negative ints are huge as unsigned.

## Mental Models
- Think of BCE as "can the JIT prove it from code it can see?": put the guard (length check, `switch`, earlier access) in the same method, before the access.
- Use `switch (span.Length)` with literal indices in each case for small fixed-size inputs; on .NET 10 this is fully check-free.
- Write the simple safe indexer first, inspect the disassembly, and only reach for `Unsafe.Add`/`MemoryMarshal.GetReference` if `RNGCHKFAIL` remains on a measured hot path.
- Removing one check often removes more: no throw `call` means no stack frame, so code can shrink by close to half (`IsFollowedByPeriod`: 42 B to 26 B).

## Anti-patterns
- **`Unsafe`/`MemoryMarshal` for lookup tables indexed by `>> 27` or `Log2`**: no longer needed since .NET 10; the BCL itself reverted `Log2SoftwareFallback` (`#118560`) and `CountDigits` to plain span access.
- **Hoisting a redundant `(uint)i < (uint)span.Length` guard just to reorder conditions**: condition order no longer matters for merging assertions.
- **Indexing a mutable instance field array with constants and expecting no check**: copy to a local after an explicit length check, or use `static readonly` if the data is truly constant.
- **Manual unrolling assuming the tail loop is free**: it is on .NET 10 for arrays; verify on older runtimes.
- **Coalescing checks by reordering writes (`arr[7]` first) as a reflex**: the JIT now clones such write sequences itself (Ch 4), and reordering changes observable behaviour on short arrays.

## Code Examples
```csharp
[Benchmark]
[Arguments(12345)]
public nint CountDigits(ulong value)
{
    ReadOnlySpan<byte> log2ToPow10 =
    [
        1,  1,  1,  2,  2,  2,  3,  3,  3,  4,  4,  4,  4,  5,  5,  5,
        6,  6,  6,  7,  7,  7,  7,  8,  8,  8,  9,  9,  9,  10, 10, 10,
        10, 11, 11, 11, 12, 12, 12, 13, 13, 13, 13, 14, 14, 14, 15, 15,
        15, 16, 16, 16, 16, 17, 17, 17, 18, 18, 18, 19, 19, 19, 19, 20
    ];

    return log2ToPow10[(int)ulong.Log2(value)];
}
```
- **What it demonstrates**: 64-entry table, `Log2` max 63, so no check on .NET 10 (45 B to 29 B code). Same shape as the BCL's `CountDigits` used by every integer `ToString`/`TryFormat`.

```csharp
[MethodImpl(MethodImplOptions.NoInlining)]
public int Sum(ReadOnlySpan<int> span)
{
    switch (span.Length)
    {
        case 0: return 0;
        case 1: return span[0];
        case 2: return span[0] + span[1];
        case 3: return span[0] + span[1] + span[2];
        default: return -1;
    }
}
```
- **What it demonstrates**: `switch`-target assertions; six bounds checks on .NET 9, zero on .NET 10 (103 B to 70 B).

## Reference Tables
Code shape: is the bounds check eliminated?

| Code shape | .NET 9 | .NET 10 | PR |
| --- | --- | --- | --- |
| `_instanceArray[2]` (mutable field) | check | check (still needed) | – |
| `s_staticReadonlyArray[2]` (len 3) | no check | no check | earlier releases |
| `span32[(int)((v * K) >> 27)]` | check | **no check** | `#109900` |
| `table64[(int)ulong.Log2(v)]` | check | **no check** | `#113790` |
| `a[0] == a[^1]` | 2 checks | **1 check** (`lea/mov` also folds to `dec`) | `#116105` |
| `s.Length < t.Length && t[s.Length]` | check | **no check** | `#115980` |
| `pos > 0 && pos <= len - 42 && span[pos - 1]` | no check | no check | – |
| same, conditions swapped | check | **no check** | `#113233` |
| unrolled `for (i; i < len - 3; i += 4)` + tail `for (; i < len; i++)` | main loop free, tail checked | **both free** | `#113862` |
| `src[5] = x; return src.Slice(4);` | index check + Slice check | **index check only** | `#112824` |
| `switch (span.Length) { case N: span[0..N-1] }` | check per access | **no checks** | `#113998` |

Code size deltas (x64):

| Method | .NET 9 | .NET 10 |
| --- | --- | --- |
| `Log2SoftwareFallback2` | 74 B | 58 B |
| `CountDigits` | 45 B | 29 B |
| `StartAndEndAreSame` | 41 B | 34 B |
| `IsFollowedByPeriod` | 42 B | 26 B |
| reordered-condition `Test` | 55 B | 45 B |
| `SetAndSlice` | 48 B | 31 B |
| `switch` `Sum` | 103 B | 70 B |

## Worked Example
`IsFollowedByPeriod(string start, string text) => start.Length < text.Length && text[start.Length] == '.';`
- **.NET 9 asm idea**: `cmp eax,ecx / jge` (the user's check), then again `cmp eax,ecx / jae M00_L01` (bounds check), plus `call CORINFO_HELP_RNGCHKFAIL`. The `call` forces a frame: `push rbp / mov rbp,rsp ... pop rbp`. 42 B.
- **.NET 10** (`#115980`): JIT knows `start.Length < text.Length` and both lengths are immutable, so `text[start.Length]` is in range. Removing the `cmp/jae` removes the only branch to the throw block, which removes the only `call`, which makes the method a leaf with no prologue/epilogue. 26 B, nearly half.
- **Lesson**: write the natural guard-then-index code; the JIT now connects them.

## Key Takeaways
1. Use plain safe indexing on spans/arrays/strings first; check `[DisassemblyDiagnoser]` output for `CORINFO_HELP_RNGCHKFAIL` before reaching for `Unsafe`.
2. Remove `Unsafe`/`MemoryMarshal` workarounds around `>> 27` lookups and `Log2`-indexed tables when targeting .NET 10.
3. Put the length guard (if / `switch` / first access) in the same method as the index so the JIT sees the fact.
4. Prefer `switch (span.Length)` with constant indexes for small fixed-size dispatch.
5. Do not contort condition order for BCE; .NET 10 merges assertions order-independently.
6. Constant data indexed by constants: make it `static readonly` (or a `ReadOnlySpan<byte>` literal) to get check-free loads.

## Connects To
- **Ch 1**: `DisassemblyDiagnoser` and the `RNGCHKFAIL` tell.
- **Ch 4**: cloning removes checks the JIT cannot prove statically (loops over spans, write sequences).
- **Ch 5**: inlining/constant folding feed the same range facts.
- **Ch 6**: code layout; smaller methods from removed throw paths.
- **Ch 12**: `SearchValues`/`MemoryExtensions` internals now use simpler safe code.
- **`BitOperations.Log2`**: https://learn.microsoft.com/dotnet/api/system.numerics.bitoperations.log2

## Key PRs
- `dotnet/runtime#109900` — range from shifted values (De Bruijn `Log2` fallback).
- `dotnet/runtime#118560` — BCL `Log2SoftwareFallback` rewritten without unsafe code.
- `dotnet/runtime#113790` — `Log2` max-value range for BCE.
- `dotnet/runtime#116105` — `a[0]` success implies `a[^1]` in bounds.
- `dotnet/runtime#115980` — length comparison implies index in range.
- `dotnet/runtime#113233` — order-independent assertion merging.
- `dotnet/runtime#113862` — keep non-negativity across unrolled/tail loops.
- `dotnet/runtime#112824` — assertions to numeric ranges; folds `Slice` checks.
- `dotnet/runtime#113998` — assertions from `switch` case targets.
