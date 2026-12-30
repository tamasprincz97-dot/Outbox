# Chapter 7: Garbage Collection – Introduction

## Core Idea
A GC is almost always triggered by an allocation that exhausts a generation's allocation budget, which is recomputed after each GC from that generation's survival rate. The GC then condemns the oldest consecutive generation whose budget is also exhausted (plus many heuristics), suspends all managed threads, and runs mark → plan → sweep/compact. Full GCs cost orders of magnitude more than ephemeral ones, so let the GC self-tune and shape object lifetimes rather than calling GC.Collect.

## Frameworks Introduced
(This chapter's Summary defines no numbered rules.)
- **GC step by step**: (1) trigger; (2) suspend managed threads (EE suspension); (3) in non-concurrent Workstation mode, the triggering thread runs the GC; (4) select the condemned generation; (5) mark; (6) plan (decide sweep vs compact); (7) sweep, or relocate + compact; (8) resume threads. Use it as a map for Chapters 8–10.
- **Condemned generation scope**: condemning gen N also collects all younger generations. Gen2 is a full GC that includes LOH and POH. SOH may sweep or compact. LOH sweeps unless compaction is requested or forced by a hard limit or high memory load. POH only sweeps. Survivors move up one generation. With segments, an overgrown gen2 (or heavy pinning) turns the ephemeral segment gen2-only; with regions, a sweep promotes whole regions without copying.
- **Allocation budget model**:
  - Static data per generation (fixed at startup, per latency mode): min/max budget, fragmentation limits, limit/max_limit, time_clock, gc_clock.
  - Dynamic data: budget (`desired_allocation`), remaining budget (`new_allocation`), fragmentation, survived size and rate, current size, clocks.
  - How it works: the remaining budget is reset to the budget after each GC of that generation. It shrinks as allocation contexts are handed out (gen0/LOH/POH) and as objects are promoted (gen1/gen2). Below zero, a GC of that generation is due. Higher survival grows the next budget toward the max; low survival pushes it toward the min.
- **Collection triggers**: allocation (`AllocSmall`, `AllocLarge`, `OutOfSpaceSOH`, `OutOfSpaceLOH`); explicit (`GC.Collect`, `GC.AddMemoryPressure` above a tuned threshold); the Windows low-memory notification (97–99% physical memory; a gen0 GC that can escalate); internal (AppDomain unload on .NET Framework; more than 75 dead Thread objects and over 30 min since the last full GC; `GC.TryStartNoGCRegion` unless `disallowFullBlockingGC`).
- **When GC.Collect is justified**: only when you know the data life cycle better than the GC can infer. Examples: after a rare batch whose survivors are now dead, once after preloading caches before going online (compacting), at unnoticed moments such as loading screens (a weak reason), before benchmarks, and in tests (WeakReference or leak checks). Never call it periodically: for gen0 it breaks self-tuning, for gen1 it promotes prematurely, for gen2 it adds cost the GC already pays under pressure. Any requested generation can still escalate to a full GC.
- **EE suspension**: brings every thread from *cooperative* mode (may touch GC references) to *preemptive* mode (native or P/Invoke code), at safe points with recorded GC info. *Partially interruptible* code (the JIT's default) has safe points only at calls and GC polls; a suspended thread has its return address hijacked so it parks at a safe point. *Fully interruptible* code (e.g. call-free loops) has GC info for every instruction.
- **`SuppressGCTransition` (.NET 5+)**: skips the mode switch and register stack spill on a P/Invoke, but no GC can proceed during the call, so all threads wait. Use it only for native calls that take nanoseconds; never for I/O or locking.
- **Condemned-generation selection (`generation_to_condemn`)**: ordered checks, each of which can only raise the generation (low-latency mode caps it at gen1). The list is under Reference Tables.
- **Provisional mode** (automatic): enabled at the end of a blocking full GC under high memory load when gen2 is more than 50% of the heap and over 10% fragmented. Full GCs then become compacting gen1 GCs that fill gen2's gaps. If gen2 still grows, a compacting `PMFullGC` follows immediately and decides whether the mode continues.
- **Hard memory limit**: `GCHeapHardLimit` / `GCHeapHardLimitPercent` cap the committed heap. In a container or job, a 64-bit runtime defaults to 75% of the limit (minimum 20 MB; 1 GB gives 750 MB). This adds three LOH-compacting reasons and reaches high memory load sooner.
- **BGC servo tuning** (experimental, off by default): `BGCFLTuningEnabled` + `BGCMemGoal`, a feedback loop toward a memory goal.

## Key Concepts
- **Condemned generation**: the oldest generation being collected; all younger ones are collected with it.
- **Full GC**: gen2 condemned. It marks gen0/1/2, LOH and POH, possibly across many segments.
- **Allocation budget**: how much may be allocated or promoted into a generation before its next GC. It is logical and is not the generation's size.
- **Remaining budget (`new_allocation`)**: the unconsumed part of the budget. Negative means exhausted.
- **Survival rate**: survived bytes / total bytes at GC time, the main input for the next budget. Gen0 normally aims for a few percent.
- **Induced GC**: any explicitly requested GC, from user code, runtime or libraries (`Induced`, `InducedNotForced`, `InducedCompacting`).
- **High memory load**: physical memory load ≥ 90% by default (up to 97% on many-core machines with more than 80 GB RAM). "Very high" is 7 points above that. It makes GCs blocking, compacting and decommitting, enables LOH compaction, and gates provisional mode.

## Mental Models
- Think of each budget as a fuel tank refilled after every GC of that generation, sized by survival. Allocations drain gen0's tank and promotions drain the older ones. The check walks gen0 → gen1 → gen2 and stops at the first tank that isn't empty, so an empty gen2 tank goes unnoticed until gen1 also runs dry.
- Think of generation sizes as emergent, not configured: there is no "default generation size". The "Gen 0 heap size" counter shows the gen0 budget, which often flips between its min and max.
- Think of GC cost in two parts: the object count drives Plan (a linear, cache-friendly walk), while the survivor and reference count drives Mark (non-linear) plus relocate and compact. Relocating often costs more than copying. One big reused buffer beats many small arrays.
- Before any `GC.Collect`, ask whether you know something about data lifetime that the GC cannot infer.

## Anti-patterns
- **Periodic or "just in case" GC.Collect**: unproductive and breaks budget tuning. Midlife crisis and roots you still hold are not fixed by GC calls.
- **`GC.Collect(1)` to dodge a full GC**: prematurely promotes everything reachable into gen2.
- **The 1:10:100 "golden rule"**: an artifact of Workstation time tuning (gen1 after 10 s and 10 GCs, gen2 after 100 s and 100 GCs) that is no longer valid in general.
- **Native-heavy small managed objects without `AddMemoryPressure`**: the GC runs far too rarely (WPF `BitmapSource`).
- **Using `GC/Start` stacks to find who induced a GC**: with background GC they show the GC thread. Use `GC/Triggered` with stacks.

## Code Examples
```cpp
size_t gc_heap::current_generation_size (int gen_number) {
    dynamic_data* dd = dynamic_data_of (gen_number);
    return dd_current_size (dd) + dd_desired_allocation (dd)
         - dd_new_allocation (dd);   // survivors + allocated since last GC
}
```
- **What it demonstrates**: how budget, remaining budget and generation size relate (from the .NET runtime source).

```text
PerfView Additional Providers:
  Microsoft-Windows-DotNETRuntime:GCKeyword:Informational:@StacksEnabled=true
  → Events: .../GC/Triggered → Open Any Stacks
dotnet-gcmon -p <pid>          # reason column: Induced / InducedNotForced / InducedCompacting
dotnet-gcmon -c                # pick columns, e.g. suspension time (ms)
dotnet-trace collect -p <pid>  # then PerfView Open Any Stacks → GC/Triggered
```
- **What it demonstrates**: tracing explicit GCs to their call stacks and measuring suspension time (Scenarios 7-3 and 7-4).

## Reference Tables
**Static data, Balanced mode (16 MB LLC)**. Memory footprint mode differs only in Gen1 min = 256 kB and Gen0 limit/max_limit = 9/20 (Workstation) or 20/40 (Server).
| Gen | Min budget | Max budget | Frag limit | Frag burden | limit / max_limit | time / gc clock |
|---|---|---|---|---|---|---|
| 0 | cache-based (8 MB Workstation / 10 MB Server) | ½ ephemeral segment, 6–200 MB (8 MB for concurrent Workstation) | 40,000 | 0.5 | 9.0 / 20.0 | 1 s / 1 |
| 1 | 160 kB | ≥ 6 MB | 80,000 | 0.5 | 2.0 / 7.0 | 10 s / 10 |
| 2 | 256 kB | SSIZE_T_MAX | 200,000 | 0.25 | 1.2 / 1.8 | 100 s / 100 |
| LOH/POH | 3 MB | SSIZE_T_MAX | 0 | 0 | 1.25 / 4.5 | – |

**"Too fragmented" (both conditions)**: Gen0 > 40,000 B and 75%; Gen1 > 80,000 B and 75%; Gen2 > 200,000 B and 50%.

**Condemned reasons (PerfView "Condemned reasons for GCs")**
| Reason | Effect |
|---|---|
| Generation Budget Exceeded | oldest exhausted generation; an exhausted LOH budget means gen2 (unless a background GC is running) |
| Time Tuning | Workstation with Interactive/SustainedLowLatency only |
| Internal Tuning | low card-table efficiency → gen1 |
| Ephemeral Low / Low Ephemeral Fragmented Gen2 | ephemeral space < 2× gen0 min → gen1; gen2 holes can absorb gen1 → gen2 |
| Fragmented Ephemeral / Fragmented Gen2 | thresholds above exceeded |
| Expand Heap / Compacting Full GC | full blocking GC (segments only) / last resort before OOM |
| High Memory / Max Generation Budget | high load plus gen2 fragmented / gen2 budget nearly used |
| Small Heap / Avoid Unproductive Full GC | blocking instead of background / downgraded to gen1 |
| Provisional Mode Induced / Provisional Mode LOH alloc / Provision Mode | provisional conversions |
| Compacting Full under HardLimit / LOH Frag HardLimit / LOH Reclaim HardLimit | LOH compaction; the frag and reclaim variants fire above 1/8 of the limit |
| Ephemeral Before BGC; Servo Initial/Blocking gc/BGC/Gen0 | background GC prelude; servo tuning |

**GC.Collect forms**: `()` full, blocking, not forced to compact; `(gen)`; `(gen, Forced|Optimized|Aggressive)` (Aggressive requires gen 2 and decommits); `(gen, mode, blocking[, compacting])` (non-blocking plus compacting means the GC chooses).

**Diagnostics**: GCStats "Gen" column: N non-concurrent, B background, F foreground, I induced blocking, i induced non-blocking. Events: `GCSuspendEEBegin_V1`/`End_V1`, `GCRestartEEBegin_V1`/`End_V1`, `PerHeapHistory` (SizeBefore, NewAllocation/Budget, PinnedSurv + NonePinnedSurv, SizeAfter). Counters: `Gen 0 heap size` (= budget), `% Time in GC`, `# Induced GC`. Knobs: `GCGen0MaxBudget`, `GCGen1MaxBudget`, `GCHighMemPercent`.

## Worked Example
**Scenario 7-2 – Understanding the Allocation Budget.** The program calls `GC.Collect()`, allocates `byte[1_000_000][]` (8 MB on the LOH), then fills it with live 25,024-byte arrays. Data comes from GCStats and `PerHeapHistory`.
- **GC #1 (Induced, 2NI)**: gen0 survival 38%. Budgets reset to their minimums: gen0 16 MB, gen1/gen2 256 kB, LOH/POH 3 MB.
- **GC #2 (AllocSmall, 2N)**: 16.78 MB went to gen0 and 8 MB to LOH. Remaining budgets were negative for gen0, for gen1 (drained by GC #1's promotions) and for LOH (−4.85 MB), so this became a full GC. With ~99% survival the new budgets are gen0 128 MB, LOH 28 MB, and gen1 ~1.9 MB, which is smaller than gen1's actual 16 MB size (budgets are logical).
- **GC #3 and #4 (2N)**: 134 MB allocated. Promotions drained gen1's and gen2's budgets, so both are full GCs. Gen1's budget reaches its 128 MB max and gen2's grows from 13.6 MB to 121 MB.
- **GC #5 (0N)**: gen0 and gen2 are exhausted but gen1 is not, so the check stops and the GC stays gen0-only. The next GC that drains gen1 will be full.
- **Conclusion**: sizes follow budgets, which follow survival rates. A 100%-survival workload produces recurring full GCs as gen2 grows.

Other scenarios:
- **7-1**: nopCommerce, 3,016 GCs in 2 min, 12 GB allocated, ~10% paused, all `AllocSmall` → temporary-allocation churn (healthy is a few percent).
- **7-3**: induced GCs from dnSpy's GC.Collect and WPF's AddMemoryPressure, found via `GC/Triggered` stacks.
- **7-4**: Suspend Msec vs Pause MSec; suspensions over ~1 ms point to I/O, thread priorities or a runtime bug.
- **7-5**: "Condemned reasons" table; frequent Induced or Fragmented entries flag problems.
- **7-6**: gen2 577/723 MB at 43.73% fragmentation enables provisional mode, then recurring `PMFullGC`.

## Key Takeaways
1. No allocation, no allocation-triggered GC, and allocation is by far the most common trigger.
2. Watch survival rates: high survival inflates budgets and causes promotion-driven full GCs.
3. Avoid full GCs. Make objects either die young or live forever, and don't hold big state, caches or database data longer than needed.
4. Keep `GC.Collect` rare and deliberate. Use `AddMemoryPressure` for native-backed objects.
5. In containers, expect the implicit 75% hard limit and more aggressive LOH compaction.
6. Diagnose with PerfView GCStats (Rollup, GC Events by Time, Condemned reasons) or dotnet-gcmon rather than guessing.

## Connects To
- **Ch 5**: generations, card tables, segments vs regions, ephemeral segment sizes, standby list.
- **Ch 6**: the allocator slow path triggers GCs; allocation contexts consume `new_allocation`.
- **Ch 8–10**: Mark, Plan (plugs, promotion "allocation"), Sweep/Compact/Relocate.
- **Ch 11**: background GC, latency modes, Workstation vs Server, Finalizer thread.
- **Ch 12 / Ch 15**: WeakReference tests; `GC.AddMemoryPressure`, `GC.TryStartNoGCRegion`.
- **Book of the Runtime / Maoni Stephens' blog**: GC design goals; provisional mode.
