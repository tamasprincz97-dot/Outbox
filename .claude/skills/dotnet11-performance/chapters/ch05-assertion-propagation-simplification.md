# Chapter 5: JIT: Assertion Propagation and Simplification
<!-- source: performance-improvements-in-net-11.md lines 1787-2733 -->

## Core Idea
.NET 11 records more facts (non-null, ranges, implicit "this op succeeded" facts, vector constants, value relationships, merged types) and uses them to fold more code. Equality chains, redundant or subsumed branches, `is` checks, null checks, constant `SequenceEqual`/`string.Equals`, and Boolean selects all collapse. Plain, readable conditionals now compile to near-optimal branchless code.

## Frameworks Introduced
- **Assertion propagation + value numbering**: assertion propagation carries learned facts forward. Value numbering recognizes the same value computed in different places. Together they remove null and bounds checks, fold conditions, and reuse computations.
- **Non-null facts drop implicit null checks** (#124291): if the JIT already knows the array is non-null, `array.Length` needs no null probe. If the length is unused, the read is deleted.
- **Inherent value ranges** (#119474, #124415): a constant has one value. A value cast to `byte` is in `[0,255]`. #124415 combines the source range and the destination type for the tightest range. No preceding `if` is needed.
- **Control-flow ranges** (#123624, #129390, #129354, #126917):
  - #123624: tighter ranges from assertions and casts, which can prove comparisons always true or false.
  - #129390: ranges are kept across path merges.
  - #129354: values are traced back to their definitions, so more span and slice comparisons fold.
  - #126917: narrowed ranges remove more relational branches.
- **Implicit facts from completed operations** (#124711):
  - `new T[n]` succeeded, so `n >= 0`.
  - A covariant reference-array store helper also validates the index. After `objArr[3] = x`, `Length >= 4` is known.
  - `a / b` or `a % b` succeeded, so `b != 0`.
- **Better value identity in global assertion prop** (#128522): fewer facts are missed. For example, a static `string`'s known length flows forward, turning a general compare into a fixed-size vectorized compare.
- **Merge-aware null-check elimination** (#127810): after `x ??= new()`, both incoming paths are non-null, so the call on the result needs no null check.
- **Fewer GC-copy probes** (#128701): copying a struct with object references uses `CORINFO_HELP_BULK_WRITEBARRIER`. Redundant null probes on the source or destination are dropped when one probe already proves the object is non-null.
- **Scale and housekeeping**:
  - #125215: more assertions are kept and found in large methods.
  - #129312: no temp variable is created for a repeated simple field address.
- **Constant folding**:
  - Field offset (#122297): `(byte*)&s.Field - (byte*)&s` folds to a constant.
  - `SequenceEqual` intrinsic (#121985): when both inputs are compile-time known after inlining, the call folds to `true`/`false`. This covers `MemoryExtensions.SequenceEqual`, `ReadOnlySpan<T>.SequenceEqual` and `string.Equals`.
- **Vector constant assertions** (#127124): inside `if (v == Vector128<int>.Zero)`, uses of `v` become zero and fold (`AndNot`, masks, lane extracts).
  - Limits: integer vectors up to 128 bits only. Floating point is excluded because of NaN and signed-zero semantics.
- **Equality chain to range check** (#124567, #128524):
  - `v == 0 || v == 1 || … || v == N` becomes `(uint)v <= N`.
  - A contiguous run that does not start at 0 also works: `x == 3 || x == 4 || x == 5` becomes `(uint)(x - 3) <= 2`.
- **Cast-comparison narrowing** (#128091): equality and inequality through a widening cast, e.g. `(ulong)(uint)v == uint.MaxValue`, compare at 32 bits.
- **Comparison combining** (#127181): `(x >= c) && (x <= c)` becomes `x == c`. Similar OR forms also combine.
- **Subsumed-test removal** (#126587): `if (x > 0) if (x > 1)` keeps only `x > 1`.
- **Jump threading** (#126812, #127103): a path whose outcome is already known jumps straight to its target, e.g. `v = c ? 1 : 2; if (v == 1)…`. Threading now passes through more join points, and the rewritten values stay correct in more cases.
- **Relation propagation** (#127950): facts like `a > 10` and `b > a` prove `b > 0`.
- **Merged type facts** (#128500): if every path produces a subtype of `T`, a later `is T` folds to `true` after the merge.
- **Redundant-branch elimination through empty jump blocks** (#127434): blocks that only redirect control no longer hide the relationship between nested conditions.
- **If-conversion improvements**:
  - #124738: `bool x = false; if (c) x = true;` is treated as an implicit `else`, giving a single `cset`.
  - #127915: a select whose two arms are the same constant is removed; side effects in the condition are kept.
  - #128533: power-of-two bit tests are normalized. `(A & bit) == bit` becomes `(A & bit) != 0`, which can then combine with other tests.
  - #124642: short-circuit Boolean returns fold even when inlining left dead stores in the block.
- **Peepholes**:
  - #126529: `255 - x` (byte) becomes `x ^ 255`, and `-1 - x` becomes `~x`.
  - #129361: `sbyte` compares with an 8-bit constant skip `movsx`. The JIT keeps it for compare forms that need the full-width sign bit.
  - #124332: Arm64 drops the negation in compare-negated-with-zero.
- **x86 float to long/ulong conversion** (#125180): with AVX-512 or AVX10.2 on 32-bit x86, the conversion is inline with saturating semantics. Older CPUs keep the helper.

## Key Concepts
- **Assertion**: a fact the JIT holds at a program point (`x != null`, `x in [a,b]`, `x == C`, `v == Zero`).
- **Value numbering (VN)**: gives equal-valued expressions one ID, so a fact about one applies to all.
- **Implicit fact**: a fact implied by an operation completing without throwing (allocation, division, covariant store).
- **Jump threading**: routes a path with a known branch outcome straight to its final target.
- **Redundant-branch elimination (RBE)**: deletes a branch whose outcome dominating facts already decide.
- **If-conversion**: replaces a small `if`/`else` with `cmov`/`csel`/`cset`. It is best for unpredictable, cheap, data-dependent choices.
- **Peephole optimization**: a local rewrite of a short instruction pattern into a cheaper equivalent.
- **Constant folding**: compile-time evaluation. The JIT does this beyond Roslyn, after inlining exposes constants.

## Mental Models
- Think of every `if`, cast, allocation, division and successful store as a free fact. In .NET 11 the JIT harvests more of them. Write the natural guard, not a hand-tuned branchless trick.
- Use chained `==` / pattern `is 0 or 1 or 2` for readability. The JIT turns contiguous chains into one unsigned compare.
- Treat `??=` lazy-init and polymorphic factories (`flag ? new A() : new B()`) as optimizer-friendly: the null and `is` checks after the merge vanish.
- Use non-`const` static properties returning literals freely in comparisons. After inlining, the JIT folds `Equals`/`SequenceEqual` on them.

## Anti-patterns
- **Hand-writing `(uint)(x - lo) <= (hi - lo)` range tricks**: `x == 3 || x == 4 || x == 5` now compiles to exactly that, so readable code costs nothing.
- **Redundant defensive re-checks** (`if (x > 0) if (x > 1)`, `y > 0` after proving `y > x > 10`): harmless now because they are removed. Still, delete them for clarity.
- **Explicit `!` / extra null checks after `??=`**: unnecessary. The JIT merges the non-null facts.
- **Manual `movsx`-avoidance or `x ^ 255` rewrites for `255 - x`**: the peephole does it.
- **Expecting float-vector zero propagation**: only integer vectors of 128 bits or less get it.
- **Relying on helper-free `(long)double` on 32-bit x86 without AVX-512/AVX10.2**: the old helper path remains there.

## Code Examples
```csharp
private static bool TransitiveComparison(int x, int y)
{
    if (x > 10 && x < 100 && y > x)
        return y > 0;          // proven true: final compare removed (Arm64 40 to 36 B)
    return false;
}

private static bool MergedTypeCheck(bool flag)
{
    object shape = flag ? new Circle() : new Rectangle();
    s_sink = shape;
    return shape is Shape;     // both paths derive from Shape: becomes constant true (112 to 88 B)
}

private static int NestedThresholds(int count)
{
    if (count > 1)
        if (count > 2)
            if (count > 3)
                if (count > 4)  // only this compare survives (44 to 32 B)
                    return 1;
    return 3;
}
```
- **What it demonstrates**: relation propagation (#127950), merged type facts (#128500), and RBE through empty jump blocks (#127434).

```csharp
private static bool ImplicitElse(int left, int right)
{
    bool leftIsSmaller = false;
    if (left < right) leftIsSmaller = true;   // becomes cmp + cset (36 to 24 B)
    return leftIsSmaller;
}

private static bool HasEitherBit(int value) =>
    ((value & 4) == 4) || ((value & 8) == 8); // normalized: and/and/orr/cset, no branch

public int Invoke(int n) => (_inner ??= new()).Increment(n); // no null check before call
```
- **What it demonstrates**: if-conversion with an implicit else (#124738), power-of-two bit-test normalization (#128533), and merge-aware null elimination (#127810).

## Reference Tables

**Pattern: what .NET 11 folds it to**

| Source pattern | .NET 11 result | PR |
| --- | --- | --- |
| `if (a is not null) _ = a.Length;` | removed (no null probe, unused load) | #124291 |
| `objArr[3] = x; return objArr[2];` | 2nd bounds check removed | #124711 |
| `x / d; … if (d != 0)` | `d != 0` known true | #124711 |
| `(_f ??= new()).M()` | no null check on the call | #127810 |
| `_dst = _src` (struct with refs, same object) | one probe, not two | #128701 |
| `(byte*)&s.Field - (byte*)&s` | constant `4` | #122297 |
| `"abc…".Equals("ABC…")` via static props | constant `false` (65 B to 3 B) | #121985 |
| `if (v == Vector128<int>.Zero) AndNot(v, m)[0]` | folded to 0 | #127124 |
| `v == 0 \|\| v == 1 \|\| … \|\| v == 4` | `(uint)v < 5` (24 B to 13 B) | #124567 |
| `x == 3 \|\| x == 4 \|\| x == 5` | `(uint)(x - 3) <= 2` | #128524 |
| `(ulong)(uint)v == uint.MaxValue` | 32-bit `cmn w, #1` | #128091 |
| `x >= c && x <= c` | `x == c` | #127181 |
| `if (x > 0) if (x > 1)` | `x > 1` only | #126587 |
| `x > 10 && y > x` then `y > 0` | `true` | #127950 |
| `(flag ? new A() : new B()) is Base` | `true` (allocs kept) | #128500 |
| `bool b = false; if (c) b = true;` | `cset` | #124738 |
| `0.0.Equals(d)` | one `fcmp` + `cset` (40 B to 24 B) | #127915 |
| `(v & 4) == 4 \|\| (v & 8) == 8` | branchless and/or | #128533 |
| `255 - b` (byte) / `-1 - x` | `b ^ 255` / `~x` | #126529 |
| `sbyte v < -64` | `cmp cl, 0C0`, no `movsx` | #129361 |

**Headline benchmarks**

| Method | Runtime | Mean | Ratio | Code Size |
| --- | --- | --- | --- | --- |
| CovariantArrayStore | .NET 10.0 | 3.565 ns | 1.00 | |
| CovariantArrayStore | .NET 11.0 | 2.985 ns | 0.84 | |
| SingleToInt64 (x86, AVX-512) | .NET 10.0 | 5.103 ns | 1.00 | 31 B |
| SingleToInt64 | .NET 11.0 | 2.093 ns | 0.41 | 54 B |
| SingleToUInt64 | .NET 10.0 | 4.810 ns | 1.00 | 31 B |
| SingleToUInt64 | .NET 11.0 | 1.366 ns | 0.28 | 34 B |
| DoubleToInt64 | .NET 10.0 | 4.834 ns | 1.00 | 31 B |
| DoubleToInt64 | .NET 11.0 | 2.101 ns | 0.43 | 54 B |
| DoubleToUInt64 | .NET 10.0 | 4.663 ns | 1.00 | 31 B |
| DoubleToUInt64 | .NET 11.0 | 1.363 ns | 0.29 | 34 B |

Note: the conversion code got larger (31 B to 54 B) but faster, because the helper call is gone.

**Code size, other diffs (bytes)**: DeadLength 24 to 16; `??=` Invoke 75 to 73; BulkStructCopy 56 to 52; OffsetOfFieldLoop 60 to 40; AndNotIfZero 68 to 56; CastEquality 80 to 76; HasEitherBit 40 to 36; InvertBytes 76 to 72; sbyte IsLow 14 to 10 (x64).

## Worked Example
**Contiguous equality chain**:
```csharp
public bool IsLetterCategory() =>
    _value == 0 || _value == 1 || _value == 2 || _value == 3 || _value == 4;
```
1. The .NET 10 x64 code (24 B) already merges the first four compares, but it still branches for the last one: `cmp ecx,3; ja CHECK_FOUR; mov eax,1; ret; CHECK_FOUR: cmp ecx,4; sete al`.
2. .NET 11 (#124567) sees that the whole chain covers the zero-based contiguous set {0..4}. It rewrites the chain as `(uint)_value < 5`. Negative inputs reinterpret as huge unsigned values and fail correctly.
3. Result (13 B, branchless): `mov eax,[rcx+8]; cmp eax,5; setb al; movzx eax,al; ret`.
4. With #128524 the same happens for `x == 3 || x == 4 || x == 5`, which becomes `(uint)(x - 3) <= 2`. Readable chains and `is 0 or 1 or 2` patterns need no manual rewrite.

## Key Takeaways
1. Write readable guards and chains (`==` chains, `is` on merged values, `??=`). .NET 11 folds them into single compares or constants.
2. Delete hand-written branchless or range tricks that exist only for speed, then confirm with `DisassemblyDiagnoser`.
3. A successful allocation, division or covariant store is a free proof: a later bounds check or zero check on the same value disappears.
4. Integer `Vector128` zero tests now propagate. Branch on `v == Vector128<T>.Zero` to get the zero-path folds; float vectors do not get them.
5. Branchless is not always faster. The JIT if-converts only cheap, small choices, so keep predictable branches in hot loops unless measured.
6. On 32-bit x86 with AVX-512/AVX10.2, float/double to `long`/`ulong` casts are about 2.3 to 3.6x faster with no code change.

## Connects To
- **Ch 2**: inlining and de-abstraction expose the constants and types these folds need.
- **Ch 4**: range analysis and assertions are the same machinery that removes bounds checks.
- **Ch 6**: `Vector128` constant propagation and vectorized `SequenceEqual`.
- **Ch 7**: JIT throughput budget, which limits how much assertion tracking large methods get (#125215).
- **Ch 11 / Ch 12**: `string.Equals` and `SequenceEqual` folding, and static-string length propagation.
- **Ch 1**: `DisassemblyDiagnoser` for verifying code size and folds.

## Key PRs
- `dotnet/runtime#124711`: implicit facts from allocation, division and covariant stores.
- `dotnet/runtime#124291`: non-null facts remove the `Array.Length` null probe.
- `dotnet/runtime#127810`: null-check elimination at merges (`??=`).
- `dotnet/runtime#121985`: compile-time `SequenceEqual` / `string.Equals`.
- `dotnet/runtime#127124`: integer vector constant assertion propagation.
- `dotnet/runtime#124567` / `#128524`: equality chains become an unsigned range check.
- `dotnet/runtime#127950`: relational fact propagation (`b > a > 10` proves `b > 0`).
- `dotnet/runtime#128500`: merged type facts fold `is`.
- `dotnet/runtime#127434`: RBE through empty jump blocks.
- `dotnet/runtime#124738` / `#128533`: implicit-else if-conversion; bit-test normalization.
- `dotnet/runtime#125180`: inline float to long conversions on AVX-512/AVX10.2 x86.
