# Chapter 10: Globalization
<!-- source: performance-improvements-in-net-11.md lines 4764-4868 -->

## Core Idea
Globalization APIs are slow because they consult expensive data: time-zone rules, ICU, and culture tables. .NET 11 caches interpreted results, such as per-year transitions and the current UTC offset. It also routes common invariant and ASCII cases around the general machinery. `DateTime.Now`, time-zone conversion, and invariant casing all get about 2-6x faster with no code changes.

## Frameworks Introduced
- **Per-year transition cache in `TimeZoneInfo`**: once a zone's transitions for a year are interpreted, later conversions in that year reuse them.
  - When it applies: `TimeZoneInfo.ConvertTimeFromUtc`, `ConvertTimeToUtc`, and similar conversions.
  - How: no longer walks the adjustment rules on every call. Handles rules that vary by year and historical multi-transition cases.
- **Cached local offset for `DateTime.Now`**: the local offset cannot change between transition instants. `DateTime.Now` stores the active UTC offset with the instant it must next be recomputed.
  - How: a hot `DateTime.Now` is UTC now + cached offset + one comparison.
- **Managed ASCII-first invariant casing**: `ToUpperInvariant`/`ToLowerInvariant` try a managed ASCII path before touching ICU.
  - When it applies: ASCII input, in normal mode (this can avoid or delay ICU initialization) and in invariant-globalization mode (better throughput).
  - Limits: non-ASCII input still takes the globalization path. Allocation is unchanged, because a new string is still returned.
- **Fixed-format specialization**:
  - Round-trip `"O"` parse reads the 7 fractional digits directly as ticks (10,000,000 per second). The old path used `double`, then division, multiplication, and rounding.
  - Invariant `DateTime.ToString("G")` uses the existing fixed-format fast path.
  - Limits: `DateTimeOffset` "G" keeps the general path, because the offset changes the output.
- **Lazy and typed caches**: the `DateTimeFormatInfo` date-word table is allocated only for cultures that have date words. Synchronized, boxing `Hashtable` caches in time-zone and encoding tables become typed `ConcurrentDictionary`.

## Key Concepts
- **Adjustment rule**: a `TimeZoneInfo` DST rule. It can vary by year and contain several transitions.
- **Transition instant**: the moment a zone's UTC offset changes. Between two of them, the offset is constant.
- **ICU**: the native library .NET uses for culture-aware globalization on non-Windows (and optionally on Windows). Its initialization has a cost.
- **Invariant globalization mode**: `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` / `<InvariantGlobalization>true</InvariantGlobalization>`. ICU is not loaded.
- **Round-trip "O" format**: ISO 8601 with exactly 7 fractional-second digits, which map 1:1 to ticks.
- **Date words**: culture-specific words embedded in date patterns. Most cultures have none.

## Mental Models
- Think of `DateTime.Now` as "UTC plus a cached offset with an expiry". It is cheap enough for hot paths now (~34 ns), but `DateTime.UtcNow` is still cheaper and avoids the zone lookup entirely.
- Use `ToUpperInvariant`/`ToLowerInvariant` on ASCII identifiers, headers, and keys freely. They no longer force ICU startup.
- Use `"O"` for machine-readable timestamps: parsing it is now direct integer work.
- Use invariant `"G"` on `DateTime` when you need a human-ish invariant string. On `DateTimeOffset` it stays on the slow path.

## Anti-patterns
- **Hand-caching `TimeZoneInfo` conversion results or offsets per year**: the runtime does this now.
- **Custom ASCII upper-casing loops to dodge ICU startup cost**: `ToUpperInvariant` already takes a managed ASCII path first. For allocation-free casing, `Ascii.ToUpper(span, dest)` still exists.
- **Expecting `DateTimeOffset.ToString("G")` to get the `DateTime` fast path**: it keeps the general formatter.
- **Synchronized `Hashtable` for typed lookup caches in your own code**: the BCL itself replaced these with `ConcurrentDictionary<TKey,TValue>`, which avoids boxing and lock contention.

## Code Examples
```csharp
[HideColumns("Job", "Error", "StdDev", "Median", "RatioSD")]
public class Benchmarks
{
    private readonly DateTime _utc = new(2026, 7, 15, 12, 0, 0, DateTimeKind.Utc);
    private readonly DateTime _local = new(2026, 7, 15, 5, 0, 0, DateTimeKind.Unspecified);
    private readonly TimeZoneInfo _zone = TimeZoneInfo.FindSystemTimeZoneById(
        OperatingSystem.IsWindows() ? "Pacific Standard Time" : "America/Los_Angeles");

    [Benchmark]
    public DateTime ConvertTimeFromUtc() => TimeZoneInfo.ConvertTimeFromUtc(_utc, _zone);

    [Benchmark]
    public DateTime ConvertTimeToUtc() => TimeZoneInfo.ConvertTimeToUtc(_local, _zone);

    [Benchmark]
    public DateTime GetLocalNow() => DateTime.Now;
}
```
- **What it demonstrates**: repeated same-year conversions and `DateTime.Now` hit the new caches. The OS-specific zone ID keeps the benchmark portable.

```csharp
// DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 dotnet run -c Release -f net10.0 --filter "*" --runtimes net10.0 net11.0
private readonly string _long = new('a', 139);

[Benchmark]
public string LongAscii() => _long.ToUpperInvariant();
```
- **What it demonstrates**: managed ASCII casing throughput in invariant mode. Set the env var to measure that mode.

## Reference Tables
| Method | .NET 10 | .NET 11 | Ratio | Allocated |
| --- | --- | --- | --- | --- |
| `TimeZoneInfo.ConvertTimeFromUtc` | 45.13 ns | 19.44 ns | 0.43 | |
| `TimeZoneInfo.ConvertTimeToUtc` | 51.97 ns | 20.23 ns | 0.39 | |
| `DateTime.Now` | 76.41 ns | 34.39 ns | 0.45 | |
| `ToUpperInvariant` "runtime" (invariant mode) | 18.12 ns | 14.62 ns | 0.81 | 40 B |
| `ToUpperInvariant` 139 × 'a' (invariant mode) | 248.38 ns | 39.22 ns | 0.16 | 304 B |
| `DateTime.ToString("G", Invariant)` | 65.54 ns | 29.76 ns | 0.45 | |

## Worked Example
`DateTime.Now` called in a hot loop, for example for log timestamps:
- **.NET 10**: each call gets UTC now, then asks the local zone for the offset at that instant. That means walking adjustment rules to find the DST state: 76.41 ns.
- **.NET 11** (`dotnet/runtime#119662`): the first call computes the offset and the next transition instant, and caches both. Later calls check `utcNow < nextTransition` and add the cached offset: 34.39 ns (0.45x).
- **Still better**: use `DateTime.UtcNow`, or `TimeProvider.GetUtcNow()` for testability, for timestamps you store or compare. Convert to local only for display.

## Key Takeaways
1. `DateTime.Now` and `TimeZoneInfo` conversions are about 2-2.5x faster. Remove home-grown offset caches after you verify on .NET 11.
2. ASCII invariant casing no longer requires ICU startup. This helps startup-sensitive apps that only case ASCII.
3. Long ASCII strings gain most (0.16x). Short strings gain little (0.81x), because allocation dominates.
4. Prefer `"O"` round-trip format for serialization: the parse is now a direct tick computation.
5. Invariant `DateTime` "G" formatting is about 2x faster. `DateTimeOffset` "G" is not.

## Connects To
- **Ch 8 (startup/deployment)**: invariant-globalization mode and delayed ICU loading affect startup.
- **Ch 11 (strings/spans)**: `Ascii` helpers and allocation-free casing alternatives.
- **Ch 13 (collections)**: `ConcurrentDictionary` replacing locked `Hashtable` caches. The same move appears in the `CodePagesEncodingProvider` caches (Ch 11).
- **`TimeProvider`**: https://learn.microsoft.com/dotnet/api/system.timeprovider
- **Globalization invariant mode**: https://learn.microsoft.com/dotnet/core/runtime-config/globalization

## Key PRs
- `dotnet/runtime#119662`: `TimeZoneInfo` per-year transition cache. `DateTime.Now` caches offset plus next-recompute instant.
- `dotnet/runtime#120685`: managed ASCII-first `ToUpperInvariant`/`ToLowerInvariant`.
- `dotnet/runtime#123886`: allocate the `DateTimeFormatInfo` date-word table only when needed.
- `dotnet/runtime#122918`: `Hashtable` → typed `ConcurrentDictionary` in time-zone and encoding caches.
- `dotnet/runtime#129005`: `"O"` fractional seconds parsed directly as ticks.
- `dotnet/runtime#129374`: invariant `DateTime.ToString("G")` uses the fixed-format fast path.
