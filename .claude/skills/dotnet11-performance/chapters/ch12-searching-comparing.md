# Chapter 12: Strings and Spans: Searching and Comparing
<!-- source: performance-improvements-in-net-11.md lines 5141-5740 -->

## Core Idea
Most `Regex` speed comes from finding the next viable match start cheaply. .NET 11's analysis passes see more literal prefixes: ignore-case alternations, captured prefixes, and whole-string alternatives through `SearchValues<string>`. The compiled (IL) engine now matches the source generator's tricks. Outside regex, `Ascii.Equals`, `SequenceEqual<Guid/Int128>`, `string.Split`, Arm64 mask extraction, new whitespace-search APIs, and non-boxing struct comparers for `Span.Sort` deliver 1.4-3.3x wins.

## Frameworks Introduced
- **Final cleanup pass after whole-pattern optimization** (compiled + source-gen): reductions run once more after global rewrites, to catch opportunities those rewrites exposed.
  - Example: `[ab]+c[ab]+|[ab]+` becomes a shared `[ab]+` with an optional `c[ab]+` suffix. The run is scanned once, not twice.
- **Better prefix extraction**:
  - `(http|https)` with `IgnoreCase` now yields the prefix `"http"`, not `"htt"`, so far fewer false candidates.
  - Captures no longer hide prefixes: `\b(in)\b` with `IgnoreCase` searches ordinal-ignore-case `"in"`.
- **Multi-literal prefix search via `SearchValues<string>`** (compiled, source-gen, `NonBacktracking`): for an alternation of literals like `agggtaaa|tttaccct`, the engine searches the full strings. The old approach was "`[ag]` at offset 3, then check `[gt]` nearby".
  - Limits: a frequency heuristic picks it only for case-sensitive alternatives, and only when whole-string search should reject more candidates than the char-set filter.
- **Proven no-backtrack loop + literal** (compiled + source-gen): in `\b\w+n\b`, the loop can match `n`, so it is not auto-atomic. But if what follows the `n` (here a boundary) can never match the loop, the engine tests the final position directly. It does not search backward through the loop's match.
- **Up-front exact-length reject**: a pattern with leading `\A` or non-multiline `^`, trailing `\z`, and min length == max length checks `input.Length` before scanning. The match must start at position 0.
- **Compiled/source-gen parity**:
  - Literal-dispatch `switch` for atomic alternations whose branches start with distinct chars, now also emitted as IL for `RegexOptions.Compiled`.
  - Case-sensitive backreferences (`\1`) use vectorized `SequenceEqual` in `Compiled`.
- **`Ascii.Equals` small-length vectorization**: lengths 8-15 now take the vector path.
- **Bitwise-equatable `Guid` and `Int128`**: `SequenceEqual` over `Span<Guid>`/`Span<Int128>` uses raw memory compare (unrolled, vectorized), not per-element struct `Equals`.
- **Packed no-match check in `string.Split`** (x86/x64, ASCII separators): load two UTF-16 vectors, pack them to one byte vector, compare once. Full 16-bit compares run only on a possible hit. This is the same packing `SearchValues<T>` already uses.
- **Arm64 `shrn` mask extraction**: Arm64 has no movemask. Finding the first or last match index now uses shift-right-and-narrow plus `rbit`/`clz`, not a shift/widen/horizontal-add chain. It is used by `SearchValues<char>` and the `IndexOf*` helpers.
- **Whitespace search APIs** (new on `ReadOnlySpan<char>`): `ContainsAnyWhiteSpace`, `IndexOfAnyWhiteSpace`, `IndexOfAnyExceptWhiteSpace`, `LastIndexOfAnyWhiteSpace`, `LastIndexOfAnyExceptWhiteSpace`. They use a shared `SearchValues<char>` that matches `char.IsWhiteSpace` across Unicode.
  - Limits: fixed vector setup cost. A scalar loop can win when the answer is at index 0-1, as in typical `Trim` input.
- **Non-boxing struct comparer in `Span<T>.Sort<T, TComparer>`**: a value-type `TComparer` is carried generically, so the JIT specializes and inlines `Compare`. There is no box and no interface call.
  - Limits: more generated code per comparer. Very large comparer structs cost more to copy. Aimed at small, stateless or lightly stateful structs.

## Key Concepts
- **Leading prefix / find-optimization**: the literal or set the engine `IndexOf`s for, to jump to candidate match starts.
- **False candidate**: a position the prefix filter accepts but the full match rejects. Weak filters create many of them.
- **Auto-atomicity**: the engine proves backtracking into a loop can't help, and treats the loop as `(?>...)`.
- **Atomic alternation dispatch**: switch on the first char to jump straight to the only viable branch.
- **Bitwise equatable**: a type whose equality equals byte equality, so memcmp-style vectorized compare is valid.
- **Movemask**: an x86 instruction that condenses a vector compare result into a scalar bitmask. Arm64 emulates it, now with `shrn`.
- **`SearchValues<T>`**: a precomputed, vectorized set for `IndexOfAny`-style searches over chars, bytes, or strings.
- **Constrained generic comparer**: `TComparer : IComparer<T>` with a struct argument. Enables devirtualization and inlining.

## Mental Models
- Think of regex cost as (number of candidates × cost to reject each). .NET 11 mostly cuts the first factor. Patterns with distinctive literal prefixes or alternatives gain the most (40-90x).
- Use `[GeneratedRegex]` (or `RegexOptions.Compiled`) to get these optimizations. Several apply only to compiled and source-generated engines, not the interpreter.
- Use `IndexOfAnyExceptWhiteSpace` and friends when you scan the whole input, such as validating "no whitespace". For trim-style "first non-space is probably at 0", a scalar check of `span[0]` first can be cheaper.
- Use `span.Sort(structComparer)` when you need custom ordering in a hot path: it is now allocation-free and inlined.

## Anti-patterns
- **Hand-factoring regex alternations (`[ab]+(c[ab]+)?`) for perf**: the final cleanup pass does this. Keep the readable form, but verify with the source generator output.
- **Hand-building a `SearchValues<char>` for `char.IsWhiteSpace`**: use the new `*WhiteSpace` span methods.
- **Per-element loops comparing `Guid[]`/`Int128[]`**: use `SequenceEqual`. It is memcmp-fast now.
- **Class comparers or `Comparison<T>` delegates for `Span.Sort` in hot code**: a struct `IComparer<T>` is now about 3.3x faster, with 0 B allocated.
- **Writing the `Compiled` vs source-gen choice around backreference or alternation perf**: they are at parity now.
- **Assuming vectorized is always faster**: for inputs that end within 1-2 chars, the fixed setup cost can lose to scalar code.

## Code Examples
```csharp
[HideColumns("Job", "Error", "StdDev", "Median", "RatioSD")]
public partial class RegexPrefixBenchmarks
{
    private const string Pattern = "agggtaaa|tttaccct";

    private readonly string _match = new string('a', 100_000) + "tttaccct";
    private readonly string _miss = new('a', 100_000);

    [Benchmark]
    public bool Match() => Generated.IsMatch(_match);

    [Benchmark]
    public bool Miss() => Generated.IsMatch(_miss);

    [GeneratedRegex(Pattern)]
    private static partial Regex Generated { get; }
}
```
- **What it demonstrates**: multi-literal alternation now searched with `SearchValues<string>`: 861 μs → 9.3 μs. Run `-f net10.0` and `-f net11.0` separately, because the source generator version follows the TFM.

```csharp
[MemoryDiagnoser(false)]
public class Benchmarks
{
    private int[] _values = [];

    [Benchmark]
    public void Sort() => _values.AsSpan().Sort(new DescendingComparer());

    private readonly struct DescendingComparer : IComparer<int>
    {
        public int Compare(int x, int y) => y.CompareTo(x);
    }
}
```
- **What it demonstrates**: a struct comparer is no longer boxed: 88 B → 0 B, 0.30x time. Use `[IterationSetup]` to re-clone unsorted input (omitted here).

## Reference Tables
Regex (source-generated unless noted):

| Pattern / case | .NET 10 | .NET 11 | Ratio |
| --- | --- | --- | --- |
| `[ab]+c[ab]+\|[ab]+` on 4096 × 'a' | 550.9 ns | 282.8 ns | 0.51 |
| `(http\|https)` IgnoreCase, 25K "httx" | 415.0 μs | 7.012 μs | 0.017 |
| `\b(in)\b` IgnoreCase | 277.7 μs | 7.286 μs | 0.026 |
| `agggtaaa\|tttaccct` match / miss (100K 'a') | 861.9 / 861.4 μs | 9.251 / 9.647 μs | 0.011 |
| `\b\w+n\b` non-matching 5000-char word | 83.656 μs | 69.984 μs | 0.84 |
| `\A[a-z]{512}\z` on 513 chars | 41.06 ns | 16.05 ns | 0.39 |
| Compiled atomic 16-way alternation, `Count` | 233.9 μs | 159.5 μs | 0.68 |
| Compiled `^([a-z]{256})-\1$` | 168.4 ns | 49.59 ns | 0.29 |

Other search/compare:

| Method | .NET 10 | .NET 11 | Ratio | Allocated |
| --- | --- | --- | --- | --- |
| `Ascii.Equals(byte[], char[])` len 15 | 6.177 ns | 2.398 ns | 0.39 | |
| `SequenceEqual` `Int128[2]` | 3.547 ns | 2.077 ns | 0.59 | |
| `SequenceEqual` `Guid[2]` | 2.960 ns | 2.077 ns | 0.70 | |
| `string.Split(',')` 16K chars, no separator (x64) | 786.0 ns | 404.7 ns | 0.51 | |
| `Guid.ParseExact(s, "X")` | 120.6 ns | 87.10 ns | 0.72 | |
| `Span.Sort(structComparer)` 512 ints | 11.62 μs | 3.533 μs | 0.30 | 88 B → 0 |

Scalar vs vectorized whitespace scan (.NET 11, 256 spaces):

| Method | Mean | Ratio |
| --- | --- | --- |
| `for` + `char.IsWhiteSpace` | 127.87 ns | 1.00 |
| `IndexOfAnyExceptWhiteSpace()` | 13.14 ns | 0.10 |

## Worked Example
Finding the first vowel at the end of 8 KB via `IndexOfAny(SearchValues<char>)` on Arm64:
- **.NET 10**: after a vector compare hits, getting the lane index needs a movemask emulation of about 13 instructions: `cmeq; movi; and; ldr MASK; ushl; uxtl2; shl; uaddw; addv; umov; mvn; rbit; clz`.
- **.NET 11** (`dotnet/runtime#126678`): `cmeq; mvn; shrn v16.8b, v16.8h, #4; fmov x2, d16; rbit; clz; lsr #2`. `shrn` narrows each 16-bit lane to a 4-bit nibble in one 64-bit scalar. `rbit`+`clz` counts trailing zeros, and `lsr #2` turns the bit index into the element index.
- **Measure it**: `[DisassemblyDiagnoser(maxDepth: 3)]` on an Arm64 machine. Depth 3 is needed to reach the `SearchValues` internals.

## Key Takeaways
1. Upgrade and use `[GeneratedRegex]`: patterns with literal or alternation prefixes can get 40-90x faster with no pattern changes.
2. `RegexOptions.Compiled` now has alternation-dispatch and vectorized-backreference parity with the source generator. Pick between them on startup or AOT needs, not on match speed.
3. Use the new `IndexOfAny*WhiteSpace`/`ContainsAnyWhiteSpace` span APIs for full-input whitespace validation. Keep a scalar early check for trim-like code.
4. Use `SequenceEqual` for `Guid`/`Int128` spans. It is vectorized now.
5. Pass small `readonly struct` comparers to `Span<T>.Sort`: no allocation, inlined compares. Avoid huge comparer structs.
6. `string.Split` on mostly separator-free ASCII text is about 2x faster on x64 for free.

## Connects To
- **Ch 6 (vectorization)**: pack-two-vectors-to-bytes, `shrn` movemask emulation, mask-then-locate.
- **Ch 11 (strings/spans)**: same cheap-test-then-locate idea in UTF-8 decoding. Base64/UTF-8 paths.
- **Ch 9 (numerics)**: `Guid` parse improvements (`"D"` bounds checks, `"X"` via whitespace search).
- **Ch 13 (collections/LINQ)**: sorting, comparers, generic specialization costs.
- **Ch 2 (JIT deabstraction)**: struct-generic specialization enabling the inlined `Compare`.
- **Regex source generator**: https://learn.microsoft.com/dotnet/standard/base-types/regular-expression-source-generators
- **`SearchValues<T>`**: https://learn.microsoft.com/dotnet/api/system.buffers.searchvalues-1

## Key PRs
- `dotnet/runtime#125289`: final regex reduction pass after whole-pattern optimizations.
- `dotnet/runtime#124881`: full `"http"` prefix for ignore-case alternations.
- `dotnet/runtime#124842`: captures no longer hide searchable prefixes.
- `dotnet/runtime#124736`: multi-literal prefix search via `SearchValues<string>` (compiled, source-gen, `NonBacktracking`).
- `dotnet/runtime#125636`: proven loop+literal, test the final position directly, no backward search.
- `dotnet/runtime#120916`: up-front exact-length reject for fully anchored fixed-length patterns.
- `dotnet/runtime#122959` / `#123914`: `Compiled` gets alternation switch dispatch / `SequenceEqual` backreferences.
- `dotnet/runtime#123115` / `#130644`: `Ascii.Equals` len 8-15 vectorized / `Guid`/`Int128` bitwise `SequenceEqual`.
- `dotnet/runtime#125379` / `#126678`: packed `string.Split` no-match path / Arm64 `shrn` mask extraction.
- `dotnet/runtime#111439` / `#127123` / `#116109`: whitespace span APIs / `Guid` "X" parse uses them / non-boxing struct comparer in `Span.Sort`.
