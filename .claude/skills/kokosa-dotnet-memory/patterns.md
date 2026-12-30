# Patterns & Techniques — Pro .NET Memory Management (2nd Ed.)

## Diagnosis

### Leak hunt by snapshot diff (Ch 3, 8)
**When to use**: Memory keeps growing even after compacting gen2 GCs.
**How**: Take two or more heap snapshots while memory grows (PerfView *Take Heap Snapshot* or `dotnet-gcdump collect -p <pid>`). Diff them, sort by inclusive size, and follow the shortest root path to statics, events or IoC containers. Do not start from `string`.
**Trade-offs**: A .gcdump triggers a full GC and stores only the graph, not values. Caches can make root paths misleading.

### Leak triage by memory type (Ch 4)
**When to use**: You don't yet know *which* memory is growing.
**How**: Compare private bytes against `gc-heap-size`. Native growth → PerfView OS Heap (VirtualAlloc) stacks. Address-space growth → VirtAlloc events. Rising assembly count → Loader keyword with `@StacksEnabled=true`; the usual culprits are `XmlSerializer` without caching and regex/expression compilation.
**Trade-offs**: Native-heap stacks need ETW, so they are Windows-only.

### Leak confirmation (Ch 4, 8)
**When to use**: Before you declare a leak (Rule 7).
**How**: Run `GC.Collect()`, then `GC.WaitForPendingFinalizers()`, then `GC.Collect()`, or trigger remotely with `dotnet-trace collect -p <pid> --providers Microsoft-Windows-DotNETRuntime:0x800000`. Repeat and watch the trend of committed/private bytes.
**Trade-offs**: Each step is a full blocking GC, so do it in test or on demand.

### Generational aware analysis (Ch 8)
**When to use**: You need to know who promotes objects into gen2.
**How**: Set `DOTNET_GCGenAnalysisGen`, `DOTNET_GCGenAnalysisBytes` (hex) and `DOTNET_GCGenAnalysisIndex`, then open `gcgenaware.<pid>.nettrace` in PerfView.

### GC-cost triage (Ch 7, 10)
**When to use**: `time-in-gc` is high or pauses are long.
**How**: Open PerfView GCStats and check, in order: condemned reasons (Scenario 7-5), suspension times (> 1 ms is suspicious; Scenario 7-4), induced GCs (GC/Triggered stacks or `dotnet-gcmon`), gen2 deaths (mid-life crisis), and LOH Frag %.

## Allocation reduction

### Guarded stackalloc / stack-or-pool buffer (Ch 6, 14)
**When to use**: Temporary buffers in hot paths.
**How**: Write `Span<T> buf = n <= Threshold ? stackalloc T[n] : (rented = ArrayPool<T>.Shared.Rent(n));` with a threshold of about 1 KB at most. Return the rented array in `finally`.
**Trade-offs**: Too large a stackalloc risks `StackOverflowException`; `EnsureSufficientExecutionStack` guarantees only 64/128 KB.

### ArrayPool Rent/Return (Ch 6, 10)
**When to use**: Large (≥ 85,000 B) or frequent arrays, and LOH fragmentation.
**How**: `Rent(min)` may return a longer array, so track the logical length. Call `Return` in `finally` and never use the array after returning it. Watch `ArrayPoolEventSource` for `PoolExhausted`.
**Trade-offs**: The pool holds memory (trimmed on gen2 GCs since .NET 5). A forgotten Return is only a pool miss, but a use-after-return is a bug.

### Object pooling (Ch 6)
**When to use**: Objects that are costly to initialize or would otherwise die mid-life.
**How**: `Microsoft.Extensions.ObjectPool` with `IPooledObjectPolicy<T>` / `IResettable`. For streams, use `RecyclableMemoryStreamManager.GetStream()`.
**Trade-offs**: Pooled objects live in gen2, so their writes hit cards; you also need reset discipline.

### ValueTask for mostly-synchronous async (Ch 6)
**When to use**: An async method that usually completes synchronously, for example from a cache hit.
**How**: Return `ValueTask<T>`. On the truly async path, pool an `IValueTaskSource<T>`.
**Trade-offs**: Await a ValueTask exactly once; never await it twice or concurrently.

### Hidden-allocation removal (Ch 4, 6)
**When to use**: Profiling points at closures, boxing, LINQ or strings.
**How**:
- Cache delegates.
- Capture fewer variables, or use local functions that don't become delegates.
- Replace interface parameters with generic constraints (`where T : IFoo`) to avoid boxing structs.
- Provide 1–2-argument overloads instead of `params`.
- Pass capacities to collections.
- Use plain loops instead of LINQ in hot code.
- Build strings with interpolated string handlers or `String.Create`; use `"..."u8` for UTF-8.
**Trade-offs**: Readability suffers, so apply only in measured hot paths (Rule 14).

### Struct instead of class (Ch 4, 13)
**When to use**: Small, short-lived data, or large arrays of records.
**How**: Use `readonly struct` or `record struct`. Pass large structs by `in` / `ref readonly`, and use ref returns to avoid copies.
**Trade-offs**: Copying cost grows with size, mutable structs bite, and an interface cast boxes.

## Heap shape & lifetime

### Indices instead of references (Ch 5, 14)
**When to use**: Long-lived graphs in gen2 that reference young objects.
**How**: Store items in arrays of structs and link them by integer index, as in tree flattening or ECS.
**Trade-offs**: Fewer cards and less mark work, but you manage identity yourself.

### POH or long-lived pinned buffers (Ch 9, 10)
**When to use**: I/O or interop buffers that must not move.
**How**: `GC.AllocateArray<T>(n, pinned: true)` on .NET 5+. Otherwise allocate the pinned buffers once at startup so they settle together, and keep `fixed` scopes tiny.
**Trade-offs**: Short- and mid-life pins fragment the heap and cause demotion.

### On-demand LOH compaction (Ch 10)
**When to use**: Proven LOH fragmentation that pooling cannot fix.
**How**: Set `GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;` and then call `GC.Collect();`.
**Trade-offs**: Pauses of 100–200 ms per few hundred MB of survivors; background GCs ignore the setting.

### Disposable pattern + SafeHandle (Ch 12)
**When to use**: Any unmanaged resource.
**How**: Wrap the OS handle in a `SafeHandle` subclass that overrides `IsInvalid` and `ReleaseHandle`. The owner implements `IDisposable` / `IAsyncDisposable` and needs no finalizer of its own. If you must write a finalizer, use `Dispose(bool)` with a released guard and `GC.SuppressFinalize(this)`.
**Trade-offs**: A finalizable object is ~40× slower to allocate and survives at least one extra GC.

### Weak event / weak cache (Ch 12)
**When to use**: Long-lived publishers with short-lived subscribers, or memory-sensitive caches.
**How**: A proxy holds `WeakReference<T>` to the listeners (WPF `WeakEventManager`). In a cache, demote entries from strong to weak after a threshold. Always use `TryGetTarget`.
**Trade-offs**: Weak handles cost GC work, and entries vanish on the GC's schedule.

### Attach data without extending lifetime (Ch 13)
**When to use**: Side data keyed by objects you don't own.
**How**: `ConditionalWeakTable<TKey,TValue>` or `DependentHandle`.
**Trade-offs**: Dependent handles are not aged, so every gen0 GC scans all of them.

### Per-thread aggregation (Ch 13)
**When to use**: Highly contended counters.
**How**: Use `ThreadLocal<T>(trackAllValues: true)` and sum the `.Values`. With 32 threads it took ~24 ms vs 715 ms for Interlocked vs 1,324 ms for lock.
**Trade-offs**: `[ThreadStatic]` is faster (~0.2 ns) but cannot initialize per thread.

### Padding against false sharing (Ch 2)
**When to use**: Per-thread slots updated in a tight loop.
**How**: Space the slots 64 B apart, and skip the cache line that holds the array header.

### Data-oriented design (Ch 14)
**When to use**: CPU-bound processing over many entities.
**How**: Convert array-of-structs (AoS) to struct-of-arrays (SoA), or use an ECS: Entity = id, Component = data struct, System = loop. Keep it at the infrastructure level.
**Trade-offs**: Sequential, cache-friendly access at the cost of a less OO design.

### System.IO.Pipelines (Ch 14)
**When to use**: Streaming parsers or protocols.
**How**: Write with `GetMemory`/`GetSpan`, then `Advance(written)`, then `FlushAsync`. Read with `ReadAsync`, parse the `ReadOnlySequence<byte>`, then `AdvanceTo(consumed, examined)`.
**Trade-offs**: Pooled buffers and back-pressure come with a more complex API.

## Tuning & monitoring

### Pick and verify the GC mode (Ch 11)
**How**: Benchmark the candidate modes on your workload using percentiles. Then verify the effective mode from Runtime/Start `StartupFlags` or log `GCSettings.IsServerGC` and `GC.GetConfigurationVariables()`.

### Critical windows (Ch 11, 15)
**How**: For a guaranteed GC-free window, use `GC.TryStartNoGCRegion(size)` … `GC.EndNoGCRegion()` behind a guard. For an interactive phase, set `GCSettings.LatencyMode = SustainedLowLatency` with a resettable timeout.

### Full GC notification (Ch 15)
**How**: Call `GC.RegisterForFullGCNotification(gen2Pct, lohPct)`. A dedicated thread loops `WaitForFullGCApproach` → drain or redirect traffic → `WaitForFullGCComplete`. Only blocking GCs notify.

### In-process GC telemetry (Ch 15)
**How**: Read `GC.GetGCMemoryInfo(GCKind.Any)`, `GC.GetTotalAllocatedBytes()`, `GC.GetAllocatedBytesForCurrentThread()`, `GC.CollectionCount(n)`, and `GC.GetTotalPauseDuration()`. For deep inspection, open an EventPipe session (`DiagnosticsClient` + TraceEvent) or walk a heap with ClrMD.
