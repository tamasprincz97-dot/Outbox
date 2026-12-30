# Chapter 11: GC Flavors and Settings

## Core Idea
.NET's GC is application-centric. You pick one of four modes, {Workstation, Server} × {Non-concurrent, Background}, and optionally a latency mode plus a few knobs (heap count, affinity, hard limits, conserve memory, DATAS), and the GC tunes the rest. Start from the default that fits your app type, and change it only after measuring CPU, memory, pause *percentiles*, and business latency on a production-like setup.

## Frameworks Introduced
- **Rule 23 – Choose GC Mode Consciously**
  - Applicability: Moderately popular in general; very important for high-performance code.
  - Justification: You control the number of heaps and GC threads and how aggressive the GC is. Each mode trades CPU and memory against pauses differently.
  - How: (1) Pick the major flavor from the app's nature: server vs. interactive, and whether pauses matter. (2) If performance really matters, benchmark the alternatives (Rule 5 – Measure GC Early, Rule 6 – Measure Your Program), preferably in pre-production. (3) Use percentiles, not averages, for pauses and response times. Related: Scenarios 11-1, 11-2.
- **Rule 24 – Remember About Latency Modes**
  - Applicability: Rather uncommon in general; important for high-performance code.
  - Justification: Latency modes control how willing the GC is to run blocking collections, trading responsiveness for memory growth.
  - How: Set them from code, for bounded periods. The stronger the mode, the shorter the window: `SustainedLowLatency` can last a long time (for example, trading hours or typing bursts); `LowLatency` is for brief critical moments; a NoGC region is the strongest. You can also switch between concurrent and non-concurrent at runtime with `Batch`/`Interactive`. Related: Scenario 11-2 methodology.
- **Background GC anatomy**:
  - **(A) Initial STW phase**: Often runs an ephemeral GC too. Stacks and finalization queues are scanned into a work list.
  - **(B) Concurrent mark**: Handles, then the work list (`BGCDrainMark`), then write-watch-dirtied pages (`BGCRevisit`). Foreground GCs may occur.
  - **(C) Final mark STW phase**: An incremental rescan of all roots plus write watch.
  - **(D) Concurrent sweep**: Gen0/1 first (no foreground GCs allowed), then gen2/LOH/POH (foreground GCs allowed). LOH allocations block only while the LOH itself is being swept (.NET Core 3.1+).
- **Concurrent marking safety**: Mark bits go into a separate **mark array** (1 bit per 16 B, set-only), not the MethodTable pointer. The "lost object" problem, where an already-visited object gains a reference to an unvisited one, is solved by **write watch**: modified objects are revisited. On Windows before .NET 5 this was the OS WriteWatch (4 KB pages); elsewhere, and on Windows since .NET 5, JIT write barriers do it. The costs are floating garbage and revisit work proportional to how often references change.
- **Choosing the GC flavor**: Use the default. The two common exceptions:
  - A web app on a server shared with many apps: Background Server is too heavy; reduce `GCHeapCount` or switch modes.
  - A heavy-processing Windows Service: its default (Background Workstation) may not scale; switch to a Server flavor.

## Key Concepts
- **Workstation GC**: A single heap. GCs are more frequent and smaller, giving a lower footprint. In non-concurrent mode, the GC runs on the triggering user thread at normal priority.
- **Server GC**: One heap and one GC thread per logical CPU (adjustable with `GCHeapCount`). GCs are rarer and parallel, with lower total pause and higher memory. It uses **mark stealing** to balance work across threads.
- **Background GC**: A non-compacting concurrent gen2 GC on dedicated thread(s), with two short STW phases. It permits **foreground GCs** (blocking ephemeral GCs, which may compact or grow the heap) while it runs.
- **Full-blocking GC**: A non-concurrent gen2 GC. It may compact, and it is the most expensive pause.
- **Floating garbage**: Objects that died during concurrent marking but stay alive until the next GC.
- **GC pause time**: Suspend MSec plus Pause MSec in PerfView GCStats, covering the non-concurrent parts only.
- **% GC (% Time in GC)**: GC time, including the concurrent part, divided by time since the last GC. It is misleading across modes and stale when no GC happens.
- **DATAS (Dynamic Adaptation To Application Sizes)**: `GCDynamicAdaptationMode`. It implies `GCConserveMemory=5`, sizes gen0 relative to the other generations, and grows or shrinks the number of Server heaps from metrics over the last 3 GCs (time in GC, allocation-lock contention).
- **Latency level**: `GCLatencyLevel` 0 (memory footprint) or 1 (balance, the default). Levels 2 and 3 are planned only.

## Mental Models
- Think of the four modes as **thread budgets**: Workstation Non-concurrent uses 0 dedicated GC threads, Background Workstation 1, Server Non-concurrent N (one per heap), and Background Server 2N. On a 16-core machine that is 32 GC threads.
- Use Server GC when throughput and tail latency matter and the machine is yours. Use Workstation or Non-concurrent when many processes share the CPUs, for example dense container hosting.
- Think of `% Time in GC` as **mode-relative**: Workstation shows higher values for similar CPU cost, because Server GC parallelizes the same work into shorter wall time.
- Think of low-latency modes as **borrowing against memory**: the gen2 and LOH debt accumulates, so repay it with a controlled GC as soon as the critical window ends.

## Anti-patterns
- **Leaving a heavy-processing Windows Service on the default Workstation GC**: It is a server workload, and Server GC can be much faster.
- **Running dozens of apps on one box, all with Background Server GC**: Threads oversubscribe the CPUs. Use `GCHeapCount`, affinity, or Workstation.
- **Setting `GCSettings.LatencyMode = GCLatencyMode.NoGCRegion`**: It has no effect. Use `GC.TryStartNoGCRegion` and always pair it with `GC.EndNoGCRegion`, otherwise the next start throws `InvalidOperationException`.
- **Entering `LowLatency` without a guaranteed revert**: The heap grows without bound. On .NET Framework, use a CER (`RuntimeHelpers.PrepareConstrainedRegions()` + try/finally); on .NET Core, try/finally is enough.
- **Comparing GC modes by averages or by `% Time in GC` alone**: Use percentiles and business metrics instead.
- **Trusting the config file to tell you the active mode**: `DOTNET_`/`COMPlus_` environment variables override JSON. Check the `Runtime/Start` StartupFlags instead.

## Code Examples
```json
{ "runtimeOptions": { "configProperties": {
    "System.GC.Server": true,
    "System.GC.Concurrent": true,
    "System.GC.HeapCount": 6,
    "System.GC.ConserveMemory": 5
} } }
```
- **What it demonstrates**: The `runtimeconfig.json` form of the main knobs. Equivalent env vars are `DOTNET_gcServer=1`, `DOTNET_GCHeapCount=6`, and so on; env var numbers are hex without the `0x` prefix.

```csharp
if (GCSettings.LatencyMode == GCLatencyMode.NoGCRegion) GC.EndNoGCRegion();
if (GC.TryStartNoGCRegion(totalSize: 1024, disallowFullBlockingGC: true))
{
    try { /* critical, allocation-bounded work */ }
    finally
    {
        try { GC.EndNoGCRegion(); }
        catch (InvalidOperationException) { /* budget was exceeded; log */ }
    }
}
```
- **What it demonstrates**: A safe NoGC region. Without `lohSize`, the budget applies to SOH and LOH separately. With segments, the size must fit in the ephemeral segment(s), otherwise it throws `ArgumentOutOfRangeException`.

```
dotnet-trace collect -p <pid> --providers Microsoft-Windows-DotNETRuntimeRundown:0x80000000001:5
dotnet-trace collect -p <pid> --providers "Microsoft-Windows-DotNETRuntimePrivate:1:5,Microsoft-Windows-DotNETRuntime:1:5"
```
- **What it demonstrates**: The first command reads `Runtime/Start` StartupFlags to get the effective GC mode. The second captures the BGC* events (private provider; keyword 1 = GC, level 5 = verbose).

## Reference Tables

**GC modes**

| | Workstation Non-concurrent | Background Workstation (default for apps) | Server Non-concurrent | Background Server (default for ASP.NET/IIS) |
|---|---|---|---|---|
| Dedicated GC threads | None (runs on triggering thread) | 1 background thread | 1 per heap (= logical CPUs) | 2 per heap |
| Heaps | 1 | 1 | N (`GCHeapCount`) | N |
| Gen2 collection | Always blocking (may compact) | Background (no compaction) or blocking | Blocking, parallel | Background, parallel, or blocking |
| Footprint / pauses | Lowest threads; longest full pauses | Short pauses; occasional blocking GC for fragmentation | Better at fighting fragmentation; no floating garbage | Best pause percentiles; highest CPU and memory |
| Default latency mode | Batch | Interactive | Batch | Interactive |
| LowLatency / SustainedLowLatency | Yes / No | Yes / Yes | No / No | No / Yes |
| Typical use | Many light apps or containers on a saturated box | Interactive UI apps | Saturated web servers, compromise mode | Most server apps; dedicated resource-heavy desktop apps |

**Latency modes (`GCSettings.LatencyMode`, `GCLatencyMode`)**

| Value | Effect | Availability / notes |
|---|---|---|
| `Batch` = 0 | Disables background GC (throughput/memory first) | Default for non-concurrent GC. Background threads: suspended (Server) or destroyed after 20 s (Workstation, `GCTerminateConcurrentThread`) |
| `Interactive` = 1 | Enables background GC and minimizes individual pauses | Default for concurrent GC; creates threads (`GCCreateConcurrentThread`); Workstation enables GC time tuning |
| `LowLatency` = 2 | No gen2 GCs at all, except on low system memory or explicit `GC.Collect` | Workstation only; very short windows |
| `SustainedLowLatency` = 3 | No *blocking* full GCs; ephemeral and background GCs allowed | Workstation and Server; requires concurrent GC enabled at startup (.NET 4.5+); used by Roslyn while the user types |
| `NoGCRegion` = 4 | No GC within the allocation budget | Only through `GC.TryStartNoGCRegion` / `GC.EndNoGCRegion` (.NET 4.6+) |

**Configuration knobs**

| Purpose | runtimeconfig.json | Env var (`DOTNET_` / `COMPlus_`) | app.config `<runtime>` |
|---|---|---|---|
| Server GC | `System.GC.Server` | `DOTNET_gcServer` | `<gcServer enabled="true"/>` |
| Concurrent/background GC | `System.GC.Concurrent` | `DOTNET_gcConcurrent` | `<gcConcurrent enabled="true"/>` |
| Heap/GC-thread count (Server) | `System.GC.HeapCount` | `DOTNET_GCHeapCount` | `<GCHeapCount enabled="6"/>` |
| Thread affinity mask / ranges | `System.GC.HeapAffinitizeMask` / `System.GC.HeapAffinitizeRanges` | `DOTNET_GCHeapAffinitizeMask` / `DOTNET_GCHeapAffinitizeRanges` | `<GCHeapAffinitizeMask>` |
| Disable affinity | `System.GC.NoAffinitize` | `DOTNET_GCNoAffinitize` | `<GCNoAffinitize>` |
| Use all CPU groups (Windows) | `System.GC.CpuGroup` | `DOTNET_GCCpuGroup` | `<GCCpuGroup>` |
| Heap hard limit (absolute / %) | `System.GC.HeapHardLimit` / `System.GC.HeapHardLimitPercent` | `DOTNET_GCHeapHardLimit` / `DOTNET_GCHeapHardLimitPercent` | n/a |
| Per-heap limits | `System.GC.HeapHardLimitSOH`/`LOH`/`POH` (+`Percent`) | `DOTNET_GCHeapHardLimitSOH`/`LOH`/`POH` (+`Percent`) | n/a |
| High memory load threshold | `System.GC.HighMemoryPercent` | `DOTNET_GCHighMemPercent` | n/a |
| Conserve memory (0–9) | `System.GC.ConserveMemory` | `DOTNET_GCConserveMemory` | `<GCConserveMemory>` (4.8+) |
| DATAS | `System.GC.DynamicAdaptationMode` | `DOTNET_GCDynamicAdaptationMode` | n/a |
| Large pages (experimental) | n/a | `DOTNET_GCLargePages` | n/a |
| Latency mode / level | n/a | `DOTNET_GCLatencyMode` / `DOTNET_GCLatencyLevel` | n/a |

**Defaults and thresholds**

| Item | Value |
|---|---|
| Container heap limit | 75% of the container memory limit (OOM beyond it); adjustable at runtime with `GC.RefreshMemoryLimit()` (.NET 8) |
| High memory load | 90% physical (90–97% on machines with > 80 GB RAM) |
| `GCConserveMemory` = N | Gen2+LOH fragmentation cap = (10 − N)/10 (7 gives 30%); LOH is compacted only if total fragmentation also exceeds the cap |
| Alarming GC CPU (web apps) | Sustained > 10% |
| Alarming pause | Frequent single pauses of tens of ms |
| Large pages | Require a hard limit (error `0x8013200E`); set all three per-heap limits, otherwise `0x8013200D` (`GCHeapHardLimit` commits twice); Windows needs `SeLockMemoryPrivilege` |
| Single logical CPU | Always Workstation GC |

## Worked Example
**Scenario 11-2, benchmarking the GC modes (nopCommerce in Docker).** *Problem*: Which of the four modes suits this web app? *Tools*: For each mode, set the env vars, start fresh, warm up, and run a JMeter load test. Inside the container, collect `dotnet-counters collect` (CSV: CPU Usage, % Time in GC since last GC, GC Heap Size) and `dotnet-trace` with the `gc-collect` profile (PauseMSec, exported through PerfView GCStats "View in Excel"). Merge with JMeter's Summary Report in pandas. *Data*: Server modes used much more CPU and memory; concurrent vs. non-concurrent changed memory little. `% Time in GC` looked *worse* for Workstation, an artifact of single-threaded GC. Full-GC pauses were worst in Workstation Non-concurrent, then Server Non-concurrent, then the background modes. Pause percentiles were best for Background Server, while Workstation Non-concurrent degraded badly above p99. Response times were better with Server GC. Long request processing hid pauses for most endpoints, but one cart endpoint suffered under Workstation Non-concurrent. *Conclusion*: Here Server GC wins on latency at a clear CPU and memory cost. The method (percentiles plus business metrics, near production) transfers; the numbers do not.

**Other scenarios**
- **11-1**: Verify the effective GC settings in production from `Microsoft-Windows-DotNETRuntimeRundown/Runtime/Start` StartupFlags: `CONCURRENT_GC`=0x1, `SERVER_GC`=0x1000, `HOARD_GC_VM`=0x2000. Background Server shows both of the first two flags; Workstation Non-concurrent shows none. Use PerfView, `dotnet-trace`, or `etrace --other Microsoft-Windows-DotNETRuntimeRundown --event Runtime/Start --pid=<pid>`.

## Key Takeaways
1. Keep the defaults (Background Workstation for apps, Background Server for ASP.NET) unless measurements say otherwise. Verify the *effective* mode through StartupFlags, not the config file.
2. On shared or dense hosts, rein in Server GC with `GCHeapCount`, `GCHeapAffinitizeMask`/`GCHeapAffinitizeRanges`/`GCNoAffinitize`, or try DATAS (`GCDynamicAdaptationMode`) so the heap count adapts to load.
3. In containers, remember the 75% heap cap. Tune `GCHeapHardLimit`/`GCHeapHardLimitPercent` if native code gets OOM-killed or the managed heap is starved.
4. Trade CPU for footprint with `GCConserveMemory` (1–9). It is also the main way to get automatic LOH compaction.
5. Wrap latency-mode changes in bounded, guaranteed-revert code. Prefer `SustainedLowLatency` over `LowLatency`, and pair every `TryStartNoGCRegion` with `EndNoGCRegion`.
6. Benchmark modes with pause *percentiles*, CPU, heap size, and client response times together. Treat `% Time in GC` relative to the mode.

## Connects To
- **Ch 3**: Measurement tools; beware of averages.
- **Ch 5**: Segment sizes per mode, VM hoarding, WriteWatch.
- **Ch 7**: Static data, latency levels, GC time tuning.
- **Ch 8–10**: What foreground (blocking) GCs do.
- **Ch 15**: `GC.GetConfigurationVariables`, `GC.RefreshMemoryLimit`, GC notifications.
- **Microsoft Learn**: "Runtime configuration options for garbage collection" is the authoritative list of knobs.
