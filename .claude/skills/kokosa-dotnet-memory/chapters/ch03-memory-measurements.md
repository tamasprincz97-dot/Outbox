# Chapter 3: Memory Measurements

## Core Idea
Memory behavior depends on the runtime context, so diagnose it with runtime measurement rather than static analysis, and start measuring early. No single tool covers everything. Pick tools by their overhead, invasiveness, and precision, and read their output with a correct grasp of statistics and of which "size" or metric they report.

## Frameworks Introduced
- **Rule 5 – Measure GC Early**
  - When to use: From the first deployments in small environments through continuous production monitoring. The same rule applies to response times and context switches.
  - How: Build the habit of collecting GC metrics continuously. On Windows, use performance counters or periodic CLR ETW event analysis. On Linux, automate collection with the CLI tools (dotnet-counters, dotnet-trace). Add automated checks to CI/CD after each build. At a minimum, check selected metrics by hand after each production deployment and compare them with the previous release. Always track two things: (1) **how much memory the process uses and whether it grows without bound**, and (2) **how often and how long the GC runs and whether its overhead is noticeable**.
- **Overhead vs invasiveness assessment**: Ask two questions before you run any tool in production.
  - How: *Overhead* is the slowdown the tool adds, in percent. Below a few percent is fine in production. Orders of magnitude belong on a developer machine only. *Invasiveness* is what you must do to use the tool: restart, recompile, install, or elevate permissions. The ideal tool can be switched on and off live. Always trial a collection configuration in pre-production first.
- **Sampling vs tracing**: These are the two ways tools collect data.
  - How: *Tracing (instrumenting, event-based)* records every event of interest. It is precise but expensive for frequent events such as method entry/exit or every allocation. *Sampling (time-based)* takes periodic snapshots, for example call stacks every 1 ms. Overhead is low but accuracy is statistical, and functions shorter than the sampling interval can be missed.
- **Object-graph analysis: shortest root path, dependency subgraph, retained subgraph**
  - How: Use the *shortest root path* to see what most directly keeps an object alive. Be aware that a cache can create a short but misleading path, while the real owner sits on a longer one. The *dependency subgraph* is everything the object references. The *retained subgraph* is what would actually be freed if the object were removed. Match these to the three size notions in the Reference Tables.
- **Distribution-aware statistics**: Never trust an average alone (Anscombe's quartet).
  - How: Prefer percentiles (p90 and p99 map to SLAs such as "90% under 1 s, 99% under 4 s"), the median (the 50th percentile, an actual sample, robust to outliers), and above all histograms. If the histogram is bimodal or multimodal, report each mode separately and investigate why there are two populations.
- **Little's Law and Amdahl's Law**: Use them to reason about latency and throughput.
  - How: Little's Law is *occupancy = latency × throughput* (stable systems only). Parallelism raises throughput more easily than anything lowers latency, until synchronization costs push latency up. Amdahl's Law caps speedup by the serial fraction (90% parallel means at most 10× faster), and that fraction includes framework, runtime, and GC work.

## Key Concepts
- **Exclusive vs inclusive cost**: In a call tree, exclusive counts only the function itself. Inclusive also counts all its descendants. Trees aggregate all calls, so look both for slow functions and for cheap functions called very often.
- **Shallow / total / retained size**: The object alone, its whole dependency subgraph, or only what its removal would free. Retained is the hardest to compute and is always at most the total size. Always check which size a tool shows.
- **Latency vs throughput**: Latency is the time per action. Throughput is actions per unit of time.
- **Memory dump (core/crash dump)**: A full snapshot of process memory for offline or post-mortem analysis. It is invasive (pauses the process for seconds to minutes) and only a point in time, so compare two or more dumps to find a leak.
- **Heap snapshot (.gcdump)**: Only the managed object graph (types, counts, sizes, references, roots), without field contents or native memory. It is orders of magnitude smaller than a dump. Collecting one triggers a full GC.
- **ETW (Event Tracing for Windows)**: Kernel-buffered, low-overhead (a few percent) event infrastructure built from providers, sessions, controllers, consumers, and ETL files. Sessions are machine-wide per provider, so filter by process yourself. Data survives an application crash, and circular-buffer mode bounds disk use.
- **EventPipe**: .NET Core's cross-platform diagnostic channel (Named Pipes on Windows, Unix Domain Sockets on Linux and macOS). It carries both events and, since 3.0, counters.
- **Microsoft-Windows-DotNETRuntime provider**: GUID `{E13C0D23-CCBC-4E12-931B-D9CC2EEE27E4}`, the same in .NET Framework and .NET Core (once also named ".NET Common Language Runtime"). Its GarbageCollection task has 58 events (44 distinct). The companion provider is `Microsoft-Windows-DotNETRuntimeRundown`.
- **SOS (Son of Strike)**: The WinDbg extension that understands CLR structures. Commands are prefixed with `!` (for example `!threads`). When extensions clash, the one at the top of the `.chain` wins, so scope a command explicitly with `!sos.help`.

## Mental Models
- Think of **performance counters as a slow-refreshing dashboard**. GC counters only update at GC start and end, so a stale "% Time in GC = 50%" can persist while the process is idle. Watch trends and changes, not single values.
- Use **heap snapshots or dumps taken over time, then diffed**, when you suspect a leak. One snapshot shows state. Two show growth.
- Think of **tools as a spectrum** from friendly commercial UIs (fast answers, limited customization) to WinDbg and SOS (unlimited depth, steep learning curve). Most problems are solved at the friendly end, and the rest require "getting grease on your hands," or even writing your own tool on TraceEvent (Ch 15).

## Anti-patterns
- **Premature optimization without measurement**: Wastes effort on code with negligible impact and raises maintenance cost.
- **Relying on static analysis for memory issues**: It lacks execution context and produces noise. A terrible fragment that runs once an hour does not matter.
- **Averaging bimodal data**: Hides two distinct populations, for example responses clustered around 40 ms and 150 ms.
- **Sparse counter sampling**: If samples always land just after full GCs, `% Time in GC` is grossly overstated.
- **Assuming `w3wp#N` counter instances are stable**: When an application pool stops or recycles with overlap, the instances renumber and silently map to different processes.
- **Running `.NET Alloc` (a stack for every allocation) in production**: It forces slow-path allocation and can slow the process by orders of magnitude.
- **Skipping Merge when collecting with PerfView for another machine**: Without the symbol-resolution preparation, most of the data is useless.
- **Loading an extension DLL whose bitness does not match the dump**: Fails with Win32 error `0n193` ("%1 is not a valid Win32 application").

## Code Examples
```bash
dotnet tool install -g dotnet-counters        # then invoke as "dotnet counters"
dotnet counters ps
dotnet counters monitor -p 1234 --counters System.Runtime[gc-heap-size,loh-size,gen-2-size]
dotnet counters collect -p 1234 -o gc.csv --format csv --duration 600 --refresh-interval 1
```
- **What it demonstrates**: Cross-platform counter monitoring. `monitor` is live but mostly good for demos, while `collect` records CSV or JSON for trend analysis.

```bash
dotnet trace collect -p 1234 --profile gc-collect             # very low overhead
dotnet trace collect -p 1234 --clrevents gc+stack --clreventlevel 5
dotnet trace collect --providers Microsoft-Windows-DotNETRuntime:40000001:5 --show-child-io -- C:\Apps\Simulator.exe
dotnet-gcdump collect -p 1234 ; dotnet-dump collect -p 1234 --type Heap ; procdump -ma 1234
perfview /GCCollectOnly /nogui /accepteula /NoV2Rundown /NoNGENRundown /NoRundown /merge:true /zip:true collect
```
- **What it demonstrates**: Event tracing scaled by cost. Keyword `0x40000001` means GC plus Stack, and level 5 is Verbose. `--` launches the process so startup is captured. Then come the three kinds of snapshot (heap graph, dump, full dump) and PerfView's production-safe GC-only session (about 200 MB per day).

```csharp
[ShortRunJob, MemoryDiagnoser]          // GC counts + allocated bytes per op
public class TailCallTest {
   [Params(5, 10, 20)] public int N { get; set; }
   [Benchmark] public long FibonacciRecursive() => Fib(N);
   private long Fib(long n) => n < 3 ? 1 : Fib(n - 2) + Fib(n - 1);
}   // BenchmarkRunner.Run<TailCallTest>();  HardwareCounters diagnoser = cache misses (Windows)
```
- **What it demonstrates**: BenchmarkDotNet handles warmup, overhead subtraction, adaptive iteration counts, percentiles, and multimodal detection. `MemoryDiagnoser` shows allocations and GCs per operation.

## Reference Tables

**.NET Framework counters (`.NET CLR Memory`)**: `# Bytes in all Heaps`, `# Gen 0/1/2 Collections`, `# Induced GC`, `# of Pinned Objects`, `# GC Handles`, `# Total committed/reserved Bytes`, `% Time in GC`, `Allocated Bytes/sec`, `Finalization Survivors`, `Gen 0/1/2 heap size`, `Large Object Heap Size`, `Promoted Memory from Gen 0/1`, `Process ID`. Also `Process\Private Bytes`, `Process\Working Set - Private`. Names are localized to the OS language. Setting the registry value `ProcessNameFormat=2` (under `...\Services\.NETFramework\Performance`) gives `<process>_<pid>` instance names, system-wide.

**.NET Core `System.Runtime` counters**

| Counter | Meaning |
|---|---|
| `gc-heap-size`, `gc-committed` | GC-reported heap size / GC committed memory (MB) |
| `gen-0/1/2-gc-count` | GCs per update interval |
| `time-in-gc` | % time in GC since the last GC |
| `gen-0/1/2-size`, `loh-size`, `poh-size` | Generation and LOH/POH sizes |
| `alloc-rate` | Bytes allocated per interval |
| `gc-fragmentation` | GC heap fragmentation |
| `working-set`, `cpu-usage` | Process memory (MB) and CPU % |
| `exception-count`, `monitor-lock-contention-count`, `threadpool-*` | Exceptions, contention, thread pool |

Other providers: `Microsoft.AspNetCore.Hosting`, `Microsoft-AspNetCore-Server-Kestrel`, `System.Net.Http`, `System.Net.NameResolution`, `System.Net.Sockets`, `System.Net.Security`.

**Key GC ETW events**

| Event | Payload highlights |
|---|---|
| `GCStart_V2` / `GCEnd_V1` | Count, Depth (generation), Reason, Type |
| `GCSuspendEEBegin_V1` / `GCSuspendEEEnd_V1` | Thread suspension start and end, Reason |
| `GCCreateSegment_V1` | Address, Size, segment Type |
| `GCAllocationTick_V4` | Sampled about every 100 kB allocated: TypeName, AllocationKind, HeapIndex, ObjectSize |
| `GCHeapStats_V2` | GenerationSize0–4, TotalPromotedSize0–4, PinnedObjectCount, GCHandleCount, Finalization promoted counts |
| `GCBulkNode` / `GCBulkEdge` / `GCBulkRootEdge` / `GCBulkRootStaticVar` | Heap-walk events used to rebuild the live graph for .gcdump (keywords `0x1980001`, verbose) |

**DotNETRuntime keywords (subset)**: GC `0x1`, GCHandle `0x2`, Jit `0x10`, Contention `0x4000`, Exception `0x8000`, GCHeapDump `0x100000`, GCSampledObjectAllocationHigh/Low `0x200000`/`0x2000000`, GCHeapSurvivalAndMovement `0x400000`, Stack `0x40000000`. Levels: 0 LogAlways, 2 Error, 4 Informational, 5 Verbose. Event definitions live in the manifest `ClrEtwAll.man` (.NET Core repo) or `CLR-ETW.man` (Framework 4.x folder). List providers with `logman query providers [-pid N]`.

**PerfView .NET collection options**

| Option | Cost | Captures |
|---|---|---|
| GC Collect Only | Very low (about 200 MB per day) | GC events only |
| GC Only | Low | Plus allocation stacks sampled every 100 kB |
| .NET SampAlloc | Medium | Profiler-API sample every 10 kB |
| ETW .NET Alloc | Medium–high | `GCSampledObjectAllocation`, slow allocation path |
| .NET Alloc | Very high (orders of magnitude) | Stack for every allocation |
| Additional providers | — | For example `Microsoft-Windows-DotNETRuntime:ExceptionKeyword:Always:@StacksEnabled=true` |

**dotnet-trace profiles**: `cpu-sampling` (default; adds `Microsoft-DotNETCore-SampleProfiler`, no AllocationTick events), `gc-verbose` (GCs plus sampled allocations), `gc-collect` (GCs only, very low overhead), `database`. Output is `.nettrace` (opens in PerfView), or `--format Chromium|Speedscope`.

**Tool chooser**

| Need | Windows | Cross-platform |
|---|---|---|
| Address-space view (reserved/committed, heaps, stacks, images) | VMMap | — |
| Metrics over time | perfmon | dotnet-counters, dotnet-counters-ui |
| Events and GC analysis | PerfView (GCStats view), WPA | dotnet-trace, dotnet-gcmon, GCRealTimeMon, dotnet-gcstats |
| Heap graph and leak diff | PerfView Take Heap Snapshot | dotnet-gcdump (then `report`, VS, PerfView) |
| Full dump | ProcDump (triggers on CPU, memory, counters) | dotnet-dump collect (`--type Full\|Heap\|Mini`, no triggers), ProcDump for Linux |
| Dump analysis | WinDbg + SOS/SOSEX/NetExt/MEX | dotnet-dump analyze (SOS commands without `!`) |
| Trigger a full GC | — | dotnet-fullgc |
| GC region visualization | — | GummyCat (1 square = 1 MB) |
| Micro-benchmarks / IL & JIT asm | dnSpy, ILSpy | BenchmarkDotNet, sharplab.io |

Commercial: Visual Studio (memory usage tool; dump and .gcdump analysis in Enterprise), SciTech .NET Memory Profiler (NmpCore for production), dotMemory (plus dotMemory Unit for memory assertions in CI), ANTS, Intel VTune / AMD CodeAnalyst (hardware counters, false sharing), and APMs (Datadog, Dynatrace, AppDynamics).

**Symbols**: `_NT_SYMBOL_PATH=srv*C:\Symbols*https://msdl.microsoft.com/download/symbols`. **SOS setup**: run `dotnet tool install -g dotnet-sos`, then `dotnet sos install`, then in WinDbg `.load C:\Users\<you>\.dotnet\sos\sos.dll` and verify with `.chain`. Legacy: `.loadby sos clr` / `.loadby sos coreclr`. `.cmdtree <file>` builds a clickable command window.

## Worked Example
**Hunting a leak with PerfView heap snapshots.**
1. **Collect**: Choose Memory ➤ Take Heap Snapshot, filter to the process, and click Dump GC Heap. Freeze is off by default: turning it on pauses the process but gives exact data, while leaving it off (as in production) risks inconsistent data. The result is a `<process>.gcdump` node containing the object graph only.
2. **Inspect**: In Heap Stacks, the By Name tab groups instances by type. Use View Objects (Alt+O) on an entry. On `[static vars]` it lists each static field next to the object it holds, which you can then expand field by field.
3. **Repeat later**: Take a second snapshot after the suspected leak has grown.
4. **Diff**: Open both snapshots, then use Diff and compare against the first. Diff Stacks shows the *difference* per type and per reference path, so types that keep growing rise to the top.
5. **Interpret**: Follow the root paths of the growing types, starting with the shortest, but check whether that path is merely a cache. On Linux, the equivalent is `dotnet-gcdump collect` twice and analysis in VS or PerfView (Scenario 12-2 applies this to an event-handler leak).
Conclusion: one snapshot shows state, while a diff over time reveals growth. A gcdump forces a full GC and emits many events, so with millions of live objects the impact on the application is noticeable.

## Key Takeaways
1. From the first deployment, continuously track memory growth plus GC frequency and duration, and compare every release with the last one (Rule 5).
2. Start production investigations with low-overhead tools: counters, GC Collect Only / `gc-collect` sessions, gcdumps. Escalate to allocation stacks or full dumps only when needed, and test them in pre-production first.
3. Read distributions (percentiles, histograms), never just averages, and split multimodal data.
4. Know which metric you are looking at: shallow, total, or retained size; private bytes vs working set; a stale counter value vs a fresh one.
5. To find leaks, diff two snapshots or dumps taken over time and follow root paths.
6. Use BenchmarkDotNet with `MemoryDiagnoser` for any allocation comparison. Hand-rolled timing loops mislead.

## Connects To
- **Ch 1**: Throughput, latency, and pause time, the measures used to compare GCs.
- **Ch 2**: Private bytes, working set, and RSS defined, and false sharing that only hardware-counter tools reveal.
- **Ch 5**: Performance counters vs ETW accuracy, segment types such as ReadOnlyHeap, and hidden allocations.
- **Ch 7**: GC reasons and the generations seen in `GCStart` events and GCStats.
- **Ch 11**: GC flavors and concurrent GC visible in traces.
- **Ch 12**: Scenario 12-2 (an event-handler leak found with gcdump diffs), finalization counters.
- **Ch 15**: TraceEvent and ClrMD for building your own diagnostics, and the GC APIs behind the counters.
- **PerfView / TraceEvent (Vance Morrison)**: The reference .NET performance tool and its library.
- **Maoni Stephens' realmon (dotnet-gcmon, GCRealTimeMon)**: Live per-GC monitoring.
