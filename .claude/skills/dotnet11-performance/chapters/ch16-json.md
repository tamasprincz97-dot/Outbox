# Chapter 16: JSON
<!-- source: performance-improvements-in-net-11.md lines 7454-7536 -->

## Core Idea
`System.Text.Json` spends most of its time scanning text: the writer hunts for characters that must be escaped, the reader hunts for the end of whitespace runs. .NET 11 turns both scans into vectorized `SearchValues` searches and lets the JIT prove escape writes fit once, so escape-heavy writes get ~4x faster and indented reads ~20% faster with zero code changes.

## Frameworks Introduced
- **Precomputed `SearchValues` for default escaping** (`dotnet/runtime#129781`)
  - When it applies: `Utf8JsonWriter` / `JsonSerializer` using the default encoder (no custom `JavaScriptEncoder`).
  - How: .NET 10 routed the "find next char needing escape" search through `JavaScriptEncoder.Default`. .NET 11 ships precomputed `SearchValues` sets for the default escaping rules and searches the input directly (vectorized).
  - Limits: the gain is for the default encoder path; a custom encoder still goes through the encoder.
- **Range-limited escape writer** (`dotnet/runtime#129803`)
  - When it applies: once a char to escape is found and the writer emits `\"` or `"`.
  - How: .NET 10 passed the whole remaining destination to the escaping helper, which bounds-checked every byte/char store. .NET 11 slices to exactly the writable range, so the JIT proves once that the escape fits and drops the per-store checks.
- **Vectorized `SkipWhiteSpace`** (`dotnet/runtime#129701`)
  - When it applies: `Utf8JsonReader` over indented / pretty-printed JSON.
  - How: `SkipWhiteSpace` now calls `IndexOfAnyExcept` with a `SearchValues` set of the four JSON whitespace bytes (space, tab, CR, LF), skipping an entire run in one call instead of one byte at a time.
  - Limits: compact (minified) JSON has little whitespace, so expect a smaller gain there.

## Key Concepts
- **Default escaping rules**: the set of characters (quote, backslash, control chars, and others) the default encoder will not copy verbatim into JSON output.
- **`SearchValues<T>`**: precomputed, vectorized set used by `IndexOfAny`/`IndexOfAnyExcept`/`ContainsAny*`; build once, reuse.
- **`IndexOfAnyExcept`**: finds the first element not in a set; ideal for "skip a run of X".
- **Insignificant whitespace**: whitespace JSON allows between tokens; dominant in indented documents.
- **Slice-to-proven-range**: passing a span sized exactly to what will be written so the JIT can hoist one length check instead of checking each store.

## Mental Models
- Think of both changes as "scan in bulk, act on the exception": find the next interesting byte with one vectorized search, then do scalar work only there.
- Use the same pattern in your own parsers: `span.IndexOfAnyExcept(s_whitespace)` with a `static readonly SearchValues<byte>` beats a `while (IsWhitespace(b)) i++` loop.
- Slice the destination to the exact size you will write before a burst of stores; the JIT then removes the per-store bounds checks (see Ch 4).

## Anti-patterns
- **Hand-rolled escape pre-scans before calling `Utf8JsonWriter`**: the writer already does a vectorized search with the default encoder in .NET 11.
- **Swapping in a custom `JavaScriptEncoder` for speed**: the fast path targets the default rules; a custom encoder may leave you on the slower encoder-routed search. Measure first.
- **Byte-at-a-time whitespace loops in custom readers**: replace with `IndexOfAnyExcept` + `SearchValues`.

## Code Examples
```csharp
// dotnet run -c Release -f net10.0 --filter "*JsonWriterBenchmarks*" --runtimes net10.0 net11.0
[HideColumns("Job", "Error", "StdDev", "Median", "RatioSD")]
public class JsonWriterBenchmarks
{
    private static readonly string s_fullyEscaped = new('"', 2_048);

    [Benchmark]
    public byte[] Write() => JsonSerializer.SerializeToUtf8Bytes(s_fullyEscaped);
}
```
- **What it demonstrates**: the worst case for the writer (every char needs escaping) hits both the search and the bounds-check-free escape emit.

```csharp
// dotnet run -c Release -f net10.0 --filter "*JsonReaderBenchmarks*" --runtimes net10.0 net11.0
public class JsonReaderBenchmarks
{
    private static readonly Payload s_value = new(new string('a', 2_048), Enumerable.Range(0, 256).ToArray());
    private static readonly byte[] s_json = JsonSerializer.SerializeToUtf8Bytes(s_value, new JsonSerializerOptions { WriteIndented = true });

    [Benchmark]
    public int Read()
    {
        Utf8JsonReader reader = new(s_json);
        int tokens = 0;
        while (reader.Read()) tokens++;
        return tokens;
    }

    private sealed record Payload(string Message, int[] Values);
}
```
- **What it demonstrates**: `WriteIndented = true` produces long whitespace runs between 256 array elements; the reader now skips each run in one search.

## Reference Tables
| Method | Runtime | Mean | Ratio |
| --- | --- | --- | --- |
| Write (2,048 `"` chars) | .NET 10.0 | 30.83 μs | 1.00 |
| Write (2,048 `"` chars) | .NET 11.0 | 7.875 μs | 0.26 |
| Read (indented payload) | .NET 10.0 | 7.418 μs | 1.00 |
| Read (indented payload) | .NET 11.0 | 5.945 μs | 0.80 |

## Worked Example
Serializing a string of 2,048 quote characters:
1. .NET 10: for each position, ask `JavaScriptEncoder.Default` whether the char needs escaping; on a hit, call the escape helper with the whole remaining destination, which bounds-checks each of the bytes it writes for `\"`.
2. .NET 11: `IndexOfAny` against the precomputed default-escape `SearchValues` finds the next hit with vector compares; the escape helper receives a destination slice sized to the escape sequence, so one length proof covers all stores.
3. Result: 30.83 μs to 7.875 μs (0.26x). This is the worst case; typical payloads with few escapable chars gain mainly from the faster search, not the escape emit.

## Key Takeaways
1. Upgrade alone speeds up escape-heavy serialization ~4x and indented parsing ~20%; no API change needed.
2. Stay on the default encoder unless you need different escaping; it now has the precomputed vectorized path.
3. Prefer compact JSON on the wire; indented JSON is cheaper to read than before but still costs a whitespace scan.
4. Copy the pattern: `static readonly SearchValues<byte>` + `IndexOfAny`/`IndexOfAnyExcept` for any "find the special byte" or "skip the boring bytes" loop.
5. Slice destinations to the exact write size before a burst of stores so the JIT drops per-store bounds checks.

## Connects To
- **Ch 4**: #129803 is a bounds-check-elimination payoff from slicing to a proven range.
- **Ch 6**: `SearchValues` / `IndexOfAnyExcept` are vectorized under the hood.
- **Ch 11**: span and `SearchValues` APIs used here.
- **Ch 12**: searching primitives (`IndexOfAny*`, `ContainsAny*`) that these scans now use.
- **Ch 17**: the same `SearchValues` rewrite is applied to W3C trace-context validation.
- **`System.Text.Json` in .NET 11**: see the `dotnet-system-text-json-net11` skill for new APIs beyond performance.

## Key PRs
- `dotnet/runtime#129781` — precomputed `SearchValues` for default escaping; writer searches input directly.
- `dotnet/runtime#129803` — escape helper gets only the writable range; JIT removes per-store bounds checks.
- `dotnet/runtime#129701` — `Utf8JsonReader.SkipWhiteSpace` uses `IndexOfAnyExcept` + `SearchValues`.
