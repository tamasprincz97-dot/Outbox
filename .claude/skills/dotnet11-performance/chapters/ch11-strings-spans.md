# Chapter 11: Strings and Spans
<!-- source: performance-improvements-in-net-11.md lines 4869-5140 -->

## Core Idea
.NET 11 removes per-element fallbacks from text hot paths: UTF-16↔UTF-8 transcoding on Arm64, Base64 with line breaks, and in-place Base64 decode. It also keeps fast-path checks cheap and does the expensive work, such as finding the exact lane, only after a cheap test hits. The C# compiler now lowers `span[start..]` straight to `Slice(start)`.

## Frameworks Introduced
- **Vector-wide UTF-16→UTF-8 counting (Arm64)**: surrogate-pair validation and byte counting now use vector ops. Before, every vector with a surrogate fell back to per-element work.
  - When it applies: `Encoding.UTF8.GetByteCount`/`GetBytes` on surrogate-heavy text (emoji, CJK Ext-B).
  - How: most x86 and Arm64 code paths are unified. Small platform-specific helpers stay where the instruction sets differ.
- **Cheap test first, exact position later (Arm64 UTF-8 decode)**: the vector loop first runs an any-lane-non-ASCII test. It computes the lane index only when that test hits.
  - When it applies: `Encoding.UTF8.GetCharCount`/`GetChars` on mostly-ASCII input. The all-ASCII fast path no longer pays the index calculation.
- **Vectorized Base64 with `InsertLineBreaks`**: `Convert.ToBase64String(bytes, Base64FormattingOptions.InsertLineBreaks)` runs the span-based vector encoder per 76-char line and emits `\r\n` between lines. Before, this was a separate scalar path.
- **Vectorized in-place Base64 decode**: `Base64.DecodeFromUtf8InPlace` reuses the AVX-512/AVX2/AdvSimd/SSSE3 decode helpers.
  - Why safe: 4 bytes read become 3 bytes written, so the write cursor always trails the read cursor. Each vector store, including its zero-padded overshoot, ends at or before the next load.
- **Normalize slice lengths for the JIT**: in `CommonPrefixLength`, shorten the second span if needed, then always slice the first span to the second's length. The JIT then sees one explicit length relationship whichever input was longer.
- **Contiguous-storage detection in `string.Concat(IEnumerable<string?>)`**: a `string[]` or `List<string?>` passed as `IEnumerable` goes to the span-based implementation. No enumerator, no growing builder.
- **Lock-free `CodePagesEncodingProvider` caches**: reader-writer locks are replaced by `ConcurrentDictionary`. Warmed-up `Encoding.GetEncoding(string)` lookups no longer take the reader lock.
- **Roslyn range lowering** (`dotnet/roslyn#82729`): `span[start..]` now emits `Slice(start)`, not `Slice(start, span.Length - start)`. The IL for the method shrinks from 21 bytes to 9.

## Key Concepts
- **Surrogate pair**: two UTF-16 code units that encode one supplementary code point. Both must be validated and paired when transcoding.
- **Supplementary character**: a code point above U+FFFF (e.g. emoji). It becomes 4 UTF-8 bytes.
- **Fast-path test vs position calculation**: "is any lane non-ASCII?" is one cheap reduction. "Which lane?" needs mask extraction plus a trailing-zero count.
- **MIME line length**: Base64 lines wrap at 76 chars with `\r\n`. This is what `InsertLineBreaks` produces.
- **In-place decoding**: output overwrites the input buffer. It is valid only when writes never overtake reads.
- **Common prefix length**: the number of leading elements two spans share ("hello" vs "help" = 3).
- **Range lowering**: how C# translates `x[a..b]` into `Slice` calls.

## Mental Models
- Think "test cheap, locate rarely": in vector loops, do the exact-index work only on the rare hit. Use this same structure in your own `Vector128`/`Vector256` code (Ch 6).
- Use `string.Concat(IEnumerable<string?>)` freely when the runtime type is `string[]` or `List<string>`: it is now about as fast as passing the span.
- Prefer `span[start..]` over `span.Slice(start, span.Length - start)` in your code. Both now compile to the ideal form, but the range syntax is clearer.
- Use `Base64.DecodeFromUtf8InPlace` when you own the UTF-8 buffer and want zero extra allocation. It is now as fast as the out-of-place decode.

## Anti-patterns
- **Avoiding `InsertLineBreaks` and hand-inserting `\r\n` after `Convert.ToBase64String`**: the built-in option is vectorized now (0.35-0.39x).
- **Copying into a separate buffer to get the vectorized decode**: in-place decode is vectorized now (0.21x).
- **Materializing `IEnumerable<string>` to a span by hand before `string.Concat`**: unnecessary for arrays and lists.
- **Writing `Slice(start, span.Length - start)` "for perf"**: the compiler emits `Slice(start)` for `[start..]`.
- **Assuming Arm64 UTF-8 transcoding of emoji-heavy text is slow**: the per-element fallback is gone.
- **Calling `Encoding.GetEncoding(name)` once and stashing it to dodge lock costs**: caching is still fine, but warm lookups are lock-free now.

## Code Examples
```csharp
[HideColumns("Job", "Error", "StdDev", "Median", "RatioSD")]
public class Benchmarks
{
    private readonly byte[] _encoded = Encoding.ASCII.GetBytes(Convert.ToBase64String(new byte[16_384]));
    private byte[] _buffer = [];

    [IterationSetup]
    public void Setup() => _buffer = (byte[])_encoded.Clone();

    [Benchmark]
    public OperationStatus Decode() => Base64.DecodeFromUtf8InPlace(_buffer, out _);
}
```
- **What it demonstrates**: in-place decode destroys its input. Use `[IterationSetup]` to restore the buffer before each iteration. The measured time is then the decode alone.

```diff
; Platform-independent IL for: Span<char> M(Span<char> span, int start) => span[start..];
-// Before: 21 bytes
+// After: 9 bytes
-.locals init ([0] System.Span<char>&, [1] int32)
 ldarga.s span
 ldarg.1
-call instance System.Span<char> System.Span<char>::Slice(int32, int32)
+call instance System.Span<char> System.Span<char>::Slice(int32)
 ret
```
- **What it demonstrates**: a compiler-level fix that helps every `[start..]` everywhere, with no JIT pattern-matching needed. (Trimmed: the removed locals, `get_Length` call, and `sub` are omitted.)

## Reference Tables
| Method | Arch/param | .NET 10 | .NET 11 | Ratio | Allocated |
| --- | --- | --- | --- | --- | --- |
| `UTF8.GetByteCount` (surrogate every other char, 4096) | Arm64 | 2.994 μs | 856.8 ns | 0.29 | |
| `UTF8.GetCharCount` (16 KB ASCII) | Arm64 | 443.5 ns | 210.6 ns | 0.47 | |
| `ToBase64String(InsertLineBreaks)` | 57 B | 60.95 ns | 23.91 ns | 0.39 | |
| `ToBase64String(InsertLineBreaks)` | 570 B | 560.66 ns | 194.99 ns | 0.35 | |
| `Base64.DecodeFromUtf8InPlace` | 16 KB | 10.70 μs | 2.256 μs | 0.21 | |
| `CommonPrefixLength` shorter-first | 64 vs 128 | 45.16 ns | 25.43 ns | 0.56 | |
| `CommonPrefixLength` longer-first | 128 vs 64 | 26.40 ns | 26.31 ns | 1.00 | |
| `string.Concat(IEnumerable)` over `string[]` | 1,000 | 4.230 μs | 3.285 μs | 0.78 | 5.67 KB |
| `string.Concat(IEnumerable)` over `List` | 1,000 | 6.703 μs | 3.253 μs | 0.49 | 5.67 KB |

## Worked Example
`span1.CommonPrefixLength(span2)` where `span1` is shorter (64 vs 128 strings):
- **.NET 10**: the helper sliced whichever input was longer down to the shorter length. Its branch structure did not give the JIT a single provable "lengths are equal" fact on the shorter-first path, so bounds checks and slower code remained: 45.16 ns. The longer-first case was already 26.40 ns.
- **.NET 11** (`dotnet/runtime#121104`): shorten the second span if needed, then always do `first = first.Slice(0, second.Length)`. The JIT sees `first.Length == second.Length` on every path: 25.43 ns (0.56x). Both orders now cost the same.
- **Apply it yourself**: before a loop over two spans, write `a = a.Slice(0, b.Length)` (after you make sure `b` is not longer). One explicit relationship lets the JIT drop the per-iteration checks (Ch 4).

## Key Takeaways
1. On Arm64, UTF-8 encode and decode got 2-3.5x faster, especially for emoji-heavy or all-ASCII text. Re-baseline Arm64 services.
2. Use the built-in Base64 `InsertLineBreaks` and `DecodeFromUtf8InPlace`. Both are vectorized now.
3. When two spans are walked together, slice one to the other's length up front so the JIT can drop the bounds checks.
4. Prefer range syntax (`span[start..]`). Roslyn now lowers it optimally.
5. `string.Concat(IEnumerable<string?>)` over `List<string>` is about 2x faster. You do not need a manual span conversion.
6. Base64 `InsertLineBreaks` follows MIME 76-char/CRLF wrapping. Decoders consuming such input must tolerate whitespace.

## Connects To
- **Ch 4 (bounds checks)**: the slice-to-equal-length trick behind `CommonPrefixLength`.
- **Ch 6 (vectorization)**: "cheap any-lane test, then locate" loop structure. Arm64 vs x86 helper unification.
- **Ch 12 (searching/comparing)**: the same mask-extraction work (`shrn` on Arm64) for `IndexOf*`/`SearchValues`.
- **Ch 9 (numerics)**: UTF-8-native parsing/formatting to avoid transcoding.
- **Ch 16 (JSON)**: UTF-8 transcoding and Base64 underpin `System.Text.Json` payloads.
- **`System.Buffers.Text.Base64`**: https://learn.microsoft.com/dotnet/api/system.buffers.text.base64

## Key PRs
- `dotnet/runtime#121981`: vector-wide UTF-16→UTF-8 counting and surrogate validation on Arm64; x86/Arm64 unification.
- `dotnet/runtime#121382`: UTF-8 decode, cheap non-ASCII test before computing the lane index (Arm64).
- `dotnet/runtime#123403`: vectorized `Convert.ToBase64String` with `InsertLineBreaks`.
- `dotnet/runtime#131333`: vectorized `Base64.DecodeFromUtf8InPlace`.
- `dotnet/runtime#121104`: `CommonPrefixLength` slices to a uniform length relationship.
- `dotnet/runtime#125001`: `CodePagesEncodingProvider` caches use `ConcurrentDictionary`.
- `dotnet/runtime#130361`: `string.Concat(IEnumerable)` fast path for `string[]`/`List`.
- `dotnet/roslyn#82729`: `span[start..]` lowers to `Slice(start)`.
