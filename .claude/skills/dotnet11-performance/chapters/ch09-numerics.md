# Chapter 9: Numerics
<!-- source: performance-improvements-in-net-11.md lines 4185-4763 -->

## Core Idea
.NET 11 widens arbitrary-precision arithmetic to native-width (64-bit) limbs in both the public `BigInteger` and the internal `Number.BigInteger` that backs float parsing/formatting, and adds SIMD/intrinsic paths across `TensorPrimitives`, `Matrix4x4`, `Half`, and `Math.BigMul`. Most wins are free on upgrade: no code changes needed.

## Frameworks Introduced
- **Native-width limbs (`uint` → `nuint`)**: `BigInteger` stores its magnitude in 64-bit pieces on 64-bit hosts.
  - When it applies: any `BigInteger` arithmetic, shift, parse, or format on x64/Arm64. 32-bit hosts see no change.
  - How: a 64-bit op costs about the same as a 32-bit op, so each step handles twice the bits. Also adds Montgomery multiplication and sliding-window exponentiation in `ModPow`, fused bitwise steps, more intrinsics, unrolling, and caching. Builds on earlier work: faster huge-value-to-decimal conversion, Toom-Cook multiplication for large operands, faster shifts/rotations.
  - Limits: gains are about 2x for arithmetic. The huge ~17x win is specific to `ToString` of very large values.
- **Same limbs for float text conversion**: internal `Number.BigInteger` gets native-width limbs too.
  - When it applies: `double.Parse` of very long decimal input; formatting with many requested digits (e.g. `"G99"`); rounding.
  - How: less per-limb work once the value overflows the normal mantissa.
- **UTF-8 parse/format for `BigInteger` and `Complex`**: direct `IUtf8SpanParsable`/`IUtf8SpanFormattable`-style APIs. They share the generic numeric machinery used for UTF-16.
  - When it applies: protocol or storage text that is already UTF-8 bytes.
  - How: no temporary `string` decode before parse, no char-format-then-encode after.
- **BigInteger-to-float fast path**: casts `(double)`/`(float)` detect values that fit in 64 bits and use native hardware integer conversion.
  - Limits: large values still take the general path (`LargeToDouble` about 1.0x).
- **`X86Base.X64.BigMul` intrinsic**: exposes x64 `mul`/`imul` that return both 64-bit halves of a 128-bit product.
  - How: `Math.BigMul(long,long,out long)` / `(ulong,ulong,out ulong)` map to one instruction, with both halves in registers. Signed code shrinks from 65 B to 12 B.
- **"Establish exact span length once"**: slice or check a span to its fixed length up front, so the JIT drops later bounds checks. Applied in `Decimal`, `Guid`, and `IPAddress` parsing.
- **Vectorized `TensorPrimitives` kernels**: `Asin` uses a vector polynomial approximation with special handling near ±1. `BitIncrement`/`BitDecrement` use vector masks and conditional select (the `Half` path works on raw `ushort` bits). `Round(..., digits: 0)` no longer does a second full-span pass.
- **`Half` comparison rework**: handle NaN and ±0 once, then remap bits so they compare directly. On x64 with AVX2, `CompareTo`, `<`, and `<=` convert to `float` in hardware. Equality stays bit-based.
- **`Random` micro-fixes**: `Shuffle` drops a redundant length copy and the self-swap check, an unpredictable branch on every iteration. `InternalSample` is marked `NoInlining` to keep its branch-free (cmov) form, because the JIT cannot if-convert inside loops yet.
- **`Guid.NewGuid` on Linux**: uses the `getrandom()` syscall, not reads from `/dev/urandom` via a file descriptor.

## Key Concepts
- **Limb**: one fixed-size word of a `BigInteger`'s backing array. It is now `nuint`.
- **Toom-Cook multiplication**: splits operands into chunks and combines smaller products. It beats schoolbook multiplication once operands are large.
- **Burnikel-Ziegler**: recursive division used above a size threshold. Both below- and above-threshold division get faster.
- **Montgomery multiplication**: modular multiply without trial division. It speeds up `BigInteger.ModPow`.
- **Sliding-window exponentiation**: processes several exponent bits per step in `ModPow`.
- **If-conversion**: the JIT turns a branch into a conditional move. It is not done inside loops yet.
- **Subnormal formatting**: formatting tiny values such as `double.Epsilon` with many digits needs big-integer math.
- **`TensorPrimitives`**: span-wide numeric kernels in `System.Numerics.Tensors`, a NuGet package that versions with the TFM.

## Mental Models
- Think of `BigInteger` in .NET 11 as "half the loop iterations" on 64-bit: expect about 0.5x time for multiply, divide, and shift, and about 0.43x for parse.
- Use `TensorPrimitives.X(span, dest)` instead of a `for` loop that calls `Math.X` per element. Each release adds more vectorized kernels, and you inherit them for free.
- Use `Math.BigMul` for 64x64→128 products, such as hashing, fixed-point math, and modular reduction. It is now a single instruction on x64.
- Treat `BigInteger` → `double` as cheap only when the value fits in 64 bits.

## Anti-patterns
- **Hand-rolled 128-bit multiply via `UInt128` or manual hi/lo splitting**: `Math.BigMul` is now the intrinsic. Your version is likely slower.
- **`Encoding.UTF8.GetString(bytes)` then `BigInteger.Parse`**: use the new UTF-8 overloads. The transcode is pure overhead.
- **Per-element `MathF.Asin` / `BitIncrement` loops over arrays**: `TensorPrimitives` is 3-7x faster now.
- **Avoiding `Random.Shuffle` for a hand-written Fisher-Yates "for speed"**: the built-in no longer pays the self-swap branch.
- **Defensive self-swap checks (`if (i != j)`) in your own shuffle or swap loops**: the self-swap is harmless and rare. The check adds an unpredictable branch on every iteration.

## Code Examples
```csharp
[DisassemblyDiagnoser, HideColumns("Job", "Error", "StdDev", "Median", "RatioSD")]
public class Benchmarks
{
    private readonly long _signedLeft = 0x1234_5678_9ABC_DEF;
    private readonly long _signedRight = 0x0FED_CBA9_8765_432;

    [Benchmark]
    public long Signed()
    {
        long high = Math.BigMul(_signedLeft, _signedRight, out long low);
        return high ^ low;
    }
}
```
- **What it demonstrates**: `Math.BigMul` now lowers to one `imul`, with both halves in registers. Code size goes from 65 B to 12 B. `DisassemblyDiagnoser` shows the difference.

```csharp
[Benchmark]
public void BitIncrementHalf() => TensorPrimitives.BitIncrement(_halves, _halfDestination);
// Setup mixes 0, -0, +Inf, -Inf, NaN and normal values to exercise the edge-case masks
```
- **What it demonstrates**: span kernels vectorize even IEEE edge-case logic. The `Half` path works on raw bits, with no `float` round-trip. Time drops to 0.15x.

## Reference Tables
BigInteger (x64, Limbs=64 unless noted):

| Method | .NET 10 | .NET 11 | Ratio |
| --- | --- | --- | --- |
| Divide (below B-Z threshold) | 2,954.3 ns | 1,493.8 ns | 0.51 |
| Divide (above B-Z threshold) | 10,766.7 ns | 6,303.4 ns | 0.59 |
| Multiply (64 limbs) | 2,359.5 ns | 1,328.2 ns | 0.56 |
| Multiply (512 limbs) | 68,063.6 ns | 35,443.5 ns | 0.52 |
| ShiftLeft (512 limbs) | 673.0 ns | 309.4 ns | 0.46 |
| Parse 100,000 digits | 9,111,926.1 ns | 3,899,478.0 ns | 0.43 |
| ToString 100,000 digits | 135,894,135.4 ns | 7,868,359.3 ns | 0.058 |

Other headline wins:

| Method | .NET 10 | .NET 11 | Ratio |
| --- | --- | --- | --- |
| `(float)` small BigInteger | 3.548 ns | 1.764 ns | 0.50 |
| `double.Parse` "0." + 768 ones | 8.592 μs | 3.569 μs | 0.42 |
| `double.Epsilon.ToString("G99")` | 6.884 μs | 1.237 μs | 0.18 |
| `Matrix4x4.GetDeterminant` (SSE) | 3.836 ns | 2.645 ns | 0.69 |
| `TensorPrimitives.Asin` float[4096] | 33.72 μs | 8.240 μs | 0.24 |
| `TensorPrimitives.BitIncrement` float | 4.223 μs | 1,071.1 ns | 0.25 |
| `TensorPrimitives.BitIncrement` Half | 3.918 μs | 573.6 ns | 0.15 |
| `TensorPrimitives.Round` digits=0 | 882.7 ns | 205.5 ns | 0.23 |
| `Half.CompareTo` x4096 (AVX2) | 9.340 μs | 5.745 μs | 0.62 |
| `Math.BigMul` signed | 2.210 ns | 1.344 ns | 0.61 |
| `Guid.TryParseExact("D")` | 15.94 ns | 12.60 ns | 0.79 |
| `Random.Shuffle` int[16] | 138.9 ns | 89.34 ns | 0.64 |
| `Random.Next` x1024 | 5.954 μs | 3.275 μs | 0.55 |

## Worked Example
`Random.Next()` in a 1024-iteration loop:
- **.NET 10**: `InternalSample` gets inlined into the caller's loop. The JIT's if-conversion skips loops, so the hard-to-predict condition stays a real branch. Mispredicts dominate: 5.954 μs.
- **.NET 11** (`dotnet/runtime#131714`): `InternalSample` is `[MethodImpl(MethodImplOptions.NoInlining)]`. Outside the loop the JIT if-converts it to conditional instructions. The call overhead is smaller than the mispredict cost: 3.275 μs (0.55x).
- **Lesson**: inlining is not always a win. If a hot helper has an unpredictable condition and gets inlined into a loop, check the disassembly for a branch vs `cmov`. This is a stopgap until the JIT supports if-conversion in loops.

## Key Takeaways
1. Upgrade alone roughly halves `BigInteger` arithmetic cost on 64-bit and makes giant `ToString` about 17x faster. Retest any custom bignum code against it before keeping it.
2. Parse and format `BigInteger`/`Complex` straight from or to UTF-8 bytes with the new APIs. Do not transcode.
3. Prefer `TensorPrimitives` over manual element loops. Run separate per-TFM benchmarks, because the package version follows the TFM.
4. Use `Math.BigMul` for full 128-bit products on x64. Verify with `[DisassemblyDiagnoser]`.
5. In your own fixed-format parsers, slice the span to its exact expected length once, so the JIT drops later bounds checks (see Ch 4).
6. On Linux, `Guid.NewGuid()` no longer pays file-descriptor I/O. Do not cache or pool GUIDs to work around it.
7. For `Half`-heavy code on x64 with AVX2, comparisons are now cheaper via hardware `float` conversion.

## Connects To
- **Ch 4 (bounds checks)**: the "establish exact length once" pattern used in `Guid`, `Decimal`, and `IPAddress`.
- **Ch 6 (vectorization/intrinsics)**: `X86Base.X64.BigMul`, SSE `Matrix4x4`, `TensorPrimitives` mask/select kernels.
- **Ch 7 (regalloc/JIT)**: if-conversion limits inside loops, which motivate the `Random` `NoInlining` fix.
- **Ch 11 (strings/spans)**: UTF-8-native parse/format to avoid transcoding.
- **Ch 18 (cryptography)**: `BigInteger.ModPow` (Montgomery, sliding window), `getrandom()` entropy.
- **Ch 1 (benchmarking)**: run `TensorPrimitives` benchmarks once per TFM, not with `--runtimes`.

## Key PRs
- `dotnet/runtime#125799`: `BigInteger` limbs `uint`→`nuint`, Montgomery/sliding-window `ModPow`, intrinsics, unrolling.
- `dotnet/runtime#112178`, `#112876`, `#113005`: faster huge decimal `ToString`, Toom-Cook multiply, faster shifts/rotates.
- `dotnet/runtime#117745`: UTF-8 parsing/formatting for `BigInteger` and `Complex`.
- `dotnet/runtime#130721`: `BigInteger`→`double`/`float` fast path for 64-bit-fitting values.
- `dotnet/runtime#132577`: native-width limbs in internal `Number.BigInteger` (float parse/format).
- `dotnet/runtime#123954`: SSE `Matrix4x4.GetDeterminant`.
- `dotnet/runtime#126052`, `#123610`, `#123754`, `#124280`: `TensorPrimitives` Asin, BitIncrement/Decrement (float/double, Half), Round early return.
- `dotnet/runtime#131297`: `Half` comparison rework.
- `dotnet/runtime#117261`: `X86Base.X64.BigMul` intrinsic behind `Math.BigMul`.
- `dotnet/runtime#119254`, `#123540`, `#119890`, `#131714`: span-length bounds-check removal, `getrandom()` for `NewGuid`, `Shuffle` cleanup, `Random` `NoInlining`.
