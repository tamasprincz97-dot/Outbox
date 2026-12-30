# Chapter 6: JIT: Vectorization and Intrinsics
<!-- source: performance-improvements-in-net-11.md lines 2734-3606 -->

## Core Idea
In .NET 11 the JIT gets better at turning portable `Vector128/256/512` and generic-math code into the best instruction sequence for the actual CPU (AVX-512 broadcast/masking, APX, Arm64 flag reuse, SVE predicates), and it recognizes more calls as intrinsics, so idiomatic portable code now matches or beats hand-written platform intrinsics in more places.

## Frameworks Introduced
- **AVX-512 embedded broadcast for repeated constants** (`dotnet/runtime#117700`)
  - When it applies: a vector constant whose lanes repeat (e.g. `Vector128<sbyte>.One`, `Vector128<uint>.One`) feeds a VNNI or bitwise op.
  - How: the JIT picks the smallest valid repeated element (`dword ... {1to4}`) instead of loading a full 16/64-byte constant. Data section shrinks (16 B to 4 B); no extra latency because the broadcast is part of the load. Matching element sizes also unlock merged masking (`vpandd xmm0 {k1}{z}`), removing a separate `vpblendmd`.
  - Limits: x64 with AVX-512 / AVX-VNNI only.
- **Blend simplification** (`dotnet/runtime#123146`)
  - When it applies: `ConditionalSelect` / `BlendVariable` with an all-ones mask, an all-zero mask, or a zero input.
  - How: all-ones mask becomes a plain move; a zero input becomes `AND`/`ANDN`; constant masks and zeroing fold into the EVEX encoding. Applied consistently to portable and hardware-specific APIs.
- **Prefer vector blend over k-mask when the selector is a vector** (`dotnet/runtime#126062`)
  - How: if the mask came from a vector anyway, emit `vblendvps` instead of `vpmovd2m` + masked op. 5 bytes shorter; avoids writing one of only 8 k-registers (port contention on some cores).
- **Full-width `Vector256/512.Sum`** (`dotnet/runtime#127329`)
  - How: reduce with 256/512-bit permutes and adds, then combine halves once, instead of reducing each 128-bit half separately. 63 B to 39 B.
- **Wide vector constant propagation** (`dotnet/runtime#127402`)
  - When it applies: `if (v == Vector256.Create(...))` against a known constant.
  - How: on the true branch the JIT substitutes the constant and folds later arithmetic and `GetElement` into a scalar. Previously only for 128-bit.
- **Keep SIMD locals unpromoted** (`dotnet/runtime#128013`, `#129563`)
  - When it applies: SIMD/mask stores, and user structs bitcast to SIMD via `Unsafe.BitCast<TStruct, Vector128<T>>`.
  - How: the JIT skips struct promotion for those locals, so the value stays in one vector register instead of round-tripping through stack slots.
  - Limits: trades away field-level promotion for those locals.
- **Generic vector `==` element-type fix** (`dotnet/runtime#130086`)
  - How: `Vector128<T>.operator ==` returns `bool`, so the JIT now takes the element type from the first argument. Generic `ISimdVector`-style helpers now import as intrinsics instead of a lane-by-lane managed fallback (OrdinalIgnoreCase: 0.79x time).
- **New intrinsic recognition**
  - `Enum.Equals` in `T : Enum` generic code folds to an integer compare (`#122779`): no boxes, no virtual call. NativeAOT's old IL-rewrite for this was deleted (`#123086`).
  - `IBinaryNumber<T>.Log2` imports directly using the precise (signed/unsigned) type (`#128678`): becomes `lzcnt`/bit-scan; negative signed input keeps the managed path and its exception.
  - Arm64 `PopCount` / `TrailingZeroCount` imported as dedicated intrinsics (`#128677`); with FEAT_CSSC they lower to scalar `cnt` / `ctz` (`#130332`).
- **Mask-consumer recognition on Arm64** (`dotnet/runtime#129688`)
  - When it applies: `Vector128.LessThan(...).ExtractMostSignificantBits()` followed by `!= 0`, `PopCount`, or first/last-match search.
  - How: reduce the vector mask directly (`umaxv`, `ushr`+`addv`) instead of packing a scalar bitmask first.
- **x86/x64 instruction-selection wins**
  - 32-bit x86 without AVX-512: `uint` to `float`/`double` inline, no helper call (`#124114`).
  - `Vector128.Dot`, `Plane.Dot`, `Quaternion.Dot`: drop `vdpps` for multiply + permute-add reduction (`#125666`), ~2x faster though larger code.
  - Byte vector multiply: even/odd split with two full-width `vpmullw` instead of widen-half/narrow/reinsert (`#126348`).
  - Scalar `Half` <-> `float` uses F16C `vcvtph2ps`/`vcvtps2ph` when AVX2 enabled (`#127094`).
  - `dst.WithElement(0, src.GetElement(2))` folds into one `insertps` (`#130422`).
  - FMA / `vpternlog` operand-order freedom in the register allocator (`#128350`).
  - Modern xarch FP/SIMD cost model replacing x87-era and flat-intrinsic costs (`#127048`): better CSE and unrolling decisions, especially 512-bit.
  - APX support complete (`#127536`): more GPRs, flag-preserving instruction forms, `CTEST`/`CFCMOV`. Automatic; no APX API to call.
- **Arm64 code generation**
  - Zero `stackalloc` with paired 128-bit stores (`#121986`): ~2x faster for large buffers.
  - Reuse flags from `ands` instead of a separate `cmp` (`#119758`); `(v >> 6) & 0x3F` becomes `ubfx` (`#123138`); drop `int`-to-`long` widening when immediately truncated (`#123546`).
  - `ToScalar` on 64-bit lanes uses `fmov` (`#126803`); R2R indirection-cell loads fold `adrp+add+ldr` (`#129589`); `ldp`/`stp` pairing for negative offsets (`#129932`).
- **SVE / SVE2 (experimental)**
  - Scalable `Vector<T>` sized from actual SVE length (`#129852`). Still experimental and off by default; does not speed up default `Vector<T>`.
  - More hardware predicate masks, fewer mask setup moves, zeroing forms, scalable constants, vector-store init of locals (`#127538`, `#126398`, `#128326`, `#127520`, `#128148`).

## Key Concepts
- **Lane**: one element slot in a vector; a 512-bit vector of `int` has 16 lanes.
- **Embedded broadcast**: an EVEX load that reads one scalar and replicates it to all lanes (`{1to16}`), so constants need only one element in read-only data.
- **Embedded masking**: AVX-512 instruction form that updates only lanes selected by a k-register mask (`{k1}`, `{z}` for zeroing), removing a separate blend.
- **k-register**: AVX-512 mask register; only 8 exist and writes can contend for ports.
- **Struct promotion**: JIT tracks struct fields as separate locals; good for plain structs, harmful for values that should stay in a vector register.
- **Cost model**: per-instruction throughput and size estimates the JIT uses to choose between legal transformations; wrong costs give correct but slower code.
- **APX**: Intel Advanced Performance Extensions; more GPRs plus non-flag-clobbering instruction forms.
- **SVE**: Arm Scalable Vector Extension; hardware-chosen vector width with predicate masks for loop tails.
- **FEAT_CSSC**: Arm extension adding scalar `cnt`/`ctz`.

## Mental Models
- Think of `Vector128/256/512` + `ConditionalSelect` as a spec, not an instruction list: the JIT now picks broadcast, masked, or blend forms per CPU, so write the portable form first.
- Use the portable lane APIs (sequence creation, half-vector concat, zip/unzip, reverse, from `#129627`) when you would otherwise reach for `AdvSimd.Arm64.ZipLow` or a shuffle intrinsic.
- Think of `Unsafe.BitCast<MyStruct, Vector128<T>>` as a supported pattern for SIMD-backed domain types: .NET 11 keeps them in registers.
- Use `ExtractMostSignificantBits()` followed by `!= 0` / `PopCount` / `TrailingZeroCount` freely on Arm64: the JIT recognizes the consumer and skips the scalar mask.

## Anti-patterns
- **Hand-written `vdpps`-style dot products or `Avx.DotProduct`**: `Vector128.Dot` is now about 2x faster on contemporary cores; do not hard-code the dedicated instruction.
- **Boxing workarounds for generic enum equality**: `a.Equals(b)` with `T : Enum` no longer boxes in .NET 11; drop `Unsafe.As<T,int>` hacks written only to avoid boxing.
- **Splitting a SIMD-backed struct into fields for math**: bitcast the whole struct to a vector instead; field-by-field code loses the in-register win.
- **Manual 128-bit reductions of 256/512-bit vectors**: call `Vector256.Sum` / `Vector512.Sum`; the JIT now reduces at full width.
- **Assuming AVX-512 masked forms are always better**: when the selector is already a vector, `BlendVariable` produces a shorter non-k-register sequence; let the JIT pick.
- **Turning on scalable `Vector<T>` for production speedups**: it remains experimental and off by default in .NET 11.

## Code Examples
```csharp
public struct Vector2Double(double x, double y)
{
    public double X = x;
    public double Y = y;

    public static Vector2Double operator +(Vector2Double left, Vector2Double right)
    {
        Vector128<double> simdLeft = Unsafe.BitCast<Vector2Double, Vector128<double>>(left);
        Vector128<double> simdRight = Unsafe.BitCast<Vector2Double, Vector128<double>>(right);
        return Unsafe.BitCast<Vector128<double>, Vector2Double>(simdLeft + simdRight);
    }
}

[MethodImpl(MethodImplOptions.NoInlining)]
private static Vector2Double Add(Vector2Double a, Vector2Double b, Vector2Double c) =>
    a + b + c;
```
- **What it demonstrates**: SIMD-backed user struct; .NET 11 keeps the intermediate in `xmm0` (52 B to 22 B), no stack round-trips.

```csharp
[MethodImpl(MethodImplOptions.NoInlining)]
private static bool EqualsGeneric<T>(T a, T b) where T : Enum => a.Equals(b);
```
- **What it demonstrates**: generic enum equality now compiles to an integer compare; .NET 10 boxed both operands and made a virtual call.

```csharp
private static int CountLessThanCore(Vector128<int> value, int limit) =>
    BitOperations.PopCount(
        Vector128.LessThan(value, Vector128.Create(limit))
            .ExtractMostSignificantBits());
```
- **What it demonstrates**: Arm64 mask-consumer recognition; becomes `cmgt` + `ushr` + `addv` instead of 11-instruction scalar-mask packing.

## Reference Tables

| Method | Runtime | Mean | Ratio | Allocated / Code |
| --- | --- | --- | --- | --- |
| CountOrdinal_Generic (enum Equals) | .NET 10.0 | 59.24 ns | 1.00 | 288 B |
| CountOrdinal_Generic (enum Equals) | .NET 11.0 | 10.01 ns | 0.17 | – |
| OrdinalIgnoreCase (256 chars) | .NET 10.0 | 27.794 ns | 1.00 | |
| OrdinalIgnoreCase (256 chars) | .NET 11.0 | 21.861 ns | 0.79 | |
| UInt32ToSingle (x86, no AVX-512) | .NET 10.0 | 4.752 ns | 1.00 | 37 B |
| UInt32ToSingle (x86, no AVX-512) | .NET 11.0 | 2.403 ns | 0.51 | 43 B |
| Vector128Dot | .NET 10.0 | 2.597 ns | 1.00 | 13 B |
| Vector128Dot | .NET 11.0 | 1.366 ns | 0.53 | 31 B |
| Vector512<byte> Multiply | .NET 10.0 | 3.752 ns | 1.00 | 114 B |
| Vector512<byte> Multiply | .NET 11.0 | 2.174 ns | 0.58 | 73 B |
| HalfToSingle | .NET 10.0 | 2.506 ns | 1.00 | 104 B |
| HalfToSingle | .NET 11.0 | 1.380 ns | 0.55 | 14 B |
| SingleToHalf | .NET 10.0 | 2.598 ns | 1.00 | 134 B |
| SingleToHalf | .NET 11.0 | 1.351 ns | 0.52 | 19 B |
| Stackalloc1024 (Arm64) | .NET 10.0 | 25.35 ns | 1.00 | |
| Stackalloc1024 (Arm64) | .NET 11.0 | 14.332 ns | 0.57 | |
| Stackalloc16384 (Arm64) | .NET 10.0 | 312.97 ns | 1.00 | |
| Stackalloc16384 (Arm64) | .NET 11.0 | 162.656 ns | 0.52 | |

Code-size-only wins (DisassemblyDiagnoser):

| Pattern | .NET 10 | .NET 11 |
| --- | --- | --- |
| `BlendVariable` all-ones mask (AVX-512) | 39 B | 23 B |
| `MaskAnd` (AND + blend folded) | 45 B, 8 B data | 39 B, 4 B data |
| `Vector256.Sum` | 63 B | 39 B |
| Wide constant prop (`TransformWhenKnown`) | 85 B | 59 B |
| `Sse41.BlendVariable` from vector selector | 29 B | 24 B |
| Arm64 `ands`/`ubfx`/drop `sxtw` | 28/24/24 B | 24/20/20 B |
| Arm64 negative-offset stores (`stp`) | 32 B | 24 B |

Measure with: `[DisassemblyDiagnoser]` for code size and asm diffs, `[MemoryDiagnoser]` for boxing, `dotnet run -c Release -f net10.0 --filter "*" --runtimes net10.0 net11.0`. Gate ISA-specific benchmarks with `if (!Avx512F.IsSupported) throw new PlatformNotSupportedException();` in `[GlobalSetup]`; disable ISAs with `DOTNET_EnableAVX512=0`.

## Worked Example
`Avx512F.BlendVariable(Vector512.Create(_n), _values, Vector512.Create(-1))`

- .NET 10: broadcast `_n` into `zmm0` (`vpbroadcastd`), load the all-ones mask into `k1` (`kmovq`), blend (`vpblendmd zmm0 {k1}, zmm0, [rcx+48]`). Three instructions, 39 bytes.
- .NET 11 (`#123146`): an all-ones mask always selects the second input, so the blend is a move. Output is one `vmovups zmm0, [rcx+48]`. The first argument is never built and the mask is never loaded. 23 bytes.
- Lesson: constant-mask `ConditionalSelect`/`BlendVariable` in generic or inlined code now costs nothing when the mask is trivially known. Write the general form and let inlining plus constant folding specialize it.

## Key Takeaways
1. Write portable `Vector128/256/512` code first; .NET 11 picks broadcast, masked, blend, or APX forms per CPU. Drop to `Avx512F`/`AdvSimd` only for algorithms that need a specific instruction.
2. Replace hand-rolled shuffle/zip/reverse intrinsics with the new portable lane APIs (`#129627`).
3. Generic `T : Enum` equality and `IBinaryNumber<T>.Log2` are now intrinsic: remove boxing workarounds.
4. SIMD-backed structs via `Unsafe.BitCast` stay in registers in .NET 11; this is now a viable design for numeric value types.
5. Use `Vector128.Dot`, `Vector256.Sum`, `(Half)` casts, and `ExtractMostSignificantBits` consumers directly; each got 1.5-2x faster or much smaller.
6. Scalable `Vector<T>` on SVE is still experimental and off by default. Do not plan production gains on it.
7. Verify with `[DisassemblyDiagnoser]` on the target hardware; many wins show only as code size, and many need AVX-512, AVX2, or Arm64.

## Connects To
- **Ch 1**: BenchmarkDotNet `--runtimes net10.0 net11.0`, `DisassemblyDiagnoser`, ISA gating.
- **Ch 2**: inlining and devirtualization expose constant masks and enum types these folds rely on.
- **Ch 4**: bounds-check removal pairs with vector loops.
- **Ch 5**: assertion/constant propagation, extended here to `Vector256/512`.
- **Ch 7**: register allocation and cost model interplay (FMA operand freedom, APX registers).
- **Ch 9**: `Half`, `Log2`, generic math numerics.
- **Ch 11 / Ch 12**: OrdinalIgnoreCase and span searches use these generic vector helpers.
- **Ch 19**: `Unsafe.BitCast` and unsafe-code guidance.
- **System.Runtime.Intrinsics**: https://learn.microsoft.com/dotnet/api/system.runtime.intrinsics

## Key PRs
- `dotnet/runtime#117700` — smallest-element embedded broadcast for VNNI/bitwise constants; enables merged masking.
- `dotnet/runtime#123146` — consistent blend simplification (all-ones, zero input, constant masks).
- `dotnet/runtime#122779` — `Enum.Equals` in generic context folded to integer compare (no boxing).
- `dotnet/runtime#127329` / `#127402` — full-width `Vector256/512.Sum`; constant propagation for wide vectors.
- `dotnet/runtime#129627` — portable lane-sequence, concat, zip/unzip, reverse APIs plus intrinsification.
- `dotnet/runtime#128013` / `#129563` — keep SIMD and bitcast-to-SIMD struct locals unpromoted.
- `dotnet/runtime#125666` — dot product via multiply + permute reduction (~2x).
- `dotnet/runtime#126348` — byte vector multiply via even/odd split.
- `dotnet/runtime#127536` — complete APX support.
- `dotnet/runtime#129688` — Arm64 `ExtractMostSignificantBits` consumer recognition.
