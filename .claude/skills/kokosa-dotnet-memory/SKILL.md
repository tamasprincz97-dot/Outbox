---
name: kokosa-dotnet-memory
description: "Knowledge base from \"Pro .NET Memory Management, 2nd Edition\" by Konrad Kokosa, Christophe Nasarre and Kevin Gosse. Use when applying the authors' 26 rules and mental models for .NET GC internals (generations, SOH/LOH/POH, regions, mark/plan/sweep/compact), allocation reduction, memory-leak and GC-pause diagnosis (dotnet-counters, dotnet-trace, dotnet-gcdump, PerfView, WinDbg/SOS), GC modes and settings, finalization/IDisposable, Span<T>/Memory<T>, or referencing the book's chapters."
---

<!-- argument-hint: [topic, rule number, framework name, or chapter number] -->

# Pro .NET Memory Management — For Better Code, Performance, and Scalability (2nd Ed.)
**Authors**: Konrad Kokosa, Christophe Nasarre, Kevin Gosse (Apress, 2024) | **Pages**: ~741 | **Chapters**: 15 | **Covers**: .NET Framework 4.7+, .NET Core 3.0 – .NET 8 | **Generated**: 2026-10-26

## How to Use This Skill

- **Without arguments**: load the core frameworks and rules below.
- **With a topic**: for example `card tables`, `pinning`, `DATAS`, `finalizers`. I find and read the relevant chapter.
- **With a chapter**: for example `ch09`. I load that chapter file.
- **With a rule**: for example `Rule 18`. I explain it, including its chapter context.
- **Browse**: ask "what chapters do you have?"

When a question goes beyond the Core section, I read the matching chapter file before answering. For quick decisions, read [cheatsheet.md](cheatsheet.md) first.

---

## Core Mental Models

**1. Measure before you touch anything.** Rules 5 and 6 come first. Escalate cheapest-first: trends (`dotnet-counters`), then events (`dotnet-trace --profile gc-collect` → PerfView GCStats), then a heap graph (`dotnet-gcdump`), then a full dump (`dotnet-dump`/WinDbg + SOS). Judge with percentiles, not averages. GC counters update only when a GC runs.

**2. The heap map.** Think of the managed heap as partitioned on four axes:
- **Size**: the SOH, and the LOH for objects ≥ 85,000 B. The LOH is logically gen2, swept rather than compacted unless you ask.
- **Lifetime**: gen0 → gen1 → gen2. Gen0 and gen1 are the ephemeral generations.
- **Kind**: the POH (.NET 5+) for pinned arrays, and the NonGC/frozen heap (.NET 8) for immortal literals and Type objects.
- **Physical**: segments before .NET 7; regions from .NET 7 (basic 4 MB, large 32 MB).

Old-to-young references are tracked with a **card table** filled in by the JIT **write barrier**. That lets an ephemeral GC avoid scanning gen2.

**3. Allocation is cheap; survival is expensive.** The SOH allocates with a bump pointer inside a per-thread allocation context. The UOH (LOH+POH) uses free lists and always takes the slow path plus zeroing. GC work scales with what *survives* and how many references must be fixed, not with garbage. Every byte you allocate spends the **allocation budget**, and exhausting it triggers the next GC. So reduce allocation rate in hot paths, and above all avoid objects that die *after* reaching gen2.

**4. The GC cycle.** Most GCs are triggered by an exhausted budget; the rest by an explicit call, low memory, or internal reasons. Then:
1. The GC picks the **condemned generation**: the oldest generation whose budget is exhausted, adjusted by card efficiency, fragmentation and provisional mode.
2. **EE suspension** brings every thread to a safe point.
3. **Mark** runs from the roots. Roots are stack slots (the JIT reports only *live* slots, so **eager root collection** applies), GC handles, the finalization queue and cards.
4. **Plan** groups objects into plugs and gaps, computes relocation, and decides between sweep and compact.
5. **Sweep** (gaps become free-list items) or **Relocate + Compact** (fix every reference, then slide plugs down).
6. Threads resume, and the survival rate sets the next budget.

Pinned plugs cause **demotion** and fragmentation.

**5. GC flavors.** Workstation (one heap) vs Server (one heap and GC thread per core) × non-concurrent vs Background (concurrent, non-compacting gen2). Since .NET 9 Server GC uses DATAS by default: it starts with one heap and changes the number with the load. `GCDynamicAdaptationMode=0` or a fixed `GCHeapCount` brings back a fixed number, and a process that may use only one CPU gets Workstation GC. Latency modes (Batch, Interactive, LowLatency, SustainedLowLatency, NoGCRegion) adjust behavior temporarily. In containers the heap hard limit defaults to 75% of the memory limit. `GCConserveMemory` and DATAS trade CPU for a smaller footprint.

**6. Object lifetime ≠ resource lifetime.** The GC reclaims memory, not handles. Use `IDisposable`/`IAsyncDisposable` with `SafeHandle` for deterministic cleanup. Finalizers are a slow safety net: they cost ~40× at allocation, survive at least one extra GC, and run on a single finalizer thread. Weak references, dependent handles and `ConditionalWeakTable` give you lifetime control without leaks.

**7. Leaky abstractions win in hot paths.** Use structs, `in`/`ref`, ref returns, `Span<T>`/`stackalloc`, `ArrayPool`, `ValueTask` and data-oriented layouts (SoA, ECS) to remove allocations and cache misses. Keep this at the infrastructure level and only where measurements point.

## The 26 Rules (exact names)

**Foundations & hardware**
- Rule 1 – Educate Yourself (ch01)
- Rule 2 – Random Access Should Be Avoided, Sequential Access Should Be Encouraged (ch02)
- Rule 3 – Improve Spatial and Temporal Data Locality (ch02)
- Rule 4 – Consider More Advanced Possibilities (ch02)

**Measurement**
- Rule 5 – Measure GC Early (ch03)
- Rule 6 – Measure Your Program (ch04)
- Rule 7 – Do Not Assume There Is (No) Memory Leak (ch04)

**Types & data**
- Rule 8 – Consider Using Struct (ch04)
- Rule 9 – Consider Using String Interning (ch04): only for many long-lived duplicates
- Rule 10 – Avoid Boxing (ch04)

**Heap shape**
- Rule 11 – Monitor Generation Sizes (ch05)
- Rule 12 – Avoid Unnecessary Heap References (ch05)
- Rule 13 – Monitor Segment Usage (ch05)

**Allocation**
- Rule 14 – Avoid Allocations on the Heap in Hot Paths (ch06)
- Rule 15 – Avoid Excessive UOH Allocations (ch06): pool large arrays
- Rule 16 – Allocate on the Stack When Appropriate (ch06): stackalloc ≤ ~1 KB

**GC behavior**
- Rule 17 – Watch Runtime Suspensions (ch10): > 1 ms is suspicious
- Rule 18 – Avoid Mid-Life Crisis (ch10)
- Rule 19 – Avoid Old Generation and LOH Fragmentation (ch10)
- Rule 20 – Avoid Explicit GC (ch10)
- Rule 21 – Avoid Memory Leaks (ch10)
- Rule 22 – Use Pinning Carefully (ch10): prefer the POH, or pin briefly

**Configuration**
- Rule 23 – Choose GC Mode Consciously (ch11)
- Rule 24 – Remember About Latency Modes (ch11)

**Lifetime**
- Rule 25 – Avoid Finalizers (ch12)
- Rule 26 – Prefer Explicit Cleanup (ch12)

## Default Moves

- **Leak suspected**: confirm the growth survives compacting gen2 GCs. Classify it as managed, native or loader memory. Then diff two gcdumps and follow root paths (statics, events, DI containers, timers). Don't start from `string`.
- **High GC time**: look at condemned reasons, gen2 deaths (mid-life crisis), induced GCs, suspension times, finalizers and LOH fragmentation, in that order.
- **Allocation hot spot**: get allocation stacks (`gc-verbose` or AllocationTick). Then remove the hidden allocations: closures, boxing via interfaces, `params`, LINQ, string concatenation, struct enumerators lost through `IEnumerable<T>`, and `Task` results that could be `ValueTask`. On .NET 10 measure the bytes first: after tier 1 the JIT already keeps some of these off the heap, for example the enumerator of a `foreach` over `IEnumerable<T>` that only ever gets one array type (but a generic method called with a reference type such as `string` still allocated 32 bytes per call), a box that goes no further than an inlined method, and a small array of constant length that does not escape.
- **Container memory**: set or verify `GCHeapHardLimit*`. Consider Workstation GC, `GCHeapCount`, `GCConserveMemory` or DATAS. Watch for native memory that sits outside the GC limit.

---

## Chapter Index

| # | Title | Key Frameworks |
|---|-------|----------------|
| [ch01](chapters/ch01-basic-concepts.md) | Basic Concepts | Mutator/Allocator/Collector, stack vs heap, reference counting vs tracing, conservative vs precise, Rule 1 |
| [ch02](chapters/ch02-low-level-memory-management.md) | Low-Level Memory Management | cache lines, locality, false sharing, virtual memory reserve/commit, Windows/Linux layout, NUMA, large pages, Rules 2–4 |
| [ch03](chapters/ch03-memory-measurements.md) | Memory Measurements | sampling vs tracing, latency vs throughput, counters, ETW/EventPipe, PerfView, dotnet-trace/counters/gcdump/dump/gcmon, WinDbg/SOS, BenchmarkDotNet, Rule 5 |
| [ch04](chapters/ch04-dotnet-fundamentals.md) | .NET Fundamentals | process memory regions, Scenarios 4-1..4-6, ALC unloading, type system, value vs reference types, object layout, strings & interning, boxing, statics, Rules 6–10 |
| [ch05](chapters/ch05-memory-partitioning.md) | Memory Partitioning | SOH/LOH/POH/NonGC, generations, remembered sets, card tables & bundles, segments vs regions, Rules 11–13 |
| [ch06](chapters/ch06-memory-allocation.md) | Memory Allocation | bump pointer, free lists, allocation context, UOH allocation, heap balancing, OOM, stackalloc, ArrayPool/ObjectPool/RecyclableMemoryStream/ValueTask, hidden allocations, string building, Rules 14–16 |
| [ch07](chapters/ch07-gc-introduction.md) | GC – Introduction | GC step by step, allocation budget, condemned generation, triggers, explicit GC, EE suspension, hard limit, provisional mode, servo tuning |
| [ch08](chapters/ch08-gc-mark-phase.md) | GC – Mark Phase | roots, eager root collection, GC info, pinned locals, handle roots, leak analysis, generational aware analysis |
| [ch09](chapters/ch09-gc-plan-phase.md) | GC – Plan Phase | plugs & gaps, brick table, pinning, demotion, compaction decision, special regions |
| [ch10](chapters/ch10-gc-sweep-compact.md) | GC – Sweep and Compact | sweep, relocate, sliding compaction, LOH CompactOnce, Rules 17–22 |
| [ch11](chapters/ch11-gc-flavors-settings.md) | GC Flavors and Settings | Workstation/Server × concurrent, background GC, latency modes, config knobs, DATAS, large pages, Rules 23–24 |
| [ch12](chapters/ch12-object-lifetime.md) | Object Lifetime | finalization internals, resurrection, Disposable pattern, SafeHandle, weak references, weak event pattern, Rules 25–26 |
| [ch13](chapters/ch13-miscellaneous-topics.md) | Miscellaneous Topics | dependent handles, ConditionalWeakTable, thread-local storage, managed pointers/ref, readonly & ref structs, inline arrays, struct layout, unmanaged/blittable |
| [ch14](chapters/ch14-advanced-techniques.md) | Advanced Techniques | Span<T>, Memory<T>, IMemoryOwner<T>, Unsafe, data-oriented design, ECS, System.IO.Pipelines |
| [ch15](chapters/ch15-programmatic-apis.md) | Programmatical APIs | GC class APIs, GCMemoryInfo, GC notifications, memory limits, frozen segments, ClrMD, TraceEvent/EventPipe, custom (local) GC |

## Topic Index

- **Allocation budget / triggers** → ch07
- **Allocation context, bump pointer, free list** → ch06
- **ArrayPool / ObjectPool / RecyclableMemoryStream** → ch06, ch14
- **AssemblyLoadContext / plugin unloading** → ch04
- **Background GC / concurrent GC** → ch11
- **BenchmarkDotNet, MemoryDiagnoser** → ch03
- **Boxing** → ch04, ch06
- **Brick table, plugs, gaps** → ch09, ch10
- **Cache, locality, false sharing** → ch02, ch13, ch14
- **Card tables, write barrier, remembered sets** → ch05, ch08
- **ClrMD, TraceEvent, DiagnosticsClient** → ch15
- **Condemned generation, condemned reasons** → ch07
- **Conserve memory, DATAS, hard limit, containers** → ch07, ch11
- **Data-oriented design, SoA, ECS** → ch14
- **Demotion** → ch09
- **Dependent handle, ConditionalWeakTable** → ch13
- **Disposable pattern, IAsyncDisposable, SafeHandle** → ch12
- **dotnet-counters / dotnet-trace / dotnet-gcdump / dotnet-dump / dotnet-gcmon** → ch03 (scenarios throughout ch04–ch12)
- **Eager root collection, GC.KeepAlive** → ch08, ch12
- **EE suspension, safe points, SuppressGCTransition** → ch07
- **Escape analysis, stack allocation** → ch04, ch06
- **ETW / EventPipe events and keywords** → ch03, ch15
- **Explicit GC (GC.Collect)** → ch07, ch10, ch15
- **Finalization, resurrection** → ch12
- **Fragmentation (gen2, LOH)** → ch09, ch10
- **GC API (GetGCMemoryInfo, notifications, NoGC region)** → ch11, ch15
- **GC handles (pinned, weak, strong)** → ch08, ch12
- **Generations, generational hypothesis** → ch05, ch07
- **Hidden allocations (closures, LINQ, params, strings)** → ch06
- **Interior pointers, managed pointers, ref returns** → ch08, ch13
- **Large pages, NUMA, CPU groups** → ch02, ch11
- **Latency modes, NoGCRegion** → ch11, ch15
- **LOH / POH / NonGC heap** → ch05, ch06, ch10
- **Memory leaks (diagnosis)** → ch04, ch05, ch08, ch12
- **Mid-life crisis** → ch06, ch10
- **OutOfMemoryException** → ch06
- **PerfView (GCStats, heap snapshots)** → ch03, ch07–ch10
- **Pinning** → ch08, ch09, ch10
- **Pipelines (System.IO.Pipelines)** → ch14
- **Process memory regions, private bytes, working set** → ch02, ch04
- **Provisional mode, servo tuning** → ch07
- **Regions vs segments** → ch05, ch07
- **Server vs Workstation GC** → ch11
- **Span<T>, Memory<T>, IMemoryOwner<T>** → ch14
- **stackalloc** → ch06, ch14
- **Static data** → ch04
- **Strings, interning, StringBuilder, String.Create, UTF-8** → ch04, ch06
- **Structs, readonly/ref structs, inline arrays, layout** → ch04, ch13
- **Thread-local storage, ThreadStatic, ThreadLocal<T>** → ch13
- **Type system, MethodTable, object header** → ch04
- **Unsafe, MemoryMarshal** → ch14
- **ValueTask** → ch06
- **Virtual memory, reserve/commit** → ch02
- **Weak references, weak event pattern** → ch12
- **WinDbg / SOS commands** → ch03, ch05, ch08, ch10, ch12

## Supporting Files

- [glossary.md](glossary.md): key terms with definitions
- [patterns.md](patterns.md): diagnosis, allocation-reduction, lifetime and tuning techniques
- [cheatsheet.md](cheatsheet.md): symptom → move table, decision rules, mode chooser, thresholds, tool picker

---

## Scope & Limits

This skill covers the book's content (up to .NET 8). Facts may have changed in .NET 9+, for example DATAS defaults and new GC APIs, so verify version-specific claims against current docs. Chapter files are synthesized summaries extracted with pdftotext; figures and diagrams were not read. Some entries do not come from the book text: a few runtimeconfig names in ch11's knob table (HeapAffinitizeRanges, NoAffinitize, CpuGroup, HighMemoryPercent, DynamicAdaptationMode) and a few "since" versions in ch15's API table were filled in from Microsoft Learn, and the statements in this file marked "Since .NET 9" and "On .NET 10" were added later. Where the authors' text had obvious errors (e.g. "GCConservativeMode" for `GCConserveMemory`), the summaries use the correct names. For hands-on work, combine this skill with project tools such as BenchmarkDotNet and the dotnet-* diagnostics CLIs.
