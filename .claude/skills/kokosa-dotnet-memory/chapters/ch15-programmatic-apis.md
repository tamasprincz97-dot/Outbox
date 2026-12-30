# Chapter 15: Programmatical APIs

## Core Idea
.NET offers three tiers of programmatic access to memory management:
- `GC`/`GCSettings` (plus `MemoryFailPoint` and `AppContext`) to measure and steer the GC from inside the process;
- ClrMD (snapshots of a process or dump) and TraceEvent/EventPipe (a live event stream) to build your own diagnostic tools;
- Local GC (`GCName`) to replace the GC entirely.

Each measurement API answers a different question (allocations, live size, heap with fragmentation, OS footprint). Pick the one that matches yours.

## Frameworks Introduced
- **Choosing an in-process monitoring approach** (the authors' five options)
  1. **Per-thread allocations**: `GetAllocatedBytesForCurrentThread`. Says nothing about survival.
  2. **Live object size**: `GetTotalMemory`, which excludes fragmentation. Good for leak trends; pair it with `Process.WorkingSet64`.
  3. **CLR Memory performance counters**: Windows .NET Framework only.
  4. **TraceEvent on GC events**: rich data at low overhead, scaling with event volume.
  5. **ClrMD self-attach**: deep heap insight, but risky outside Debug builds. Prefer a child process.
- **"Smart" explicit GC**: call `GC.Collect(2)` only if `GC.CollectionCount(2)` is unchanged since your last check. Polling that counter also gives a crude "after each GC" callback.
- **Generation-aware pooling (PinnableObjectPool<T>)**: only for pre-.NET 5 runtimes; on .NET 5+, use the POH. `Return` uses `GetGeneration(obj) < MaxGeneration` to split objects into young and aged stacks. `Rent` serves aged objects first. A `Gen2GcCallback` re-sorts the stacks after each full GC.
- **Full GC notification workflow**
  - When to use: to take a server out of the load balancer before a *blocking* full GC. Background GCs raise no notification.
  - How: call `RegisterForFullGCNotification(gen2Threshold, lohThreshold)`, where each threshold (1–99) is the percentage of budget remaining. Then a dedicated thread loops: `WaitForFullGCApproach(timeout)`, react on `Succeeded`, then `WaitForFullGCComplete(timeout)`, where a timeout means an alarmingly long GC. Finish with `CancelFullGCNotification()`. Tune the thresholds empirically: too high gives false positives, too low misses GCs.
- **Runtime memory-limit adjustment (.NET 8+)**
  - When to use: the host's limit is in a form .NET doesn't read (for example, `AWS_LAMBDA_FUNCTION_MEMORY_SIZE`), or you want time-of-day limits.
  - How: `AppContext.SetData("GCHeapHardLimitPercent", 50UL)` then `GC.RefreshMemoryLimit()`. Non-`ulong` values are silently ignored. Limits that are too low, or per-heap percentages summing over 100%, throw InvalidOperationException. The refresh suspends the runtime.
- **MemoryFailPoint guard**: `using (new MemoryFailPoint(sizeInMegabytes))` and catch `InsufficientMemoryException`. It is best effort and works only on Windows, where it forces a full compacting GC before checking memory.
- **Custom (Local/Standalone) GC**
  - Set `DOTNET_GCName=<dll>`, which is loaded from beside coreclr.dll. .NET 9 adds `DOTNET_GCPath`, which takes an absolute path.
  - Export `GC_Initialize`: it receives `IGCToCLR` and returns your `IGCHeap` and `IGCHandleManager`.
  - Export `GC_VersionInfo` to declare the GC interface version.

## Key Concepts
- **GCMemoryInfo**: last-GC statistics from `GC.GetGCMemoryInfo(GCKind)` (.NET Core 3.0; the `GCKind` overload `Any`/`Ephemeral`/`FullBlocking`/`Background` arrived in .NET 5).
- **Allocation-context granularity**: GC byte counters ignore each thread's unused allocation-context tail. `GetTotalAllocatedBytes(precise: true)` subtracts it but suspends threads.
- **Memory pressure budget**: the net of `AddMemoryPressure` minus `RemoveMemoryPressure` is compared to a budget that starts at 4 MB and is retuned over the last three GCs and the heap size. Exceeding it triggers a GC.
- **Frozen segment (NGCH)**: native memory registered through the private `GC._RegisterFrozenSegment` (reflection only). It is never scanned, moved or freed, and its outgoing references are not roots.
- **DataTarget / DAC**: ClrMD's root object for a process or dump. The DAC (Data Access Component) decodes CLR structures.
- **TraceLog**: the TraceEvent interpreter that provides an event's `CallStack()`, at significant overhead. On EventPipe, `StackKeyword` (0x40000000) does the same job.
- **Local GC**: a pluggable GC DLL (.NET Core 2.1+). .NET 8 ships `clrgc.dll` (the older segments GC) and `clrgcexp.dll` (experimental; regions shipped this way first).

## Mental Models
- Think of the measurement APIs as a ladder: **allocated** (cumulative) → **live objects** (`GetTotalMemory`) < **GC heap with fragmentation** (`HeapSizeBytes`/`TotalCommittedBytes`) < **process private bytes / working set**. Each rung hides overhead that the next one up shows.
- Use **ClrMD for a snapshot** (objects, references, roots, segments, handles). Use **TraceEvent for a timeline** (each GC's reason, type, pauses and sizes).
- Think of **GC notifications as a weather forecast**: favorable conditions, not a guarantee.
- Think of **`IGCHeap::GarbageCollect` as the entry point** to everything earlier chapters describe. A Zero GC implements it as `return NOERROR;`.

## Anti-patterns
- **`GC.GetTotalMemory(true)` in hot paths**: it can run up to 20 full blocking GCs while chasing a stable value.
- **Throttling on `GetTotalMemory`**: it ignores fragmentation and segment/region overhead. Use `GCMemoryInfo` or Process metrics.
- **Using `GetTotalMemory` to test allocations**: it measures live size. Use `GetAllocatedBytesForCurrentThread`, which is thread-isolated and reproducible.
- **Trusting `GetGeneration` on an invalid object**: the result is undefined. It currently returns int.MaxValue (2147483647); older versions returned 2.
- **Reading `GCMemoryInfo` when `Index == 0`**: no GC has happened yet.
- **ClrMD on an unsuspended live process**: behaviour is undefined. Pass `suspend: true` or suspend it yourself.
- **Hand-rolling frozen-segment allocation**: you must write headers and method table pointers yourself and know exact layouts. The authors strongly advise against it; see microsoft/FrozenObjects if you must.

## Code Examples
```csharp
GCMemoryInfo info = GC.GetGCMemoryInfo(GCKind.Any);
if (info.Index != 0)                                   // 0 = no GC yet
{
    Console.WriteLine($"#{info.Index} gen{info.Generation} heap={info.HeapSizeBytes} " +
                      $"frag={info.FragmentedBytes} promoted={info.PromotedBytes}");
    foreach (var p in info.PauseDurations)             // always 2 entries
        if (p.TotalNanoseconds > 0) Console.WriteLine($"pause {p.TotalMicroseconds} us");
    var loh = info.GenerationInfo[3];                  // 0-2 gens, 3 = LOH, 4 = POH
}
long before = GC.GetAllocatedBytesForCurrentThread();
ReadOnlySpan<char> s = "Hello world!".AsSpan(0, 5);
Assert.Equal(before, GC.GetAllocatedBytesForCurrentThread()); // slicing allocates nothing
```
- **What it demonstrates**: per-GC efficiency data without PerfView, and a zero-allocation unit-test assertion.

```csharp
using DataTarget target = DataTarget.AttachToProcess(pid, suspend: true);
ClrRuntime runtime = target.ClrVersions[0].CreateRuntime();
ClrHeap heap = runtime.Heap;
if (!heap.CanWalkHeap) return;
foreach (ClrSegment seg in heap.Segments.Where(s => s.Kind == GCSegmentKind.Frozen))
    foreach (ClrObject obj in seg.EnumerateObjects())
    {
        if (!obj.IsValid) break;
        if (obj.Type?.IsString == true) Console.WriteLine(obj.AsString()); // literals in NGCH
    }
```
- **What it demonstrates**: a ClrMD v3 heap walk by segment kind, with the mandatory `CanWalkHeap`/`IsValid` checks.

```csharp
var provider = new EventPipeProvider("Microsoft-Windows-DotNETRuntime", EventLevel.Informational,
    (long)(ClrTraceEventParser.Keywords.GC | ClrTraceEventParser.Keywords.Exception));
using var session = new DiagnosticsClient(pid).StartEventPipeSession(provider);
var source = new EventPipeEventSource(session.EventStream);
source.NeedLoadedDotNetRuntimes();
source.AddCallbackOnProcessStart(p => p.AddCallbackOnDotNetRuntimeLoad(rt =>
    rt.GCEnd += (proc, gc) => Console.WriteLine($"{gc.Number} gen{gc.Generation} {gc.Reason} {gc.Type}")));
source.Clr.ExceptionStart += e => Console.WriteLine(e.ExceptionType);
Task.Run(() => source.Process());   // blocks until the session is disposed
Console.ReadLine();
```
- **What it demonstrates**: cross-platform live GC monitoring with TraceEvent's precomputed `TraceGC` (what dotnet-gcmon does). The Windows ETW equivalent uses `TraceEventSession` + `EnableProvider`.

## Reference Tables
**GC API catalogue**
| API | Purpose | Since / see |
|---|---|---|
| `GetConfigurationVariables()` | Effective GC settings, keyed by GCConfig names | .NET 7+ |
| `MaxGeneration` / `CollectionCount(gen)` / `GetGeneration(obj)` | Oldest generation (2) / inclusive GC counts / object's generation | all |
| `GetTotalMemory(bool)` | Live object bytes, no fragmentation | all |
| `GetTotalAllocatedBytes(precise)` | Process-wide cumulative allocations | .NET Core 3.0 |
| `GetAllocatedBytesForCurrentThread()` | This thread's cumulative allocations | Core 2.1 / Fx 4.8 |
| `GetGCMemoryInfo(GCKind)` / `GetTotalPauseDuration()` | Last-GC statistics / total pause time | Core 3.0 (GCKind in .NET 5) / book: .NET 8 |
| `KeepAlive`, `GCSettings.LargeObjectHeapCompactionMode`, `LatencyMode`, `IsServerGC` | Root liveness, LOH `CompactOnce`, latency, GC flavor (read-only) | Ch 8, 10, 11 |
| `RegisterForFullGCNotification`, `WaitForFullGCApproach/Complete`, `CancelFullGCNotification` | Blocking full-GC notifications | above |
| `AddMemoryPressure` / `RemoveMemoryPressure` | Report unmanaged memory | Ch 7, 12 |
| `Collect(gen, mode, blocking, compacting)`; `TryStartNoGCRegion`/`EndNoGCRegion`/`RegisterNoGCRegionCallback`; `SuppressFinalize`/`ReRegisterForFinalize`/`WaitForPendingFinalizers` | Explicit GC; No-GC regions; finalization | Ch 7; 11; 12 |
| `RefreshMemoryLimit()` | Apply `GCHeapHardLimit[Percent]` and `GCHeapHardLimit{SOH,LOH,POH}[Percent]` set through AppContext | .NET 8 |
| `_RegisterFrozenSegment` / `_UnregisterFrozenSegment` | Native memory as part of the NGCH | private, reflection only |

**GCMemoryInfo**
| Property | Meaning |
|---|---|
| `Index`, `Generation` (0–2), `Compacted`, `Concurrent` | Identity of the last GC |
| `HighMemoryLoadThresholdBytes`, `MemoryLoadBytes`, `TotalAvailableMemoryBytes` | Machine and limit context |
| `HeapSizeBytes`, `FragmentedBytes`, `PromotedBytes`, `TotalCommittedBytes` | Heap after the GC |
| `PinnedObjectsCount`, `FinalizationPendingCount`, `PauseTimePercentage` | Pressure indicators |
| `PauseDurations[2]` | 1 pause for a blocking GC, 2 for a background GC |
| `GenerationInfo[0..4]` | gen0, gen1, gen2, LOH, POH: `Size/FragmentationBefore/AfterBytes` |

**ClrMD key types**
| Type | Key members |
|---|---|
| `DataTarget` | `AttachToProcess(pid, suspend)`, `LoadDump` (ELF core, minidump), `ClrVersions` |
| `ClrInfo` / `ClrRuntime` | `DacInfo`, `CreateRuntime()` / `Threads`, `AppDomains`, `ThreadPool`, `Heap`, `EnumerateHandles()`, `EnumerateClrNativeHeaps()` |
| `ClrHeap` | `CanWalkHeap`, `IsServer`, `SubHeaps`, `Segments`, `EnumerateObjects()`, `GetSegmentByAddress`, `EnumerateRoots()`, `EnumerateFinalizerRoots()` |
| `ClrSubHeap` / `ClrSegment` | `Index`, `HasRegions` / `Kind` (`GCSegmentKind`), `Start/End/Length`, `GetGeneration(addr)` |
| `ClrObject` / `ClrHandle` | `IsValid`, `Type`, `Size`, `AsString()`, `EnumerateReferencesWithFields()` / `HandleKind` (`Pinned`, `AsyncPinned`) |

**Custom GC interfaces**: `IGCToCLR` provides `SuspendEE`/`RestartEE`, `GcScanRoots` and `GcStartWork`/`GcDone`. `IGCHeap` has more than 80 methods, mostly stubs in a custom GC.

## Worked Example
**Why the "Hello world" memory numbers disagree.** A console app reports private bytes ≈ 11.2 MB, working set ≈ 28.8 MB and virtual size ≈ 2.48 TB (reserved), yet `GC.GetTotalMemory(true)` = 87,688 bytes. VMMap shows about 280 kB committed for the GC heap. SOS `!heapstat` shows why: objects take 57,488 (gen0) + 58,552 (gen2) + 32,712 (POH) bytes, free space adds 3,640 + 3,576 bytes (6% SOH fragmentation), and 69,632 bytes are committed per generation.

The lesson: `GetTotalMemory` counts object bytes only. It hides fragmentation and commit overhead. For pressure decisions, use `GCMemoryInfo.HeapSizeBytes`/`TotalCommittedBytes` (.NET 5+) or Process metrics.

## Key Takeaways
1. Match the API to the question: allocations, live size, per-GC efficiency (`GetGCMemoryInfo`), or OS footprint (`Process`).
2. Assert zero-allocation paths in unit tests with `GetAllocatedBytesForCurrentThread`.
3. Log `IsServerGC`, bitness, `ProcessorCount` and `GetConfigurationVariables()` at startup.
4. Use GC notifications only for blocking full GCs, with thresholds tuned against your real workload.
5. On .NET 8+, translate host limits with `AppContext.SetData(name, ulong)` plus `RefreshMemoryLimit()`.
6. Use `DOTNET_GCName=clrgc.dll` to fall back to the segments GC on .NET 8.

## Connects To
- **Ch 3**: PerfView GCStats, SOS `!heapstat`, and dotnet-trace/dotnet-gcmon, which use these same data sources.
- **Ch 4/5**: the NonGC heap that holds literals, and allocation contexts (counter granularity).
- **Ch 7/11/12**: explicit GC and memory pressure; latency modes, No-GC regions and hard limits; finalization and `Gen2GcCallback`.
- **BenchmarkDotNet MemoryDiagnoser**: picks the most precise allocation counter for each runtime.
- **System.Reflection.Metadata**: `GetUserString` over the #US stream lists *all* compiled literals, which helps with secret scanning.
