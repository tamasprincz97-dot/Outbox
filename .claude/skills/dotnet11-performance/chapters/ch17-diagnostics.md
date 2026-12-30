# Chapter 17: Diagnostics
<!-- source: performance-improvements-in-net-11.md lines 7537-7983 -->

## Core Idea
Observability code runs on every request, dependency call, and log event, so its fixed costs must be "pay for play". .NET 11 trims those costs across tracing (W3C trace-context parsing), process APIs (launch, name lookup, trimmability), metrics (observable instruments), `MemoryCache` counters (false sharing), and EventSource logging, mostly by replacing per-char loops with `SearchValues`, removing intermediate allocations, and asking the OS for less.

## Frameworks Introduced
- **Vectorized W3C trace-context validation** (`dotnet/runtime#119673`)
  - When it applies: `DistributedContextPropagator` / `DiagnosticSource` parsing an incoming `traceparent` (32 lowercase hex chars, not all zero), plus `W3CPropagator` trace-state and baggage validation.
  - How: the per-char "is hex and is non-zero" loop becomes two `ContainsAnyExcept` searches (one for chars outside `0-9a-f`, one for "all zeros"). Trace-state/baggage loops become `SearchValues<char>`. Baggage encoding searches for the first char needing escape; if none (common), it appends the whole value at once.
- **Single-block `argv`/`envp` marshalling** (`dotnet/runtime#126201`)
  - When it applies: `Process.Start` on Unix, especially with many `ProcessStartInfo.Environment` entries.
  - How: .NET 10 built a managed `key=value` string per variable, an intermediate array, then one native allocation per pointer table plus one per UTF-8 string. .NET 11 makes one pass to count pointers and total UTF-8 bytes, then allocates one native block for `argv` and one for `envp` (pointer table + string data together) and writes directly into them.
- **`posix_spawn` on macOS** (`dotnet/runtime#126063`)
  - When it applies: common-case `Process.Start` on macOS.
  - How: replaces `fork` + `exec` (duplicates process state and page tables, costly for large multithreaded parents) with one `posix_spawn` call that still handles stdio redirection, working directory, and signal state.
  - Limits: launches that request different user/group credentials still use `fork`/`exec` (macOS `posix_spawn` cannot `setuid`/`setgid`).
- **Narrow process-name query** (`dotnet/runtime#126449`, @tmds)
  - When it applies: `Process.ProcessName` and `Process.ToString()` on Linux and macOS.
  - How: .NET 10 populated the whole internal `ProcessInfo` just to read the name. .NET 11 uses a narrower OS query for the name only.
- **Trimmable remote-process support** (`dotnet/runtime#126338`)
  - When it applies: apps (especially Native AOT) that use only local process APIs (`Process.Start`, `GetProcessById(int)`, ...).
  - How: local APIs used to delegate to machine-name overloads (`GetProcessById(int)` called the overload with `"."`), so the trimmer kept the remote path, `PerformanceCounter`, and remote Registry dependencies. Local APIs now have dedicated paths; the remote implementation is reached through a delegate initialized only when a remote machine is requested, so the trimmer removes it.
  - Limits: remote inspection still works, but only apps that never call a machine-name overload get the size win.
- **Direct single-value observable callbacks** (`dotnet/runtime#128039`, @unsafePtr)
  - When it applies: `ObservableGauge<T>`, `ObservableCounter<T>`, `ObservableUpDownCounter<T>` whose callback returns `T` or `Measurement<T>`.
  - How: .NET 10 wrapped each result in a new one-element `Measurement<T>[]` and enumerated it on every collection. .NET 11 recognizes the single-value forms and calls `MeterListener.NotifyMeasurement` directly.
  - Limits: callbacks returning `IEnumerable<Measurement<T>>` keep the old path (any number of values).
- **False-sharing-free `MemoryCache` counters** (`dotnet/runtime#131470`)
  - When it applies: `System.Runtime.Caching.MemoryCache` under multi-core load.
  - How: perf counters (gets, hits, misses, adds, removes, trims) moved from a small `long[]` (array header + unrelated counters on one 64-byte cache line) to named fields laid out across separate cache lines. Counters updated together stay together. Also removes the array bounds checks.
  - Limits: spends a little memory on padding.
- **Thread-static JSON buffers in `EventSourceLogger`** (`dotnet/runtime#131229`)
  - When it applies: Microsoft.Extensions.Logging EventSource provider with the `JsonMessage` keyword enabled.
  - How: `EventSourceLogger.ToJson` reuses a `[ThreadStatic]` `MemoryStream` and `Utf8JsonWriter`; the returned JSON string is the main remaining allocation.
  - Limits: buffers larger than 1 KB are not retained on the thread.

## Key Concepts
- **`traceparent`**: W3C Trace Context HTTP header carrying the trace ID (32 lowercase hex, never all zeros) and span ID.
- **Baggage**: key/value context propagated with a trace; must be validated and escaped on inject.
- **`argv` / `envp`**: null-terminated arrays of pointers to null-terminated strings a new Unix process receives; `envp` entries are `key=value`.
- **`fork`/`exec` vs `posix_spawn`**: copy-then-replace process creation vs a single create-and-load operation.
- **Observable instrument**: pull-model metric whose callback runs only when a listener collects.
- **False sharing**: independent values on the same cache line (commonly 64 bytes) causing cores to bounce line ownership on writes.
- **Trimmer reachability**: the trimmer keeps any code reachable from a call path, even a branch your app never takes at run time.

## Mental Models
- Think of diagnostics as a per-event tax: any fixed cost there multiplies by request rate, so allocation and per-char loops matter more than in cold code.
- Use a pull-model observable instrument returning `T` or `Measurement<T>` when a single value suffices; reserve `IEnumerable<Measurement<T>>` for genuinely multi-series callbacks.
- Think of "local API delegates to remote overload" as a size bug: any runtime branch that references a heavy implementation keeps it in a trimmed/AOT binary. Hide rarely used heavy paths behind a lazily initialized delegate.
- Use cache-line separation for hot counters written by different cores; keep counters that one operation updates together on the same line.

## Anti-patterns
- **Returning a one-element enumerable from an observable callback**: use the `T` / `Measurement<T>` overload; only those get the allocation-free path.
- **Packing independently updated hot counters into a `long[]`**: shares cache lines (with each other and the array length) and adds bounds checks; use padded named fields.
- **Reading `Process.ToString()` / full `Process` metadata just for a name on .NET 10 in hot loops**: was 332 μs; on .NET 11 it is ~12 μs, but still not free.
- **Calling a machine-name overload with `"."` in an AOT app**: drags remote-process and `PerformanceCounter` code into the binary; call the local overload.
- **Hand-rolled per-char validators for IDs/headers**: use `SearchValues` + `ContainsAnyExcept`.

## Code Examples
```csharp
// Add to the csproj's PropertyGroup:
//     <PublishAot>true</PublishAot>
//     <InvariantGlobalization>true</InvariantGlobalization>
//     <AssemblyName>ProcessSize</AssemblyName>

using System.Diagnostics;

using Process process = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit")
{
    UseShellExecute = false
})!;
process.WaitForExit();
```
```powershell
# dotnet publish -c Release -f net10.0 -r win-x64 -o publish-net10
# dotnet publish -c Release -f net11.0 -r win-x64 -o publish-net11
# Get-Item .\publish-net10\ProcessSize.exe, .\publish-net11\ProcessSize.exe |
#     ForEach-Object { "$($_.Directory.Name): $($_.Length) bytes" }
```
- **What it demonstrates**: a Native AOT app using only local process APIs drops ~267 KB (17%) because the trimmer can now prove the remote-machine path unreachable.

```csharp
[MemoryDiagnoser(false)]
public class ObservableBenchmarks
{
    private int _queueLength = 42;
    private Meter _meter = new("Sample.Service");
    private ObservableGauge<int> _gauge = null!;
    private MeterListener _listener = new();

    [GlobalSetup]
    public void Setup()
    {
        _gauge = _meter.CreateObservableGauge("queue.length", () => _queueLength);
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter == _meter)
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<int>( static (instrument, measurement, tags, state) => { });
        _listener.Start();
    }

    [Benchmark]
    public void Record() => _listener.RecordObservableInstruments();
}
```
- **What it demonstrates**: a `() => T` gauge callback now reports with zero allocation per collection.

## Reference Tables
| Method | Runtime | Mean | Ratio | Allocated |
| --- | --- | --- | --- | --- |
| ExtractTraceParent | .NET 10.0 | 45.41 ns | 1.00 | |
| ExtractTraceParent | .NET 11.0 | 9.137 ns | 0.20 | |
| InjectBaggage | .NET 10.0 | 96.69 ns | 1.00 | |
| InjectBaggage | .NET 11.0 | 47.895 ns | 0.50 | |
| StartWithEnvironment (256 vars, Unix) | .NET 10.0 | 1.484 ms | 1.00 | 48.16 KB |
| StartWithEnvironment (256 vars, Unix) | .NET 11.0 | 1.435 ms | 0.97 | 14.48 KB |
| GetProcessName (Linux/macOS) | .NET 10.0 | 332.13 μs | 1.00 | |
| GetProcessName (Linux/macOS) | .NET 11.0 | 11.90 μs | 0.04 | |
| Record (ObservableGauge) | .NET 10.0 | 17.16 ns | 1.00 | 72 B |
| Record (ObservableGauge) | .NET 11.0 | 4.511 ns | 0.26 | – |
| MemoryCache.Get (32 threads) | .NET 10.0 | 75.83 ns | 1.00 | |
| MemoryCache.Get (32 threads) | .NET 11.0 | 51.76 ns | 0.68 | |
| Log (EventSource, JsonMessage) | .NET 10.0 | 506.4 ns | 1.00 | 1.92 KB |
| Log (EventSource, JsonMessage) | .NET 11.0 | 400.5 ns | 0.79 | 1.15 KB |

| Native AOT `ProcessSize.exe` (win-x64) | Executable size |
| --- | --- |
| .NET 10.0 | 1,599,488 bytes |
| .NET 11.0 | 1,326,080 bytes |

Process launch time is dominated by process creation itself; the win there is allocation (48.16 KB to 14.48 KB with 256 env vars; 16.95 KB to 14.48 KB with none).

## Worked Example
`MemoryCache.Get` from 32 threads (`Parallel.For`, 256,000 gets, `OperationsPerInvoke = TotalOperations`):
1. .NET 10: each get bumps a counter in a shared `long[]`. The array header (with its length, read for every bounds check) and several unrelated counters sit on the same 64-byte cache line. Cores doing different operations still write that line, so its ownership bounces between cores.
2. .NET 11 (#131470): counters are named fields spread across cache lines; counters one operation updates together share a line, unrelated ones do not. No array, so no length load or bounds check.
3. Result: 75.83 ns to 51.76 ns per get (0.68x). Note: run each TFM separately so each uses its matching `System.Runtime.Caching` package.

## Key Takeaways
1. Upgrade for free wins on every traced request: `traceparent` extraction is 5x faster, baggage inject 2x.
2. Return `T` or `Measurement<T>` from observable instrument callbacks to get the zero-allocation path.
3. In Native AOT apps, call local `Process` APIs (no machine-name overloads) to let the trimmer drop the remote machinery.
4. On Linux/macOS, `Process.ProcessName`/`ToString()` are now cheap (~28x faster); full metadata properties still populate everything.
5. Pad independently written hot counters onto separate cache lines; avoid shared small arrays for per-core counters.
6. Hide rarely used heavy code paths behind a lazily set delegate so trimming can remove them.

## Connects To
- **Ch 8**: Native AOT size and trimming; startup/deployment.
- **Ch 11**: `SearchValues` / span searches used for trace-context validation.
- **Ch 12**: `ContainsAnyExcept` and related search primitives.
- **Ch 16**: `Utf8JsonWriter` reused by `EventSourceLogger.ToJson`; same `SearchValues` scan pattern.
- **Process APIs in .NET 11**: see the `process-api-net11` skill for new APIs.
- **W3C Trace Context**: https://www.w3.org/TR/trace-context/

## Key PRs
- `dotnet/runtime#119673` — `ContainsAnyExcept`/`SearchValues` for trace ID, trace-state, baggage; bulk baggage append.
- `dotnet/runtime#126201` — single native block each for `argv` and `envp`.
- `dotnet/runtime#126063` — `posix_spawn` for common-case `Process.Start` on macOS.
- `dotnet/runtime#126449` — narrow OS query for `ProcessName` / `ToString()`.
- `dotnet/runtime#126338` — local-only process paths; remote path behind a lazy delegate (trimmable).
- `dotnet/runtime#128039` — single-value observable callbacks bypass the one-element array.
- `dotnet/runtime#131470` — `MemoryCache` counters as cache-line-separated named fields.
- `dotnet/runtime#131229` — `[ThreadStatic]` `MemoryStream`/`Utf8JsonWriter` in `EventSourceLogger.ToJson`.
