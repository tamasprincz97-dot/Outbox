---
name: maoni-dotnet-memory-analysis
description: Diagnose .NET GC and memory performance from traces using Maoni Stephens's mem-doc. Use for GC pauses, allocation and promotion, managed retention, heap footprint, and PerfView or dotnet-trace evidence.
---

<!-- argument-hint: [topic, term, or chapter number] -->

# .NET Memory Performance Analysis
**Author**: Maoni Stephens | **Source**: github.com/Maoni0/mem-doc, doc/.NETMemoryPerformanceAnalysis.md | **Chapters**: 6 | **Generated**: 2026-11-19

## How to Use This Skill
- **Without arguments**: the core frameworks below.
- **With a topic or term**: find it in the Topic Index, read that chapter file, then answer.
- **With a chapter** (`ch05`): read that chapter file.

Read the chapter file before answering anything not stated in the core section.

---

## Core Frameworks and Mental Models

### The method: goal, impact, then GC metric
- Name the perf goal first: memory footprint, throughput or tail latency; with several, decide precedence (Ch 1).
- Measure the impact of each factor on the metric, not just the metric. For requests near P95: total GC pauses observed by those requests / their total latency. A 10% result means other factors dominate (Ch 1).
- Factors for P95 can differ from P99 or P99.99; compute impact per percentile (Ch 1).
- Pick the GC metric by goal: throughput → % Pause time in GC (maybe % CPU time in GC); tail latency → individual GC pauses; footprint → GC heap size histogram (Ch 3).
- Read GC metrics around the incident, not as a day average diluted by idle time (Ch 3).
- A well-behaved app has < 5% pause time in GC under active load; at 3% GC is not worth concentrating on (Ch 3).
- Correlate pause intervals with the request population and SLO window. Prioritize pauses that contribute to the percentile under investigation. (Ch 3)
- For footprint, compare process private committed bytes with GC heap committed bytes first; if the GC heap is a small share, look elsewhere (Ch 2, Ch 3).
- After a .NET, OS or environment upgrade, do not assume the GC changed: libraries change far more (Ch 1, Ch 6).

### The one rule
- What survives usually determines how much work a GC does; what does not survive usually determines how often a GC is triggered (Ch 2).
- You cannot have both a very high allocation rate and a very high survival rate; you would run out of memory (Ch 2).
- GC work, and roughly GC duration, is proportional to survivors (promoted bytes). Duration is only roughly proportional because GC threads share cores with other threads and processes (Ch 2).

### Budgets and generations
- The allocation budget is how much allocation GC allows before the next GC; it exists per generation (gen0, gen1, gen2, LOH) and, under Server GC, per heap (Ch 2).
- Gen0 survivors consume gen1's budget; gen1 survivors consume gen2's. Higher survival gives a bigger budget, so the generation is collected less often (Ch 2).
- An object in genX can only be reclaimed by a genX GC; a generation not collected is entirely live (Ch 2).
- LOH objects (>= 85000 bytes) are logically gen2; exhausting the LOH budget triggers a gen2 GC (Ch 2).
- Reducing allocations is worth it only if it changes app performance; replacing allocations with something else may not reduce GC work (Ch 2).

### Measuring heap size correctly
- Measure heap size on GC entry (Peak) and exit (After), never by timer (Ch 2, Ch 4).
- Committed exceeds the post-GC heap by about the gen0 budget, large under Server GC (e.g. 32 heaps x 50 MB = 1.6 GB) (Ch 2).
- Fragmentation counts in heap size and is used for younger survivors; lots of gen2 free space right after a BGC is normal (Ch 2).
- A managed memory leak is a user root referencing ever more objects; detect it by gen2 promoted bytes over time, or by inducing full blocking GCs at equal-usage points in development. Fragmentation is never a leak (Ch 2, Ch 5).
- After a full blocking GC, whatever remains is held by user roots (stack, GC handles, finalize queue) (Ch 2, Ch 6).

### GC flavours and their costs
- Ephemeral (gen0/gen1) GCs are always blocking; gen2 GCs are BGCs (concurrent, short pauses, sweep only) or full blocking (compacting) (Ch 2).
- The source describes classic Server GC with dedicated heaps and high-priority GC threads. The effective heap count depends on runtime and configuration. DATAS, enabled by default starting with .NET 9, can adapt the heap count to the workload. Check the effective settings and trace before estimating memory per heap. (Ch 2, [DATAS documentation](https://learn.microsoft.com/en-us/dotnet/standard/garbage-collection/datas))
- High memory load (default 90% under 80 GiB, between 90% and 97% above) makes GC favour full blocking GCs (Ch 2).
- Pinning: pin early, pin in batches, or use the POH (.NET 5) (Ch 2).
- Finalizable objects found dead are promoted to run their finalizers, delaying reclamation; `GC.SuppressFinalize` avoids it (Ch 2).
- Handles and finalizers are "not mainline": with a GC problem and many of them, suspect them (Ch 2).

### Collecting and reading data
- First trace: `perfview /GCCollectOnly /AcceptEULA /nogui /MaxCollectSec:N collect`, covering the run-up to the problem; on Linux `dotnet trace collect --profile gc-collect` for one running process (Ch 4).
- In process, sample with `GC.GetGCMemoryInfo(GCKind)` per kind so rare BGCs and full blocking GCs are seen (Ch 4).
- GCStats: Pause MSec = individual pause, Peak MB = entry size, After MB = exit size, Gen 0N/1N/2N/2B/F/I, Promoted, Suspend Msec, Trigger Reason, Condemned reasons. CPU fields need CPU samples (Ch 4, Ch 5).
- Diff runs with the same number of requests, not the same duration (Ch 4).
- Counters sample; "% Time in GC" is since the last GC, not an average (Ch 4, Ch 6).

### Diagnosis by symptom
- Too many GCs: measure allocations (Gen0 Alloc MB, AllocationTick stacks, memset cost), check Trigger Reason; AllocSmall is normal, AllocLarge dominant is a problem, Induced is a red flag (Ch 5).
- Long pauses: rule out a leak, find which kind is long (ephemeral, 2N, BGC), then compare pause with Promoted; for a 2N check Condemned Reasons (memory load, gen2 fragmentation) before snapshotting (Ch 5).
- Ephemeral promotion jumps: old-generation references keep young objects alive (MarkOldGen); null out unneeded references from gen2/LOH objects (Ch 5).
- Long pause with normal promotion: stop-trigger trace (StopOnGCOverMsec, StopOnGCSuspendOverMSec, StopOnBGCFinalPauseOverMSec), then CPU Stacks across all processes (Ch 5).
- Large heap: Peak large but After not → too much gen0 allocation per GC (GCGen0MaxBudget, rarely advised); After large → survival or pins; mostly BGCs → gen2 Frag % on BGC entry, fine up to 15%, bad at 70% or 80% → GCConserveMemory (Ch 5).
- Still want smaller: container limit, GCHeapHardLimit/GCHeapHardLimitPercent, lower GCHighMemPercent (Ch 5).

### Definitive signs
- Suspension in the 10s or 100s of ms (normal is way under 1ms) (Ch 6).
- A GC promoting the same as its neighbours but taking far longer (Ch 6).
- Most GCs full blocking; most commonly induced (2NI) (Ch 6).

---

## Chapter Index
| # | Title | Lines | Key frameworks |
|---|---|---|---|
| [ch01](chapters/ch01-approach-to-performance-work.md) | Approach to Performance Work | 1–273 | Three perf goals, don't guess measure, impact of factors, GC impact of P95, framework vs user code |
| [ch02](chapters/ch02-memory-and-gc-fundamentals.md) | Memory and GC Fundamentals | 274–634 | Virtual memory, memory load, allocation budget, generations, LOH, BGC, segments, Server GC, one rule, roots, pinning, finalizers, leaks, suspension |
| [ch03](chapters/ch03-when-to-worry.md) | Know When to Worry | 635–702 | Table 3 goal-to-metric, % pause vs % CPU time in GC, < 5% rule |
| [ch04](chapters/ch04-tools-and-top-level-gc-metrics.md) | Tools and Top-Level GC Metrics | 703–914 | PerfView/TraceEvent/ETW, GCCollectOnly and dotnet-trace commands, GetGCMemoryInfo and GCKind, every GCStats table and Summary field, Peak/After/Pause columns, CPU Stacks, Events, Any Stacks, diffing |
| [ch05](chapters/ch05-high-pause-time-in-gc.md) | High Pause Time in GC and Large GC Heap Size | 915–1396 | Procedure A too many GCs (Gen0 Alloc MB, FinalYoungestDesired, AllocationTick, memset cost, Trigger Reason, Condemned reasons); Procedure B long pauses (leak check, heap snapshots, MemoryLoad, MarkOldGen, GC event sequence, stop triggers, CPU interference, suspension); Procedure C large heap (OOM, Peak vs After, pins, BGC-entry fragmentation, GCConserveMemory, hard limits) |
| [ch06](chapters/ch06-definitive-signs-what-to-collect-faq.md) | Definitive Signs, What to Collect, FAQ | 1397–1671 | Three definitive signs with columns and numbers, FileVersion commands, environment and perf data to send, FAQ answers (upgrade regressions, uncollected objects, OS differences, % Time in GC counter, getting help) |

## Topic Index
- **% CPU time in GC** → ch03, ch04
- **% Pause time in GC** → ch03, ch04
- **% Time in GC counter** → ch06
- **2N / 2B / 2NI** → ch05, ch06
- **AllocationTick** → ch05
- **AllocLarge** → ch05
- **AllocSmall** → ch05
- **Allocation budget** → ch02, ch05
- **Allocation cost / memory clearing** → ch02, ch05
- **Allocations, measuring** → ch02, ch05
- **Any Stacks view** → ch04, ch05
- **AsyncPinned handles** → ch02, ch06
- **Background GC (BGC)** → ch02, ch05
- **BGC event sequence** → ch05
- **Bookkeeping memory** → ch02, ch05
- **Committed bytes** → ch02, ch05
- **Compacting vs sweeping** → ch02
- **Condemned reasons** → ch04, ch05
- **Containers** → ch02, ch05
- **CPU Stacks view** → ch04, ch05
- **Demotion** → ch02
- **Diffing traces** → ch04, ch05
- **dotnet trace** → ch04
- **Dumps** → ch05, ch06
- **Environment to report** → ch06
- **Ephemeral GC** → ch02, ch05
- **Ephemeral segment** → ch02
- **Gen0 Alloc MB** → ch05
- **Gen0 / Gen2 Frag %** → ch02, ch05
- **ETW** → ch04
- **Events view** → ch04, ch05
- **EventPipe / LTTng** → ch04
- **ExtraGen0Commit** → ch05
- **FileVersion of the runtime** → ch04, ch06
- **FinalYoungestDesired** → ch05
- **Finalizers** → ch02, ch06
- **Foreground GC** → ch05
- **Fragmentation** → ch02, ch05
- **Full blocking GC** → ch02, ch05, ch06
- **GC handles** → ch02, ch06
- **GC impact of P95** → ch01
- **GC.Collect / induced GC** → ch02, ch05, ch06
- **GCCollectOnly trace** → ch04
- **GCConserveMemory** → ch05
- **GCGen0MaxBudget** → ch05
- **GCHandle events / Pinned Stacks** → ch05
- **GCHeapHardLimit** → ch05
- **GCHighMemPercent** → ch02, ch05
- **GCKind** → ch04
- **GCLOHThreshold** → ch02
- **GCStats view** → ch04, ch05, ch06
- **GCStats Summary fields** → ch04
- **GCTriggered event** → ch05
- **Generational Aware view** → ch05
- **Generations** → ch02
- **GetGCMemoryInfo** → ch04, ch05
- **GetTotalAllocatedBytes** → ch05
- **Heap size measurement** → ch02, ch04
- **Heap snapshot** → ch04, ch05
- **IncPats / CPU interference** → ch05
- **High memory load** → ch02, ch05
- **JIT lifetime extension** → ch02, ch06
- **Large heap size** → ch05
- **LOH** → ch02, ch05
- **LOH allocation pause during BGC** → ch04
- **Managed memory leak** → ch02, ch05
- **MarkOldGen / MarkStack / MarkFQ / MarkHandles** → ch05
- **Max Dump K Objs / Freeze** → ch05
- **memset_repmovs** → ch05
- **Mainline GC scenario** → ch02
- **OOM** → ch02, ch05
- **OS differences** → ch06
- **Peak MB / After MB** → ch04, ch05
- **Perf goals** → ch01, ch03
- **PerfView** → ch04
- **Pinning** → ch02, ch05
- **Pre-sizing collections** → ch05
- **POH** → ch02
- **Promoted bytes** → ch02, ch05
- **Provisional mode** → ch06
- **Raw Data XML** → ch05
- **Reducing allocations** → ch02
- **Server GC** → ch02, ch05
- **SoS** → ch04, ch05
- **Standalone GC dll** → ch06
- **Stop triggers** → ch05
- **SuppressFinalize** → ch02
- **Suspension** → ch02, ch05, ch06
- **SuspendForGCPrep** → ch05
- **SustainedLowLatency** → ch02
- **Tail latency** → ch01, ch03
- **ThreadTime trace** → ch05
- **Throughput** → ch01, ch03
- **TraceEvent** → ch04
- **Trigger Reason** → ch05
- **Upgrade regression** → ch01, ch06
- **View in Excel** → ch04
- **User roots** → ch02, ch06
- **Virtual memory** → ch02
- **Workstation GC** → ch02

## Supporting Files
- [glossary.md](glossary.md): key terms with definitions
- [patterns.md](patterns.md): techniques and procedures
- [cheatsheet.md](cheatsheet.md): decision rules, formulas and thresholds

---

## Scope & Limits
- The document covers .NET Framework and .NET Core, and recommends .NET Core for the latest memory improvements. Version-specific notes run from .NET Core 3.0 through .NET 5 and .NET 6 (one Linux example shows a .NET 7 build); nothing is specific to .NET 10, so check version-dependent advice (e.g. "upgrade to .NET 5" fixes, missing CLR startup flags) against current runtimes by measurement.
- It describes itself as a living document that mostly focuses on Windows; Linux material is limited (dotnet-trace, LTTng/EventPipe, a few commands). The primary tool is PerfView with ETW; SoS, windbg, dotnet-counters and GC APIs appear secondarily.
- The memory layout described is segment-based.
- Screenshots and figures in the source were not read; their content is taken from surrounding text only.
- The source is the GC architect's guideline for analysis, not reference documentation for configs, events or APIs.
