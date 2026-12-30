# Chapter 4: Tools and Top-Level GC Metrics
*.NET Memory Performance Analysis, lines 703–914*

## Core Idea
Start from the factors that feed your perf goal, collect a lightweight GCCollectOnly trace (GC Informational events, cheap enough to leave on), and read it in PerfView's GCStats view; use heap snapshots, CPU profiles and allocation traces only when the GC metrics point there.

## Frameworks and Mechanisms

**Tool landscape (705–721).** The right tool can save months. Many tools solve simple problems (a severe, reproducible leak is found by comparing heap snapshots, with no need to care when the heap is measured); few handle the rest. PerfView is built on TraceEvent, which decodes ETW events from the runtime, kernel and other providers; they share one format, so events from different components can be read together. Events are categorised by provider (e.g. runtime), keyword (e.g. GC) and verbosity (Informational = lightweight, Verbose = much heavier). Cost is proportional to event volume; at GC Informational level it is very small and can always be on. On Linux, LTTng or EventPipe replace ETW; TraceEvent reads them, but collection tools differ. PerfView heap snapshots show objects and references (less useful to GC, which ignores types). SoS is a debugging tool (heap stats, object dumps), not a profiler, and does little for GCs.

**How to start (723–746).** Common openings (1) CPU profile and reduce top functions, (2) open a heap snapshot and remove things, (3) capture allocations and remove them, may be flawed: if tail latency comes from long GCs, reducing CPU in your code will not change it. Reason from factors that contribute to the goal. Machine and process memory on Windows: `Memory\Available MBytes`, `Process\Private Bytes`; CPU: `Process\% Processor time`. For CPU, take a short sample profile periodically (e.g. once for a minute every hour) and read aggregated stacks.

**Collecting top-level GC metrics (748–805).**
- `perfview /GCCollectOnly /AcceptEULA /nogui collect`, press `s` in the window to stop.
- Timed (used more often): `perfview /GCCollectOnly /AcceptEULA /nogui /MaxCollectSec:1800 collect` (1800 s = half an hour; /MaxCollectSec works on other command lines too). Output: PerfViewGCCollectOnly.etl.zip, a "GCCollectOnly trace".
- Cover the period that leads up to the problem, not only the problem; if unsure, run it a long time.
- Linux near-equivalent: `dotnet trace collect -p <pid> -o <outputpath with .nettrace extension> --profile gc-collect --duration <in hh:mm:ss format>`. Same GC events, but one already-started process; PerfView collects ETW machine-wide, including processes started later.
- Counters (.NET Framework GC counters, some .NET Core counters via dotnet-counters) sample; events capture every GC. Sampling can be good enough.
- .NET 5 API: `public static GCMemoryInfo GetGCMemoryInfo(GCKind kind);` with `GCKind` Any = 0, Ephemeral = 1 (gen0 or gen1), FullBlocking = 2 (blocking gen2), Background = 3 (always gen2). Ephemeral GCs are much more frequent, BGCs infrequent, full blocking very infrequent; sampling once per second without kinds may never show a BGC, with kinds you always get the last GC of that kind. GCMemoryInfo includes pause time, committed bytes, promoted bytes, compacting or concurrent, and per-generation info.

**GCStats view (807–879).** Open PerfViewGCCollectOnly.etl.zip (double-click, or `PerfView PerfViewGCCollectOnly.etl.zip`), Memory Group > GCStats. Each process lists:
- `Summary`: command line, CLR startup flags, % time paused for GC and more.
- `GC stats rollup by generation`: per gen0/1/2 count, mean/max/total pauses.
- `GC stats for GCs whose pause time was > 200ms`.
- `LOH Allocation Pause (due to background GC) > 200 Msec for this process`: GC limits LOH allocation while a BGC runs; this table lists threads blocked (and for how long) by too much LOH allocation during BGC. Reducing LOH allocations unblocks them.
- `Gen2 GC stats`, `All GC stats`, `Condemned reasons for GCs`, `Finalized Object Counts`.

Summary fields:
- **Commandline**: self-explanatory.
- **Runtime version**: generic and fairly useless; use the FileVersion event in the Events view.
- **CLR Startup Flags**: look for CONCURRENT_GC and SERVER_GC; neither usually means Workstation GC with concurrent disabled, but it can change after the event; .NET Core/.NET 5 do not emit these flags.
- **Total CPU Time / Total GC CPU Time**: 0 unless CPU samples were collected.
- **Total Allocs**: allocations during the trace for this process.
- **MSec/MB Alloc**: Total GC CPU time / total allocated bytes; 0 without CPU samples.
- **Total GC pause**: wall-clock pause, including suspension time.
- **% Time paused for Garbage Collection**: the % Pause time in GC metric.
- **% CPU Time spent Garbage Collecting**: % CPU time in GC; NaN% without CPU samples.
- **Max GC Heap Size**: maximum managed heap size during the trace.

`All GC stats` lists every GC (a link covers those not shown). Columns per topic: **GC Index**, **Pause MSec** (individual pause), **Peak MB** (heap size on GC entry), **After MB** (on exit); others (Gen, Gen0 Alloc MB, Promoted MB, Trigger Reason, Frag %, Suspend Msec) are read in Ch 5 and Ch 6. The HTML table cannot sort: use `Individual GC Events` > `View in Excel` to sort, e.g. by longest pause.

**Other PerfView views (881–913).**
- **CPU Stacks**: lights up with CPU samples. Clear the three highlighted textboxes first and click Update; group by modules via PerfView help if needed.
- **Events**: raw events. Filter textbox with `|` for several strings, e.g. `file|GC/Start` (no space). Double-click an event name for all occurrences; Find (e.g. `coreclr`) shows the exact coreclr.dll version. Use Start/End for time range, Process filter, and Columns to display (also enables sorting on a field).
- **GC Heap Alloc Ignore Free** (Memory group): allocations.
- **Any Stacks**: every event with stacks, for events without a fitting view.
- **Diffing stack views**: CPU Stacks, Heap Snapshot and GC Heap Alloc views diff. Open two traces in one PerfView instance, open the stack view of each, Diff > "with Baseline" (help: "Diffing Two Traces"). Make workloads equal: run the same number of requests, not the same duration, since a faster build handles more requests and allocates differently.

## Key Concepts
- **ETW**: Event Tracing for Windows; time-ordered events from many providers in one format.
- **TraceEvent**: library decoding runtime and kernel events; PerfView's base.
- **GCCollectOnly trace**: PerfView trace of GC Informational events only.
- **GCStats**: PerfView's per-process GC summary and per-GC tables.
- **Peak MB / After MB**: GC heap size on entry / exit of a GC.
- **GCKind**: the GC class `GetGCMemoryInfo` reports on.

## Thresholds and Numbers
| Item | Value | Line |
|---|---|---|
| Periodic CPU profiling example | once for a minute every hour | 746 |
| Timed collection | /MaxCollectSec:1800 | 760 |
| 1800 seconds | half an hour | 762 |
| GetGCMemoryInfo added in | .NET 5 | 770 |
| GCKind values | FullBlocking = 2 | 798 |
| Long-pause table | > 200ms | 823 |
| LOH allocation pause table | > 200 Msec | 825 |
| Example GC 804 Peak | 1,796.84 | 866 |
| Example GC 807 After | 1,707.85 | 869 |

## Diagnostics and Procedures
1. Collect a timed GCCollectOnly trace spanning the run-up to the problem.
2. GCStats > your process > Summary: % Time paused, Total GC pause, Max GC Heap Size, Total Allocs; Startup Flags for Server/Concurrent (Framework only).
3. Rollup by generation and the > 200ms tables: which generation has long pauses; LOH Allocation Pause table for threads blocked during BGC.
4. View in Excel to sort All GC stats by Pause MSec, Peak MB, Promoted MB.
5. Events view, Find `coreclr` on the FileVersion event, for the exact runtime.
6. For allocation or CPU questions, add CPU samples or AllocationTick traces (Ch 5) and use CPU Stacks, GC Heap Alloc or Any Stacks.

## Worked Example
All GC stats rows 804–809: Pause 5.437–7.109 ms, Peak 1,794.52–1,804.95 MB, After 1,707.85–1,762.68 MB. Each ephemeral GC removes tens of MB from a 1.8 GB heap, as designed for young-gen GCs; pauses are steady and short.

## Anti-patterns
- **CPU profile first for tail latency**.
- **Collecting only during the problem**.
- **Trusting Runtime version, or CPU fields without CPU samples**.
- **Diffing equal-duration runs**.
- **Leaving stack-view filter textboxes populated**.

## Key Takeaways
1. First trace: GCCollectOnly with /MaxCollectSec.
2. Linux: `dotnet trace --profile gc-collect`, one running process.
3. Sample in-process per GCKind.
4. Peak/After for size, Pause MSec for individual pauses.
5. Diff traces with equal work.

## Connects To
- **Ch 3**: the metrics collected here.
- **Ch 5**: per-symptom columns, Raw XML and stop triggers.
- **Ch 6**: definitive signs and what to send.
