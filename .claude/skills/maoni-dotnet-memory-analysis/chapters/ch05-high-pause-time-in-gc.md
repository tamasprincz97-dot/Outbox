# Chapter 5: High Pause Time in GC and Large GC Heap Size
*.NET Memory Performance Analysis, lines 915–1396*

## Core Idea
High total pause is too many GCs (study what dies: allocations), too-long GCs (study what survives, or why GC lacked CPU), or both. A large heap is diagnosed by separating Peak from After, gen2/LOH from gen0, and survival from fragmentation.

## Frameworks and Mechanisms

### Procedure A: too many GCs (921–1054)
**Symptom**: high % pause, many GCs. **Reason**: frequency comes from what does not survive, so look at allocations.

**A1. Count allocated bytes.**
- `GC.GetTotalAllocatedBytes`; GCStats Summary Total Allocs; per-GC **Gen0 Alloc MB**.
- **Gen** column: N = Nonconcurrent, B = Background, F = Foreground (ephemeral GC during a BGC), I = Induced. Full blocking = 2N; only 2B exists (never 0B/1B). A 2B shows 0 Gen0 Alloc MB because the gen0 or gen1 GC done at the start of the BGC (when gen0/gen1 budget is exceeded) carries the number.
- Gen0 budget: click **Raw Data XML file (for debugging)**; each `GCEvent` has `GlobalHeapHistory FinalYoungestDesired` (final gen0 budget, equalised across heaps) and `NumHeaps`. Maximum allocation before the next GC = NumHeaps x FinalYoungestDesired.

**A2. Sample allocations with stacks.**
- AllocationTick fires approximately every 100KB of allocations: sampling for SOH, accurate for LOH (each object at least 85000 bytes). AllocationKind Small marks the allocation that pushed the SOH total over 100KB, so its own size is unknown, but frequency shows which types are allocated most, with callstacks.
- Command (tolerable overhead): `PerfView.exe /nogui /accepteula /KernelEvents=Process+Thread+ImageLoad /ClrEvents:GC+Stack /BufferSize:3000 /CircularMB:3000 collect`.
- Read: Memory group > "GC Heap Alloc Ignore Free (Coarse Sampling)"; click a type for its allocating stacks; diff two traces' views and double-click types.
- Alternative: Any Stacks, which groups `GC/AllocationTick` by EventData TypeName, Size, Kind and caller with sample counts. Customer example: a Dictionary entry array allocated mostly by `Resize` (4,013 samples) against `Initialize` (159). Fix: if the final size is predictable, set a larger initial capacity.

**A3. Memory-clear cost from CPU samples** (when you have CPU samples but no AllocationTick). In CPU Stacks look at callers of `memset_repmovs`; the GC clear-before-handout callers (on .NET 5 `WKS::gc_heap::bgc_uoh_alloc_clr`, older `WKS::gc_heap::bgc_loh_alloc_clr`) are allocation cost. In an allocation-only test it was 25.6% exclusive CPU.

**A4. Read Trigger Reason** (how the GC started, one per GC; `GCReason` in ClrTraceEventParser.cs): AllocSmall, Induced, LowMemory, Empty, AllocLarge, OutOfSpaceSOH, OutOfSpaceLOH, InducedNotForced, Internal, InducedLowMemory, InducedCompacting, LowMemoryHost, PMFullGC, LowMemoryHostBlocking.
- Mostly **AllocSmall**: gen0 budget exceeded; expected.
- Mostly **AllocLarge**: LOH budget exceeded, each a gen2 GC; frequent full GCs are a recipe for perf problems. Reduce LOH allocation.
- **OutOfSpaceSOH / OutOfSpaceLOH**: close to a physical space limit (e.g. end of the ephemeral segment); rare.
- **Induced**: almost always a red flag; code triggers GCs. Collect GCTriggered events with stacks: `PerfView.exe /nogui /accepteula /KernelEvents=Process+Thread+ImageLoad /ClrEvents:GC+Stack /ClrEventLevel=Informational /BufferSize:3000 /CircularMB:3000 collect`, then look at GCTriggered stacks in Any Stacks and remove the caller.

**A5. Read Condemned reasons.** After starting (e.g. as gen0), GC decides the generation; escalation factors are condemned reasons (several possible). Escalations to gen2 are the interesting ones: usually high memory load or high gen2 fragmentation.

### Procedure B: long individual pauses (1056–1298)
**Symptom**: long Pause MSec. Ephemeral GCs and BGCs should be short; a blocking gen2 on a big heap is long, so ask why it was blocking. **Causes**: much GC work during the pause, or GC cannot get CPU.

**B1. Managed memory leak? (1074–1100)**
- Look at gen2 PromotedMB across the trace: stable means no leak.
- Development: induce a full blocking GC at the end of every request or every N requests and check memory stays the same.
- PerfView Memory > Take Heap Snapshot: raise "Max Dump K Objs" to at least 10x the default (250). Freeze: check it in development for an accurate picture; leave unchecked in production (captured concurrently, no full blocking pause); try without Freeze first in prod. Existing dump: Memory > Take Heap Snapshot From Dump.
- Open the .gcDump: clear the highlighted textboxes (otherwise very misleading), objects sorted by cumulative size per type, click a type to see which types hold it. Diff two .gcDump files.
- Outcome: a leak means growth, so take snapshots multiple times and compare. One snapshot suffices only if counts are plainly wrong (e.g. 100k per-request instances without 100k concurrent requests).

**B2. Which kind of GC is long? (1102–1106)** GCStats rollup: Max/Mean/Total pause by generation; Gen2 table to separate full blocking from BGC.

**B3. Gen2 GCs (1108–1124).**
- Want most or all as BGCs. A 2N on a big heap has high Promoted MB and a long pause.
- Before snapshotting, find why it was full blocking: Condemned Reasons, most often high memory load or gen2 fragmentation.
- Memory load per GC: Raw XML link above "GC Rollup By Generation", `PerHeapHistories ... MemoryLoad` (e.g. 47%). High load: see heap-size options (Procedure C).
- Long BGC pause: BGC pauses are usually small; long ones come from a rare runtime bug (e.g. a module-iterator lock with very many modules) or something done only during the BGC's STW marking. Treat as non-GC work (B5).

**B4. Ephemeral GCs (1126–1157).**
- Work is roughly proportional to **Promoted Bytes**; gen1 promotes more than gen0 and takes longer.
- Sudden higher promotion means longer pauses; often a rarely hit code path keeps objects alive that should not survive.
- Find holders with PerfView's Generational Aware view (runtime support added in .NET 5): which old-gen objects caused young objects to survive.
- Fix: in gen2/LOH objects, set reference fields to null when no longer needed; this is a main cause of ephemeral survival in C# (not so much F#).
- Raw XML `PerHeapHistory` per GC thread: `MarkStack`, `MarkFQ`, `MarkHandles`, `MarkOldGen` = promotion due to stack variables, finalize queue, GC handles and older-generation references. For a gen1 GC, MarkOldGen is how much gen2 holds gen0/gen1 alive; it usually causes the largest promotion. .NET 5 balances OldGen marking across Server GC threads: if it is very unbalanced, upgrade.

**B5. Long but little work: not GC work (1159–1298).** Usually random. Capture it with a stop trigger, which ends the trace as soon as the condition is seen.

Event sequence (Events view): `GC/SuspendEEStart`, `GC/SuspendEEStop`, `GC/Start`, `GC/Stop`, `GC/RestartEEStart`, `GC/RestartEEStop`. Blocking GC: suspend, GC, restart; resumption is quick, suspension may be long. BGC: (1–2) suspend, (3) GC/Start of the BGC, optional ephemeral GC/Start–GC/Stop, (4–5) restart = end of initial suspension; zero or more foreground ephemeral GCs each with their own suspend/restart; (6–9) second suspension, its SuspendEEStart reason `SuspendForGCPrep`; more foreground GCs; (10) GC/Stop. GCStats combines both BGC pauses: find the long one in Events, then put that time range in CPU Stacks.

| Stop trigger | Fires when over the value |
|---|---|
| StopOnGCOverMsec | GC/Start to GC/Stop, not a BGC |
| StopOnGCSuspendOverMSec | GC/SuspendEEStart to GC/SuspendEEStop |
| StopOnBGCFinalPauseOverMSec | GC/SuspendEEStart (Reason SuspendForGCPrep) to GC/RestartEEStop |

Long GC: `PerfView.exe /nogui /accepteula /StopOnGCOverMSec:15 /Process:A /DelayAfterTriggerSec:0 /CollectMultiple:3 /KernelEvents=default /ClrEvents:GC+Stack /BufferSize:3000 /CircularMB:3000 /Merge:TRUE /ZIP:True collect` (`/Process:A` for A.exe; change 15 to suit).

Read it: GCStats, find the GC over the threshold whose Promoted is normal; enter its start/end in CPU Stacks; look at `coreclr!SVR::gc_heap::gc_thread_function` for flat no-CPU stretches; highlight one, Set time range, clear the process name from IncPats to see all processes; confirm in Events with raw CPU sample events and their priority.

Long suspension: ThreadTime trace (ContextSwitch and ReadyThread show what the thread calling SuspendEE waits on): `PerfView.exe /nogui /accepteula /StopOnGCSuspendOverMSec:200 /Process:A /DelayAfterTriggerSec:0 /CollectMultiple:3 /KernelEvents=ThreadTime /ClrEvents:GC+Stack /BufferSize:3000 /CircularMB:3000 /Merge:TRUE /ZIP:True collect`. If ThreadTime is too voluminous for the app to behave normally, start with `/KernelEvents=Default`, which often reveals enough.

### Procedure C: large GC heap size (1300–1396)
**C1. OOM.** SoS `!AnalyzeOOM` shows (1) whether it is a managed OOM at all, (2) which operation failed (reserving a segment, never really on 64-bit, or committing during allocation). Without SoS, compare GC heap with process memory. If the GC heap dominates, GC already tried hard, so user roots hold the memory: run B1.

**C2. Dissect sizes.** Peak MB (entry) and After MB (exit). After MB = Gen0 MB + Gen1 MB + Gen2 MB + LOH MB. Gen0 Frag % near 99.99% means pinning: part of gen0 allocation fits into that fragmentation.

**C3. Peak too large, After not.** Too much gen0 allocation before each GC; Server GC sets gen0 budgets aggressively. `GCGen0MaxBudget` (.NET Core 3.0) caps the gen0 budget; generally not advised, because too small triggers GCs too often; use only to trade more GCs for a smaller heap. Committed bytes are near Peak, not After (After omits the unused gen0 budget): use Peak as approximate committed, or on .NET 5 `GetGCMemoryInfo`, or add `ExtraGen0Commit` (summed over heaps) from the per-heap history event to GCHeapStats sizes via TraceEvent (not in PerfView UI).

**C4. After too large.** Mostly gen2/LOH? Mostly BGCs (no compaction)? If full blocking GCs already happen and After is still large, too much survives: B1. If a big share is gen0 but mostly fragmentation, pins are long-lived and scattered (demotion keeps them in gen0, but the space cannot be reclaimed while pinned). Find when they are pinned via GCHandle events: `perfview /nogui /KernelEvents=Process+Thread+ImageLoad /BufferSize:3000 /CircularMB:3000 /ClrEvents:GC+Stack+GCHandle /clrEventLevel=Informational collect`; Advanced Group > Pinned Stacks shows when pinned handles start pointing to objects and when they are destroyed.

**C5. Mostly BGCs.** Check gen2 Frag % when the BGC starts. Tables show end-of-GC data, so read the ephemeral GC just before the BGC (GC#219 gen0 showed 32% at end; BGC GC#220 showed 51% at end; entry ratio was 32%). Or Raw XML `GenData Name="Gen2"`: `SizeBefore = ObjSpaceBefore + FreeListSpaceBefore + FreeObjSpaceBefore`; fragmentation = FreeListSpaceBefore + FreeObjSpaceBefore. Also available from `GetGCMemoryInfo`.
- Ratio 5%: free list well used. 15% or smaller: do not worry, unless free spaces are large but unused.
- 70% or 80% on entry: the BGC free list went unused, usually after a peak grew the heap and the lighter load gave no reason to compact. Set `GCConserveMemory`: when entry fragmentation exceeds its level, GC does a full compacting GC. Value ≈ inverse of fragmentation in 10% steps, `(100% - 70%) / 10%` = 3; for 20%, 8. To go from 70% to about 20%, set 8. Otherwise a high ratio means a BGC scheduling problem worth reporting.

**C6. Explainable but still want smaller.** Memory-limited container (GC uses the limit; with Server GC use at least .NET Core 3.0), `GCHeapHardLimit` / `GCHeapHardLimitPercent`, or lower `GCHighMemPercent` so GC does full blocking GCs sooner.

**C7. GC bookkeeping too big.** Rare: VirtualAlloc by `gc_heap::grow_brick_card_tables`, because unexpected reservations stretched the heap range. If you cannot prevent them, set `GCHeapHardLimit`/`GCHeapHardLimitPercent` so the whole limit is reserved up front.

## Key Concepts
- **Trigger reason / condemned reason**: why a GC started (one) / why it escalated (several).
- **Stop trigger**: stops a PerfView trace soon after a condition.

## Thresholds and Numbers
| Item | Value | Line |
|---|---|---|
| Gen0 budget example | 12*9,830,400 = 117 MB | 951 |
| AllocationTick interval | approximately every 100KB | 955 |
| Dictionary Resize samples | 4,013 | 984 |
| Memory clear example | 25.6% exclusive cost | 1006 |
| Max Dump K Objs | at least 10x the default value (250) | 1086 |
| Memory load example | memory load of 47% | 1120 |
| StopOnGCOverMSec example | /StopOnGCOverMSec:15 | 1266 |
| Random long GC example | 20.963 ms | 1272 |
| Interfering process priority | very high - 15 | 1288 |
| Server GC threads | around priority 11 | 1288 |
| StopOnGCSuspendOverMSec example | /StopOnGCSuspendOverMSec:200 | 1292 |
| Gen0 Frag % example | 99.99% | 1318 |
| GCGen0MaxBudget enabled in | .NET Core 3.0 | 1324 |
| BGC entry ratio example | 32% | 1350 |
| Raw XML ratio example | 5% | 1373 |
| Fragmentation not worth worry | 15% or smaller | 1373 |
| Bad fragmentation on BGC entry | 70% or 80% | 1379 |
| GCConserveMemory for 70% | (100% - 70%) / 10% | 1383 |
| GCConserveMemory for 20% | 8 | 1383 |

## Worked Example
Random long Server GC (1272–1288): the 15ms stop trigger caught GC#4022 at 20.963 ms, promoting no more than the gen0 above it. CPU Stacks for 30,633.741–30,654.704 showed two flat no-CPU stretches in `gc_thread_function`. Set time range on one, cleared the process from IncPats: mpengine (MsMpEng.exe) used the CPU. Raw CPU samples in Events showed its priority 15 against Server GC threads at about 11. Another process pre-empted GC threads; GC work was normal.

## Anti-patterns
- **Snapshotting before checking why a GC was full blocking**.
- **Setting GCGen0MaxBudget casually**: too many GCs.

## Key Takeaways
1. Too many GCs: measure allocations (bytes, AllocationTick, memset), read Trigger Reason, remove Induced and AllocLarge causes.
2. Long GCs: rule out leaks, find the generation, compare Pause with Promoted, read MarkOldGen.
3. Long pause with normal promotion: stop trigger, then CPU across all processes.
4. Large heap: Peak vs After, generation split, gen2 Frag % on BGC entry.

## Connects To
- **Ch 2**: budgets, pinning, roots, BGC.
- **Ch 4**: GCStats and views.
- **Ch 6**: definitive signs built on these procedures.
