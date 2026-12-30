# Chapter 4: JIT: Bounds Checks
<!-- source: performance-improvements-in-net-11.md lines 844-1786 -->

## Core Idea
.NET 11's range analysis proves many more index shapes in-bounds (list patterns, `!=` narrowing, OR-built indices, `(uint)i < len` guards, tail slices, sliced vector loops, `!=` loops, lookahead), so idiomatic bounds-checked C# now matches hand-written `Unsafe`/pointer code. The payoff: delete unsafe code written only to dodge bounds checks, and re-measure.

## Frameworks Introduced
- **`!= constant` range tightening** (#121273): on the true edge of `x != C`, if `C` sits on the edge of `x`'s tracked range, the bound shrinks (`[0,5]` with `x != 5` gives `[0,4]`).
  - When it applies: C# list patterns (`[] or [':'] or [':', not ':', ..]`) lower to `len == 0`, `len == 1` chains. The false edges narrow `Length` to `[2, MaxLength]`, so `name[0]` and `name[1]` lose their checks.
  - Limits: only when the excluded constant is at the lower or upper edge of the current range.
- **Same-block assertion accumulation** (#121527): the range-check pass walks the current block's trees in order and keeps assertions as it goes. Before, it saw only facts from dominating predecessor blocks.
  - When it applies: `arr[i] = 0; i++; if (i < arr.Length) arr[i] = 0;`. The first access proves `i >= 0`.
- **Bitwise OR range combining** (#122263, #129101): the JIT already bounded `&` and shifts. Now it combines the bounds of both `|` operands, and #129101 adds unsigned division.
  - When it applies: decoder tables, e.g. `table[((b & 0x03) << 4) | ((b & 0xF0) >> 4)]`. The index is in `[0..63]`, so a 64+ entry table needs no check.
- **`(uint)i < (uint)span.Length` lower bound** (#125056): the true arm now also records `i >= 0`. So `span[i - 1]` under `i != 0` is proven safe.
- **Range-proven `checked` arithmetic and narrowing** (#124147, #124184): if the operand ranges prove no overflow, `checked` add/sub/mul is emitted as plain instructions. A `checked((byte)v)` under `v <= 100` emits no overflow branch.
  - When it applies: lengths, counts, guarded indices. It also applies project-wide under `<CheckForOverflowUnderflow>true</CheckForOverflowUnderflow>`.
- **Bit-count result ranges** (#128620): `LeadingZeroCount`, `TrailingZeroCount` and `PopCount` results are known to be small, e.g. `LeadingZeroCount(uint)` is in `[0,32]`. So `table[BitOperations.LeadingZeroCount(v)]` into a 33-entry table needs no check.
- **Range-check cloning in return blocks** (#124705): `optRangeCheckCloning` groups a block's checks and emits one guard for the largest range. It builds a fast clone with no checks and a slow clone with checks. The last statement of a terminator (return/jump) block is now eligible.
- **Constant-index check coalescing** (#127439): in one basic block, the first check is strengthened to the largest constant index and the rest are removed. This needs no cloning.
  - Limits: side effects between the accesses force the JIT to keep their order.
- **Tail-slice identity `x - (x + a) == -a`** (#127488): `len - (len - 4)` folds to `4`. Range analysis also proves that `Slice(len - 4)` under `len >= 4` is in range. Both explicit library checks (Slice and `ReadInt32BigEndian`) disappear.
- **Progressive slice tracking** (#122040, #127117): the JIT keeps the length relationship across `data = data.Slice(N)` in loops. A loop condition `data.Length >= N` then covers `Vector128.Create(data)`.
- **Loop cloning with `!=`** (#129268, #129303): loops using `i != bound` can now be cloned into a fast loop with no checks and a slow fallback with checks.
  - Limits: stride must be exactly +1 or -1 (`i++` qualifies, `i += 2` does not). #129303 still tightens `i`'s range when the whole loop cannot be cloned.
- **Lookahead guards** (#124242, #125235): the guard `(uint)(i + 2) < (uint)span.Length` removes the checks on `span[i + 1]` and `span[i + 2]`.
- **Smaller wins**:
  - #121640: an index checked once on the same array is not rechecked.
  - #121683: an array's length is traced through earlier calculations, including index-from-end.
  - #124387, #130326: a span's length is known to be non-negative.
  - #124571: `arr[^4]` proves `Length >= 4`, which `arr[^3]` reuses.
- **Induction-variable and loop canonicalization**:
  - #122184: `data[(uint)i]` pointer loops become pointer increments.
  - #129309: span loops with non-unit stride and offset limits can be cloned.
  - #129349: large array strides get an explicit guard instead of being rejected.
  - #130205: comparisons redundant under the IV's range are removed.
  - #119537, #128303, #128532, #129472: more loop shapes reach canonical form and cloning.

## Key Concepts
- **Bounds check**: `cmp idx, len; jae THROW` before each array, string or span access. Unsigned compare covers negatives.
- **`CORINFO_HELP_RNGCHKFAIL`**: the throw helper. If it appears in disassembly, at least one bounds check remains in the method.
- **Range analysis**: per-variable `[lower, upper]` interval tracking, narrowed by branches, casts, masks and shifts.
- **Assertion**: a fact (range, non-null, equality) that is propagated from a dominating block, and now also from earlier in the same block.
- **Dominates**: block A dominates block B when every path to B goes through A.
- **Range-check cloning**: one guard covers N accesses. The fast copy has no checks; the slow copy keeps them for correct exceptions.
- **Loop cloning**: the same idea for a whole loop. A guard such as `(uint)count <= (uint)values.Length` selects a loop with no per-iteration checks. It costs code size, so the JIT applies it selectively.
- **Induction variable (IV)**: a loop counter that changes predictably. Canonical forms let the JIT reason about it.

## Mental Models
- Write the guard once, in the shape the JIT recognizes: `(uint)i < (uint)span.Length`, `(uint)(i + k) < (uint)span.Length`, `span.Length >= N`. Then index normally.
- Think of unsafe code as a snapshot of what the JIT could do when someone wrote it. That snapshot gets stale every release.
- Use `DisassemblyDiagnoser` and grep for `RNGCHKFAIL`, `CORINFO_HELP_OVERFLOW` or `ThrowArgumentOutOfRange` before reaching for `Unsafe`.
- Prefer a `while (data.Length >= N) { …; data = data.Slice(N); }` slicing loop over manual `ref` and offset walking for vectorized code.

## Anti-patterns
- **Hand-reordering accesses to read the largest index first** (e.g. `a[15]` first): no longer needed, because #127439 coalesces constant-index checks.
- **`Unsafe.Add` / `MemoryMarshal.GetArrayDataReference` / pointer loops used only to skip bounds checks**: in .NET 11 the safe version is often just as fast or faster, and avoids memory-safety risk.
- **`i != count` loop conditions "for speed"**: these blocked loop cloning before .NET 11 and made code slower. They are now OK with stride ±1, but `<` stays the safer idiom (it is cloned for any shape).
- **Manually indexing the tail (`Unsafe.ReadUnaligned` at `len - 4`)**: `BinaryPrimitives.ReadXxx(span.Slice(span.Length - N))` behind `span.Length >= N` now compiles to the guard plus one load.
- **Splitting `checked` code into unchecked hot paths**: if a prior guard bounds the operands, the overflow check is already gone.

## Code Examples
```csharp
// OR-composed table index: .NET 11 proves index <= 63, removes cmp/jae against the 65-byte table
private static int Sum(ReadOnlySpan<byte> input)
{
    int sum = 0;
    foreach (byte b in input)
    {
        int index = ((b & 0x03) << 4) | ((b & 0xF0) >> 4);
        sum += "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/="u8[index];
    }

    return sum;
}
```
- **What it demonstrates**: masked and shifted pieces OR'd together now carry a combined upper bound (x64 95 to 79 B).

```csharp
// Safe vectorized loop; .NET 11 keeps the length relation across Slice, so no re-check in Create
private static int SumSliced(ReadOnlySpan<int> data)
{
    Vector128<int> sum = default;
    while (data.Length >= Vector128<int>.Count)
    {
        sum += Vector128.Create(data);
        data = data.Slice(Vector128<int>.Count);
    }

    int result = Vector128.Sum(sum);
    foreach (int value in data)
        result += value;

    return result;
}
```
- **What it demonstrates**: the shape that replaced `GetReference`/`LoadUnsafe`/`Unsafe.Add` in `Enumerable.Sum` (#127429). The loop body is just `vpaddd; add; add; cmp; jge`.

## Reference Tables

**Code shape: is the bounds check (or related check) eliminated in .NET 11?**

| Code shape | .NET 10 | .NET 11 | PR |
| --- | --- | --- | --- |
| `for (int i = 0; i < a.Length; i++) a[i]` | Yes | Yes | long-standing |
| List pattern `[':', not ':', ..]` / `len == 0`, `len == 1` chain, then `s[0]`, `s[1]` | No | **Yes** | #121273 |
| `a[i] = 0; i++; if (i < a.Length) a[i] = 0;` (same block) | No | **Yes** | #121527 |
| `tbl[((b & 3) << 4) \| ((b & 0xF0) >> 4)]`, table ≥ 64 entries | No | **Yes** | #122263 |
| `if ((uint)i < (uint)s.Length && i != 0) s[i - 1]` | No | **Yes** | #125056 |
| `checked(arr.Length + 10)`; `checked(span.Length * 10)` under `Length < 100` | overflow check | **removed** | #124147 |
| `if (v > 100) return 0; checked((byte)v)` | overflow check | **removed** | #124184 |
| `tbl[BitOperations.LeadingZeroCount(u)]` (33 entries); TZC, PopCount | No | **Yes** | #128620 |
| `return a[0] + a[1] + a[2] + a[3];` (in a return statement) | 4 checks | 1 guard (cloned) | #124705 |
| `a[0] + … + a[15]` in one block | 16 checks | 1 check | #127439 |
| `if (s.Length >= 4) ReadInt32BigEndian(s.Slice(s.Length - 4))` | 2 extra checks | **0 extra** | #127488 |
| `while (d.Length >= N) { Vector128.Create(d); d = d.Slice(N); }` | re-check in loop | **Yes** | #122040, #127117 |
| `if (v.Length < 16) return; Vector256.Create(v.Slice(8))` | re-check | **Yes** | #122040, #127117 |
| `for (i = 0; i < count; i++) a[i]` (count ≠ Length) | cloned | cloned | long-standing |
| `for (i = 0; i != count; i++) a[i]` | not cloned | **cloned** (stride ±1 only) | #129268, #129303 |
| `for (i = 0; i != count; i += 2) a[i]` | No | No (not cloned) | — |
| `(uint)(i + 2) < (uint)s.Length && s[i + 1] … s[i + 2]` | No | **Yes** | #124242, #125235 |
| `a[i]` read again after an earlier `a[i]` | partial | **Yes** | #121640 |
| `a[^4]` then `a[^3]` | No | **Yes** | #124571 |
| `objArr[3] = x; return objArr[2];` (covariant store) | No | **Yes** (see Ch 5) | #124711 |
| Span loop with non-unit stride or offset limit | not cloned | **cloned** | #129309 |
| Accesses with intervening side effects | — | order kept; coalescing limited | — |

**Headline benchmarks**

| Method | Runtime | Mean | Ratio |
| --- | --- | --- | --- |
| Sum16 (`values[0..15]`) | .NET 10.0 | 2.958 ns | 1.00 |
| Sum16 | .NET 11.0 | 1.828 ns | 0.62 |
| SumLookupByLeadingZeroCount | .NET 10.0 | 516.1 ns | 1.00 |
| SumLookupByLeadingZeroCount | .NET 11.0 | 438.5 ns | 0.85 |
| ContainsPercentFF (lookahead) | .NET 10.0 | 232.1 ns | 1.00 |
| ContainsPercentFF | .NET 11.0 | 194.9 ns | 0.84 |

**Code size (bytes, .NET 10 to .NET 11)**: list-pattern Classify 112 to 96 (Arm64); same-block `Test` 68 to 60; Base64-index `Sum` 95 to 79 (x64); `(uint)i` guard 84 to 68; `checked` multiply 64 to 44; `checked((byte))` 52 to 24; `ReadLastInt32` 73 to 28 (x64).

## Worked Example
**Read the last 4 bytes of a buffer**:
```csharp
private static int ReadLastInt32(ReadOnlySpan<byte> span)
{
    if (span.Length >= sizeof(int))
        return BinaryPrimitives.ReadInt32BigEndian(span.Slice(span.Length - sizeof(int)));
    return -1;
}
```
1. Three checks are in play: the user guard `len >= 4`, `Slice`'s check `(uint)start > (uint)_length`, and `ReadInt32BigEndian`'s check `sizeof(T) > source.Length`.
2. .NET 10 (x64, 73 B) keeps all three: `cmp ecx,4; jl …; lea edx,[rcx-4]; cmp edx,ecx; ja THROW_SLICE; …; sub ecx,edx; cmp ecx,4; jl THROW_READ; movbe eax,[rax]`.
3. .NET 11 applies the identity `x - (x + a) == -a`. The sliced length `len - (len - 4)` becomes `4`, so the Read check `4 >= 4` is constant true.
4. Range analysis then links `len >= 4` to `start = len - 4`: start is at least 0, and start is at most len because a positive constant is subtracted. So the Slice check also goes.
5. .NET 11 (28 B): `cmp ecx,4; jl RETURN_MINUS_ONE; add ecx,-4; add rax,rcx; movbe eax,[rax]`. This is the same code a hand-written `Unsafe.ReadUnaligned` would produce, but it stays safe.

## Memory-Safety Audit: Replace Unsafe With Safe Code
- Many of these JIT fixes came from auditing unsafe code in dotnet/runtime. The loop: rewrite unsafe code as safe C#, find the missed optimization, fix the JIT, then ship the safe version. This is part of the [memory-safety effort](https://github.com/dotnet/designs/blob/main/accepted/2025/memory-safety/memory-safety.md).
- Examples:
  - `Enumerable.Sum` (#127429): `MemoryMarshal.GetReference` + `Vector.LoadUnsafe` + `Unsafe.Add` were replaced by `Vector.Create(span)` + `span.Slice` + `foreach` for the tail. The result is simpler and **faster**.
  - #114757: a pointer-based header-name accessor became a generic `ReadOnlySpan<T>` version, with no loss.
  - #121270: unsafe code was removed from `Uri` parsing, with a measurable speedup.
- **Go do (your code)**: find pointer, `ref`/`Unsafe.Add`, `GetArrayDataReference` or `LoadUnsafe` loops whose only purpose is to skip bounds checks. Rewrite them as indexed or sliced C#, then benchmark on .NET 11. Keep the safe version if the gap is gone or tiny.
- If the safe version is still slower, file a repro in dotnet/runtime. Keep `unsafe` for interop, not for speed alone.
- **C# 15 memory-safety preview**:
  - Pointer plumbing no longer needs an `unsafe` context. This covers declaring a pointer, `&x`, `fixed`, `stackalloc` to a pointer, and `sizeof(unmanaged)`.
  - Dereferences still need `unsafe`: `*p`, `p->m`, `p[i]`.
  - The new `unsafe(expr)` form scopes unsafe to one expression, like `checked(expr)`.
  - This is the first slice of the multi-release [unsafe evolution](https://github.com/dotnet/csharplang/blob/main/proposals/unsafe-evolution.md). The goal is smaller and more visible unsafe regions.

## Key Takeaways
1. Write the obvious safe indexing first. Check `DisassemblyDiagnoser` for `CORINFO_HELP_RNGCHKFAIL` before you optimize by hand.
2. Express guards as `(uint)i < (uint)span.Length`, `(uint)(i + k) < (uint)span.Length` or `span.Length >= N`. .NET 11 derives both bounds from them.
3. Audit existing `Unsafe.Add`/pointer loops that only avoid bounds checks. Rewrite them with `Slice`, `Vector128.Create(span)` and `foreach`, then re-measure on .NET 11.
4. Keep `checked`/`CheckForOverflowUnderflow` on. Range-guarded arithmetic and narrowing casts now cost nothing.
5. Prefer `i < n` loops. `!=` loops clone only with stride ±1.
6. Constant-index reads (`a[0]..a[15]`, `a[^4]`, `a[^3]`) are coalesced. Stop reordering them by hand.

## Connects To
- **Ch 1**: `DisassemblyDiagnoser` and the `--runtimes net10.0 net11.0` comparison used for every diff here.
- **Ch 2**: inlining exposes the `Slice` and `BinaryPrimitives` checks that range analysis then removes.
- **Ch 5**: the same assertion and range machinery (implicit facts from covariant stores, `??=` merges, inherent cast ranges).
- **Ch 6**: sliced `Vector128.Create(span)` loops and vectorization without `LoadUnsafe`.
- **Ch 11 / Ch 13**: span-heavy string code and the `Enumerable.Sum` rewrite.
- **Ch 19**: memory safety and the `unsafe` evolution in depth.
- **C# 15 memory safety**: https://learn.microsoft.com/dotnet/csharp/whats-new/csharp-15#memory-safety

## Key PRs
- `dotnet/runtime#121273`: `!= const` tightens range edges (list patterns).
- `dotnet/runtime#121527`: same-block assertions for range checks.
- `dotnet/runtime#122263`: bitwise-OR range combining for table indices.
- `dotnet/runtime#125056`: the `(uint)i < span.Length` guard implies `i >= 0`.
- `dotnet/runtime#124147` / `#124184`: range-proven `checked` arithmetic and narrowing casts.
- `dotnet/runtime#128620`: LZCNT/TZCNT/POPCNT result ranges.
- `dotnet/runtime#124705` / `#127439`: cloning in return blocks; constant-index check coalescing.
- `dotnet/runtime#127488`: tail-slice identity `x - (x + a) == -a`.
- `dotnet/runtime#122040` / `#127117`: tracking across progressive `Slice`.
- `dotnet/runtime#129268`: loop cloning for `!=` with stride ±1.
- `dotnet/runtime#124242` / `#125235`: lookahead guards `(uint)(i + k) < len`.
- `dotnet/runtime#127429`: `Enumerable.Sum` rewritten from unsafe to safe code, now faster.
