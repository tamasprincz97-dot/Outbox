# Chapter 6: JIT: Code Layout, GC Write Barriers, Instruction Sets, Miscellaneous
<!-- source: performance-improvements-in-net-10.md lines 2222-3122 -->

## Core Idea
.NET 10's JIT removes hidden per-operation costs that idiomatic code used to pay: GC write barriers on struct returns and `ref struct` fields, array covariance checks for sealed element types, multiplications in loop indexing, unused branches, and `return cond` shapes that were missed. It also lays out hot loops better and targets newer ISAs (AVX10.2, APX, GFNI, VPCLMULQDQ, more AVX-512 and Arm64). Most of these gains need no code changes; a few reward specific shapes (`sealed` types, `ref struct`, returning structs).

## Frameworks Introduced
- **Loop-aware reverse post-order (RPO) initial layout** (#108903): the starting block order keeps whole loops together, so later passes do less reshuffling and break up fewer loop bodies.
- **3-opt / 4-opt block layout** (#103450, tuned by #109741, #109835; 4-opt for backward jumps #110277): an approximation of the traveling-salesman ordering problem.
  - How: take 3 blocks (8 orderings), pick the cheapest, and repeat until no improvement or an iteration cap. Backward jumps use 4 blocks.
  - Effect: the common path falls through; the rare path takes the jump.
- **Profile repair before layout** (#111915): dynamic PGO data with gaps is filled by "profile synthesis" right before layout, so layout sees complete hot/cold data.
- **Write-barrier elision for `ref struct` fields** (#111576, #111733): byref-like types never live on the heap, so stores into their reference fields need no `CORINFO_HELP_CHECKED_ASSIGN_REF`.
- **Stack-only return buffers** (#112060, #112227): a calling-convention change. The hidden return buffer for large struct returns must now be on the stack; a caller that wants the value elsewhere copies it afterwards. Result: no write barriers when returning structs that contain references.
- **Arm64 `WriteBarrierManager`** (#111636): Arm64 now picks among several `JIT_WriteBarrier` variants (like x64) with region-aware card marking.
  - Trade-off: each barrier costs a little more, but fewer cards get marked, so the GC scans less and more precisely. #106191 tightens the Arm64 barrier hot path.
- **Covariance-check elimination** (#107116): stores into `T[]` skip `CastHelpers.StelemRef` when `T` is sealed and the JIT can resolve the exact array field type, including the backing array of a closed generic such as `List<string>`.
- **GCD strength reduction** (#110222): loops with several induction variables of different strides (for example `char` at 2 B and `int` at 4 B) get one primary induction variable stepping by the GCD. The others are recovered by scaling.
- **CSE integrated with SSA** (#106637): more consistent common-subexpression elimination, which in turn lets .NET 9's induction-variable strength reduction fire more often.
- **`return cond` normalization** (#107499): `return a && b;` is rewritten to the `cond ? true : false` form, which the optimizer handles better. Range checks then fold to `(uint)(i - 11) <= 8`.
- **Bit-test recognition**: `c is ' ' or '\t' or ...` patterns (#107831) and `(mask & (1 << x)) != 0` (#111979) compile to x64 `bt`.
- **Smaller arithmetic wins**: redundant sign-extension removal (#111305); BMI2 `mulx` for division by constant (#116198); `x <= uint.MaxValue` as `shr x,32` (#113037); implication-based dead-branch elimination (#111766); direct `uint` to `float` conversion via `vcvtusi2ss` (#114410, #114597, #111595).
- **Unrolling**: constant-source `CopyTo`/memmove avoids a redundant load (#108576); Arm64 unrolls more `Equals`/`StartsWith`/`EndsWith` (#109036); non-zero `Fill` is unrolled, as zero fills already were (#110893).

## Key Concepts
- **Basic block**: a straight-line instruction run with one entry and one exit; it is the unit of code layout.
- **Code layout**: the order of basic blocks in memory; it drives I-cache hits and branch prediction.
- **Profile synthesis**: the JIT's estimation of missing PGO counts, so layout has complete hot/cold data.
- **GC write barrier**: a helper called on reference stores that may create old-to-young pointers; it marks the card table for gen0 collections.
- **Card table**: a GC bitmap of heap regions that may hold cross-generation references; marked cards get scanned in gen0 GCs.
- **Return buffer**: caller-allocated memory, passed as a hidden pointer, where the callee writes a large struct return value.
- **Array covariance check**: a run-time type check on stores into reference-type arrays (`StelemRef`), because a `Base[]` may really be a `Derived1[]`.
- **Strength reduction**: replacing costly operations (multiplications in index math) with cheaper ones (pointer increments).
- **Embedded broadcast / mask registers (AVX-512 EVEX)**: a scalar memory operand replicated to all lanes without a separate shuffle; per-lane predication without branches.
- **APX**: Intel's x64 extension with 32 general-purpose registers, new encodings and conditional compare (`ccmp`).

## Mental Models
- Think of every reference store as possibly calling a helper. .NET 10 skips it when the destination is provably on the stack (a `ref struct` field or a return buffer).
- Use `sealed` on classes you store in arrays and lists. Besides devirtualization, it lets the JIT drop the covariance check on `T[]` stores.
- Write range checks and boolean returns in the most readable form. `return a && b;`, `if (...) return true; return false;` and `x <= uint.MaxValue` now all reach the same optimal code.
- Think of layout as "the hot path falls through". Loop-continue checks now fall into the body, and loop exit takes a forward branch.

## Anti-patterns
- **Rewriting `i > 10 && i < 20` as `(uint)(i - 11) <= 8` by hand**: the JIT already does this, and in .NET 10 also for the expression-bodied `return` form.
- **Hand-building bitmask lookups for small char sets**: write `c is ' ' or '\t' or '\r' or '\n' or '.'`; .NET 10 emits a `bt` (0.45 ns to 0.13 ns).
- **Returning large reference-holding structs via `out` parameters to "avoid write barriers"**: unnecessary now. Return buffers are stack-only, so a direct struct return has no barriers.
- **Manual pointer-increment loops to avoid `i*2`/`i*4` index math**: GCD strength reduction does it for mixed-width loops.
- **Manual `MemoryMarshal`/`Unsafe` writes into `string[]` to skip covariance checks**: not needed when the element type is sealed and visible to the JIT.
- **Relying on Arm SVE APIs for production code paths**: SVE support is still experimental in .NET 10.

## Code Examples
```csharp
// Struct return with reference fields: 4 write barriers on .NET 9, 0 on .NET 10
private string _firstName = "Jane", _lastName = "Smith", _address = "123 Main St", _city = "Anytown";

[Benchmark]
public Person GetPerson() => new(_firstName, _lastName, _address, _city);

public record struct Person(string FirstName, string LastName, string Address, string City);
```
- **What it demonstrates**: the stack-only return buffer contract. .NET 9 calls `CORINFO_HELP_CHECKED_ASSIGN_REF` once per field (81 B). .NET 10 uses 4 plain `mov` stores (35 B).

```csharp
// Mixed-width loop: char (2 B) read, int (4 B) write
public int[] Parse(string numbers)
{
    int[] results = new int[numbers.Length];
    for (int i = 0; i < numbers.Length; i++)
    {
        results[i] = numbers[i] - '0';
    }

    return results;
}
```
- **What it demonstrates**: GCD strength reduction. .NET 9 indexes `[rbx+rdx*2+0C]` and `[rax+rdx*4+10]`. .NET 10 steps `rcx` by 2 (`add rcx,2`), reads `[rbx+rcx+0C]`, writes `[rax+rcx*2+10]`, and counts down with `dec r15d; jne`.

```csharp
// Bit test from a constant mask (Regex \w category check)
public bool Test(UnicodeCategory uc) => (WordCategoriesMask & (1 << (int)uc)) != 0;
```
- **What it demonstrates**: .NET 9 emits `shlx` + `test` (22 B). .NET 10 emits `mov eax,4013F; bt eax,esi; setb al` (15 B).

## Reference Tables
Headline benchmark (bit test on `c is ' ' or '\t' or '\r' or '\n' or '.'`):

| Method | Runtime | Mean | Ratio | Code Size |
| --- | --- | --- | --- | --- |
| Test | .NET 9.0 | 0.4537 ns | 1.02 | 58 B |
| Test | .NET 10.0 | 0.1304 ns | 0.29 | 44 B |

Code-shape wins, x64 code size from `[DisassemblyDiagnoser]`:

| Shape | .NET 9 | .NET 10 | Removed |
| --- | --- | --- | --- |
| `new MyRefStruct { Obj1 = o, Obj2 = o, Obj3 = o }` | 59 B | 25 B | 3 write barriers |
| Return `record struct` with 4 strings | 81 B | 35 B | 4 write barriers |
| `List<string>[0] = "world"` | 44 B, `StelemRef` call | 58 B, inline store | covariance check (bounds check inlined) |
| `bool Test2(int i) => i > 10 && i < 20` | 18 B | 13 B | `cmov` chain, now `sub`+`cmp`+`setbe` |
| `ulong Div10(ulong v) => v / 10` | 24 B | 20 B | `mul` replaced by BMI2 `mulx` |
| `bool Test(ulong x) => x <= uint.MaxValue` | 15 B | 11 B | `cmp` against `0FFFFFFFF`, now `shr rsi,20` |
| `if (x < 16) return; if (x < 8) Console.WriteLine();` | 23 B | 1 B | unreachable branch and the call |
| `float Compute(uint i) => i` | 16 B | 11 B | intermediate `double`, now `vcvtusi2ss` |
| `_chars.AsSpan(0, 16).Fill('x')` | 49 B, `SpanHelpers.Fill` call | 48 B | call, now `vbroadcastss` + `vmovups ymm` |

Instruction-set status in .NET 10:

| ISA | .NET 10 change |
| --- | --- |
| Arm SVE | Still experimental. Adds `BitwiseSelect`, `MaxPairwise`/`MinPairwise`, `VectorTableLookup` |
| Arm64 | Compound instructions, for example `cbz` instead of `cmp`+`beq` |
| APX (x64) | New REX and expanded EVEX encodings, 32 GPRs, new push/pop, `ccmp` conditional compares |
| AVX-512 | More embedded broadcasts, better masks, `Vector.Min/Max`, `Vector128/256/512.Dot`, `ExtractMostSignificantBits` for `short`/`ushort`/`char`, 32-byte tail zeroing, `ConditionalSelect` |
| AVX10.2 | New intrinsics (#111209); used for floating-point min/max and conversions |
| GFNI | New intrinsics for GF(2^8) math (crypto, error correction, encoding) |
| VPCLMULQDQ | New intrinsics for vectorized carry-less multiplication |

## Worked Example
**Binary search loop layout.** The core of `MemoryExtensions.BinarySearch`:

```csharp
while (lo <= hi)
{
    int i = (int)(((uint)hi + (uint)lo) >> 1);
    int c = comparable.CompareTo(Unsafe.Add(ref spanStart, i));
    if (c == 0) return i;
    else if (c > 0) lo = i + 1;
    else hi = i - 1;
}
return ~lo;
```

- **.NET 9**: the loop body (midpoint, load, compare) sits at the top (`M01_L00`). The `lo <= hi` test is a backward conditional branch, `cmp ecx,esi; jle short M01_L00`, followed by `jmp M01_L07` to exit. Every iteration except the last takes the backward jump.
- **.NET 10**: the body block moves down (`M01_L03`) and entry jumps straight to it. The continue check becomes `cmp ecx,esi; jg short M01_L07`, a forward branch taken only on loop exit. The common case falls through into the body.
- **Why**: loop-aware RPO keeps the loop contiguous, 3-opt/4-opt picks the cheapest local ordering, and repaired PGO data marks the exit as cold. Total size is the same (83 B); only the block order changed. The rare path pays the jump, which suits branch predictors and the I-cache.

## Key Takeaways
1. Return structs directly, even ones that hold references. .NET 10 return buffers are stack-only, so the stores have no GC write barriers.
2. Use `ref struct` for short-lived aggregates of references in hot code. Stores into their fields skip write barriers.
3. Seal classes stored in arrays and `List<T>`. With a sealed element type, `T[]` stores skip `StelemRef` covariance checks.
4. Write clear pattern matching (`is 'a' or 'b'`), plain `return a && b;` and `x <= uint.MaxValue`. .NET 10 turns them into `bt`, range-subtract and shift forms.
5. Do not hand-optimize mixed-width index loops or constant fills. GCD strength reduction and unrolled `Fill` handle them.
6. On AVX-512, AVX10.2 or APX hardware, upgrading alone brings codegen gains. Use the GFNI, VPCLMULQDQ and AVX10.2 intrinsics only behind `IsSupported` checks, and treat Arm SVE as experimental.
7. Expect Arm64 GC behavior to shift. Write barriers cost slightly more, but GC card scanning is cheaper; measure end-to-end, not micro-benchmarks of stores.

## Connects To
- **Ch 3**: covariance checks and write barriers are eliminated by the same "prove it's unnecessary" approach as bounds checks.
- **Ch 4**: loop cloning interacts with layout and induction-variable work.
- **Ch 5**: inlining exposes the shapes (`return cond`, bit tests, dead branches) that these passes optimize.
- **Ch 8**: vector/numeric APIs that benefit from AVX-512 and AVX10.2 codegen.
- **Ch 12**: `SearchValues`/`IndexOfAny` rely on `ExtractMostSignificantBits` and mask support; Regex uses the `\w` bit-test mask.
- **Ch 13**: GFNI and VPCLMULQDQ are building blocks for crypto and checksum code.
- **Hardware intrinsics in .NET**: https://learn.microsoft.com/dotnet/standard/simd

## Key PRs
- `dotnet/runtime#108903`: loop-aware RPO initial block layout. `#103450`/`#110277`: 3-opt layout, extended to 4-opt for backward jumps.
- `dotnet/runtime#111915`: repair PGO profile data just before layout.
- `dotnet/runtime#111576`, `#111733`: no write barriers for `ref struct` field stores.
- `dotnet/runtime#112060`, `#112227`: stack-only return buffers, removing write barriers on struct returns.
- `dotnet/runtime#111636`: Arm64 `WriteBarrierManager` with region-aware card marking.
- `dotnet/runtime#107116`: exact field type resolution for closed generics, removing covariance checks.
- `dotnet/runtime#110222`: GCD-based strength reduction for multiple induction variables.
- `dotnet/runtime#107499`: `return cond` normalized to `cond ? true : false`.
- `dotnet/runtime#107831`, `#111979`: bit-test codegen for pattern matches and shifted masks.
- `dotnet/runtime#111209`: AVX10.2 support. `#109537`: GFNI. `#109137`: VPCLMULQDQ.
