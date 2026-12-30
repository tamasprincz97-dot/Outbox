# Chapter 8: Reflection, Primitives and Numerics
<!-- source: performance-improvements-in-net-10.md lines 3482-4207 -->

## Core Idea
.NET 10 closes the last gaps that forced reflection for private/cross-assembly access (`[UnsafeAccessorType]`), makes UTF-8 a first-class parse input for `Guid`/`Version`, and turns `TensorPrimitives` into a broad, vectorized numeric toolkit (70+ new ops, `int`/`nint`/`Half` vectorization) — so hand-written numeric loops and transcode-then-parse code are now usually the slower option.

## Frameworks Introduced
- **`[UnsafeAccessor]` + `[UnsafeAccessorType]`** (dotnet/runtime#114881)
  - When it applies: you need a non-public member whose signature mentions types you cannot reference, or a static member (where the declaring type cannot be inferred from a `this` parameter).
  - How: type the parameter/return as `object` and annotate it with `[UnsafeAccessorType("Fully.Qualified.TypeName, Assembly")]`; the runtime binds the extern stub to the real member as if called directly.
  - Limits: still name-based and unchecked at compile time — a rename in the target breaks at run time.
  - .NET itself now uses it (dotnet/runtime#115583) instead of cross-library reflection, e.g. `System.Security.Cryptography` reaching into `System.Net.Http` to download OCSP data.
- **UTF-8 parsing via `IUtf8SpanParsable`**: `Guid` (dotnet/runtime#105654), `Version`, `char`, `Rune` implement it.
  - When it applies: input is already UTF-8 bytes (HTTP headers, JSON, Kafka/Redis payloads).
  - How: `Guid.Parse(ReadOnlySpan<byte>)` / `TryParse` — no UTF-16 transcode; faster than `Utf8Parser.TryParse`.
  - Limits: `Utf8Parser.TryParse` remains the choice when the value is only a prefix of a larger buffer (it reports bytes consumed). `char`/`Rune` gain consistency, not speed.
- **Bulk sampling with rejection sampling in `GetItems`** (dotnet/runtime#107988)
  - When it applies: `Random.GetItems` / `RandomNumberGenerator.GetItems` with a non-power-of-2 choice count ≤ 256.
  - How: .NET 9 only batched bytes for power-of-2 counts (mask each byte). .NET 10 batches bytes for any count and re-draws bytes that fall outside the unbiased range.
- **Shared operator-parameterized vector kernels in `TensorPrimitives`** (dotnet/runtime#112933)
  - How: each op is a tiny `readonly struct` implementing `IUnaryOperator<T,T>` with scalar + `Vector128/256/512` `Invoke`; ~60 methods share one `InvokeSpanIntoSpan` workhorse.
  - New ops include `StdDev`, `Average`, `Clamp`, `DivRem`, `IsNaN`, `IsPow2`, `Remainder` (70+ overloads).
- **SIMD emulation for types without hardware support**
  - `int` division: convert to `double`, divide, convert back (dotnet/runtime#111505).
  - `nint`/`nuint`: treated as `int`/`long` per bitness for `Divide`, `Sign`, `ConvertToInteger` (dotnet/runtime#116945).
  - `Half`: reinterpret `Span<Half>` as `Span<short>`, vector-convert to `float`, compute, vector-convert back — ~60 ops (dotnet/runtime#116898, #116934).
- **C# 14 user-defined compound operators on tensors** (dotnet/runtime#117997)
  - When it applies: `t1 += t2` on `Tensor<T>` / `TensorSpan<T>`.
  - How: a type-defined `+=` mutates the target in place instead of lowering to `t1 = t1 + t2` (a new, possibly huge, allocation per step). Shipped as C# 14 extension operators.

## Key Concepts
- **`UnsafeAccessorKind`**: selects the target kind (`Field`, `Method`, `StaticMethod`, `Constructor`, …) the extern stub binds to.
- **`IUtf8SpanParsable<T>`**: generic-math interface for parsing from `ReadOnlySpan<byte>`; enables generic UTF-8 parse routines.
- **Rejection sampling**: draw a random value; if it is outside the range that maps uniformly onto the choice set, discard and draw again — unbiased, batchable.
- **`TensorPrimitives`**: span-based, vectorized numeric routines in the `System.Numerics.Tensors` package (sum, softmax, cosine similarity, conversions, …).
- **`Tensor<T>` / `TensorSpan<T>` / `ReadOnlyTensorSpan<T>` / `ITensor<,>`**: tensor types now stable in .NET 10, built on `TensorPrimitives`.
- **User-defined compound assignment (C# 14)**: an instance `operator +=` a type can declare so `a += b` updates `a` rather than allocating `a + b`.
- **`Half`**: 16-bit float with no SIMD support; scalar ops convert to `float` internally.
- **`DivRem` intrinsic (x86)**: used by `UInt128` division when the divisor fits in a `ulong` (dotnet/runtime#99747).

## Mental Models
- Use `[UnsafeAccessor]` when you would otherwise cache a `FieldInfo`/`MethodInfo` for a private member: ~3.6× faster than `FieldInfo.GetValue`, no boxing, AOT/trim-friendly.
- Think of `TensorPrimitives` as "LINQ for numeric spans, but vectorized": if your loop is element-wise math over `float`/`double`/`int`/`Half` spans, a `TensorPrimitives` call probably exists and beats it by 10×+.
- Use the UTF-8 `Parse` overloads whenever the bytes came off the wire; transcoding to `string`/`char` first is pure overhead.
- Think of `+=` on large tensors as "in-place" only in .NET 10 + C# 14; on older stacks it allocates every time.

## Anti-patterns
- **Reflection (`GetField(...).GetValue`) for known private members**: replace with `[UnsafeAccessor]`; use `[UnsafeAccessorType]` when the signature involves inaccessible types.
- **Transcoding UTF-8 → UTF-16 to parse a `Guid`/`Version`**: 33% / 23% slower than direct UTF-8 parse.
- **Hand-written element-wise numeric loops**: a manual `dest[i] = src[i] - 1f` loop is ~13× slower than `TensorPrimitives.Decrement`.
- **Computing `exp` twice in softmax**: compute once, cache in destination, then divide — the library now does this; do the same in custom kernels.
- **Assuming `RandomNumberGenerator.GetItems` is too slow for token generation**: it dropped from 23 µs to 0.85 µs for 30 Base58 chars.
- **`t = t + x` in a tensor loop**: allocates a full tensor per iteration; use `+=`.

## Code Examples
```csharp
private static class Accessors<T>
{
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_items")]
    public static extern ref T[] GetItems(List<T> list);
}

public int[] WithReflection() => (int[])_itemsField.GetValue(_list)!;   // 2.64 ns
public int[] WithUnsafeAccessor() => Accessors<int>.GetItems(_list);     // 0.73 ns
```
- **What it demonstrates**: generic `[UnsafeAccessor]` replacing cached-`FieldInfo` reflection. For parameters of inaccessible types in .NET 10, declare them `object` and add `[UnsafeAccessorType("Ns.Type, Asm")]`.

```csharp
private readonly struct DecrementOperator<T> : IUnaryOperator<T, T> where T : IDecrementOperators<T>
{
    public static bool Vectorizable => true;
    public static T Invoke(T x) => --x;
    public static Vector128<T> Invoke(Vector128<T> x) => x - Vector128<T>.One;
    public static Vector256<T> Invoke(Vector256<T> x) => x - Vector256<T>.One;
    public static Vector512<T> Invoke(Vector512<T> x) => x - Vector512<T>.One;
}
```
- **What it demonstrates**: the pattern for writing your own vector kernels — static-abstract operator struct with scalar + 3 vector widths, plugged into one generic loop.

```csharp
// C# 14 user-defined compound operator (instance method, returns void)
public class C
{
    public int Value;
    public static C operator +(C left, C right) => new() { Value = left.Value + right.Value };
    public void operator +=(C other) => Value += other.Value;
}
```
- **What it demonstrates**: how `+=` avoids allocating a new instance. (The source snippet shows a `static` form with an undefined `left`; the shipped C# 14 syntax is the instance form above.)

## Reference Tables
| Area | Benchmark | .NET 9 | .NET 10 | Ratio |
| --- | --- | --- | --- | --- |
| Reflection | `ActivatorUtilities.CreateFactory` invoke | 8.136 ns | 6.676 ns | 0.82 |
| Reflection | `TypeName.Parse(...).FullName` | 5.930 µs / 12.25 KB | 4.305 µs / 5.75 KB | 0.73 |
| DateTime | `DateTimeOffset + TimeSpan.FromDays(1)` | 6.012 ns | 1.029 ns | 0.17 |
| Guid | `TryFormat(..., "X")` | 3.0584 ns | 0.7873 ns | 0.26 |
| Random | `Random.Shared.GetItems` (58 choices, 30) | 144.42 ns | 73.68 ns | 0.51 |
| Random | `RandomNumberGenerator.GetItems` (58, 30) | 23,179.73 ns | 853.47 ns | 0.04 |
| decimal | divide | 27.09 ns | 23.68 ns | 0.87 |
| UInt128 | divide (divisor fits `ulong`) | 27.3112 ns | 0.5522 ns | 0.02 |
| BigInteger | `TryWriteBytes` (non-negative) | 27.814 ns | 5.743 ns | 0.21 |
| BigInteger | `Parse(int.MinValue string)` | 80.54 ns / 32 B | 71.59 ns / 0 B | 0.89 |
| Tensors | `SoftMax` (1000 floats) | 1,047.9 ns | 649.8 ns | 0.62 |
| Tensors | `Divide` (1000 ints) | 1,293.9 ns | 458.4 ns | 0.35 |
| Tensors | `ConvertTruncating` float→int | 933.86 ns | 41.99 ns | 0.04 |
| Tensors | `LeadingZeroCount` bytes (AVX512) | 401.60 ns | 12.33 ns | 0.03 |
| Tensors | `Add` (1000 `Half`) | 5,984.3 ns | 481.7 ns | 0.08 |

Same-runtime (.NET 10) comparisons:

| Method | Mean | Ratio |
| --- | --- | --- |
| Reflection `FieldInfo.GetValue` | 2.6397 ns | — |
| `[UnsafeAccessor]` | 0.7300 ns | — |
| Guid: transcode then `Parse(char span)` | 24.72 ns | 1.00 |
| Guid: `Utf8Parser.TryParse` | 19.34 ns | 0.78 |
| Guid: `Guid.Parse(byte span)` | 16.47 ns | 0.67 |
| Version: transcode then parse | 46.48 ns | 1.00 |
| Version: `Version.Parse(byte span)` | 35.75 ns | 0.77 |
| Manual `dest[i] = src[i] - 1f` (1000) | 288.80 ns | 1.00 |
| `TensorPrimitives.Decrement` | 22.46 ns | 0.08 |

## Worked Example
**Random token generation (sampling with replacement).**
```csharp
private const string Base58 = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
public char[] WithRandomNumberGenerator() => RandomNumberGenerator.GetItems<char>(Base58, 30);
```
- .NET 9: 58 is not a power of 2, so the fast path (bulk bytes + mask, power-of-2 counts ≤ 256 only) was skipped. Each of the 30 elements required its own call into the OS CSPRNG for an `int`: 23,179.73 ns.
- .NET 10: one bulk byte request; each byte is accepted if it lands in the unbiased range, otherwise rejected and a new byte drawn. That cuts trips to the randomness source from N to about 1: 853.47 ns (0.04×). `Random.Shared.GetItems` gains 2× through the same change.
- Takeaway: crypto-random IDs/codes from arbitrary alphabets no longer need hand-rolled byte buffers. Use `GetItems`, or the new `Random.GetString` / `Random.GetHexString` (dotnet/runtime#112162) for non-secure cases.

## Key Takeaways
1. Replace cached-reflection access to private members with `[UnsafeAccessor]`. When parameter types are inaccessible or the target is static, add `[UnsafeAccessorType]` (new in .NET 10).
2. Parse `Guid` and `Version` straight from UTF-8 bytes. Stop transcoding, and prefer it over `Utf8Parser` unless you need prefix parsing.
3. Delete hand-rolled numeric span loops. `TensorPrimitives` now covers 70+ more ops and vectorizes `int` division, `nint`, `float→int` truncation and `Half`.
4. Get `DateTimeOffset` arithmetic, `UInt128` division, `BigInteger.TryWriteBytes` and `Guid` "X" formatting speedups for free: just retarget to .NET 10.
5. Use `RandomNumberGenerator.GetItems` for secure tokens over arbitrary alphabets. It is now ~27× faster for non-power-of-2 sets.
6. For large tensors, use `+=` and similar compound operators (C# 14 + .NET 10) to mutate in place and avoid per-op allocations.

## Connects To
- **Ch 2 (JIT deabstraction)**: the static-abstract operator structs in `TensorPrimitives` rely on the JIT devirtualizing/inlining generic struct calls.
- **Ch 6 (ISA / misc)**: AVX512 paths (`PermuteVar16x8x2` in `LeadingZeroCount`) and x86 `DivRem` intrinsics.
- **Ch 7 (Native AOT)**: `[UnsafeAccessor]` is the trim/AOT-safe replacement for reflection.
- **Ch 12 (SearchValues/MemoryExtensions)**: same "use the vectorized library primitive instead of a loop" theme for text.
- **Ch 13 (JSON/crypto)**: UTF-8-first parsing pairs with `Utf8JsonReader`; `RandomNumberGenerator` lives in crypto.
- **`UnsafeAccessorAttribute`**: https://learn.microsoft.com/dotnet/api/system.runtime.compilerservices.unsafeaccessorattribute
- **`TensorPrimitives`**: https://learn.microsoft.com/dotnet/api/system.numerics.tensors.tensorprimitives

## Key PRs
- `dotnet/runtime#114881`: `[UnsafeAccessorType]` for inaccessible/static targets.
- `dotnet/runtime#115583`: replaces most cross-library reflection in .NET with `[UnsafeAccessor]`.
- `dotnet/runtime#105654`: `Guid` implements `IUtf8SpanParsable` (UTF-8 `Parse`/`TryParse`).
- `dotnet/runtime#107988`: `GetItems` bulk + rejection sampling for non-power-of-2 counts.
- `dotnet/runtime#99747`: `UInt128` division via x86 `DivRem`.
- `dotnet/runtime#112933`: 70+ new `TensorPrimitives` overloads on shared vector kernels.
- `dotnet/runtime#111505`: vectorized `int` division (emulated via `double`).
- `dotnet/runtime#116898`, `dotnet/runtime#116934`: `Half` vectorization for ~60 ops.
- `dotnet/runtime#117997`: tensor compound operators (C# 14 extension operators).
- `dotnet/runtime#111112`: `DateTime`/`DateTimeOffset` initialization micro-opts.
