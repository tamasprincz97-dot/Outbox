# Patterns: .NET Memory Performance Analysis

## Impact measurement per percentile
**When to use**: tail latency goal, before blaming GC.
**How**: record per-request latency and events for candidate factors (GC pauses, network IO). For requests near the target percentile, divide GC pause time they observed by their total latency. Repeat per percentile.
**Trade-offs**: needs request timing and event correlation built in from the start; reveals unaccounted factors (a 10% result means 90% is elsewhere). (Ch 1)

## Goal-to-metric triage
**When to use**: deciding whether to do managed memory analysis at all.
**How**: throughput → % Pause time in GC; tail latency → individual pauses overlapping slow requests; footprint → GC heap size vs process memory. Read them around the incident. Below 5% pause, look elsewhere.
**Trade-offs**: % CPU time in GC needs CPU samples; use it only with heavy BGC on a saturated CPU. (Ch 3)

## Heap size relative to GCs
**When to use**: any heap size question.
**How**: use Peak MB (entry) and After MB (exit) per GC from GCStats or GC events; expect committed near Peak, after-size plus about the gen0 budget.
**Trade-offs**: snapshot-at-request tools suffice only for severe, simple leaks. (Ch 2, Ch 4)

## GCCollectOnly trace
**When to use**: the first data for any GC question; can run continuously.
**How**: `perfview /GCCollectOnly /AcceptEULA /nogui /MaxCollectSec:N collect`; include time leading up to the problem; open GCStats. Linux: `dotnet trace collect -p <pid> --profile gc-collect --duration hh:mm:ss`.
**Trade-offs**: very low overhead; no CPU or stack data; dotnet trace sees one already-started process. (Ch 4)

## In-process GC sampling
**When to use**: monitoring GCs from inside the app.
**How**: call `GC.GetGCMemoryInfo(GCKind)` for Ephemeral, FullBlocking and Background separately at your sampling rate; read pause, committed, promoted, compacting, per-generation data.
**Trade-offs**: sampled, not every GC; per-kind calls keep rare GCs visible. (Ch 4)

## Allocation measurement
**When to use**: too many GCs (frequency driven by what dies).
**How**: (1) bytes: `GC.GetTotalAllocatedBytes`, Total Allocs, Gen0 Alloc MB, FinalYoungestDesired x NumHeaps; (2) stacks: AllocationTick trace (`/ClrEvents:GC+Stack`), GC Heap Alloc Ignore Free or Any Stacks with sample counts per caller; (3) CPU: callers of `memset_repmovs` in the GC clear path.
**Trade-offs**: AllocationTick samples SOH about every 100KB (tick size unknown, frequency reliable), exact for LOH; more overhead than GCCollectOnly but tolerable. (Ch 5)

## Pre-size growing collections
**When to use**: AllocationTick stacks show most samples in collection resize.
**How**: if you can predict the final size, set a larger initial capacity (the example: Dictionary Resize 4,013 samples vs Initialize 159).
**Trade-offs**: needs a good size estimate. (Ch 5)

## Trigger and condemned reason triage
**When to use**: understanding why GCs happen and why they are gen2.
**How**: GCStats Trigger Reason: AllocSmall normal; AllocLarge dominant → cut LOH allocation; Induced → GCTriggered stacks in Any Stacks (`/ClrEventLevel=Informational`). Condemned reasons show escalation; gen2 escalations usually mean memory load or gen2 fragmentation.
**Trade-offs**: one trigger reason but possibly several condemned reasons per GC. (Ch 5)

## Managed memory leak check
**When to use**: long or growing GCs, OOM, large After size.
**How**: in production, watch PromotedMB of gen2 GCs; stable means no leak. In development, induce full blocking GCs at equal-usage points and verify size. Take several heap snapshots (Max Dump K Objs at least 10x default; Freeze on in development) and diff; click types to see holders.
**Trade-offs**: one snapshot cannot show growth unless instance counts are obviously wrong; Freeze in production costs a full blocking pause. (Ch 2, Ch 5)

## Pause-versus-work comparison
**When to use**: long individual pauses.
**How**: GCStats rollup per generation; compare Pause MSec with Promoted MB. Gen1 promotes more than gen0 and takes longer. Raw XML MarkStack/MarkFQ/MarkHandles/MarkOldGen splits promotion by root kind; high MarkOldGen means old objects hold young ones.
**Trade-offs**: GCStats combines a BGC's two pauses; use Events view to separate them. (Ch 5)

## Null out old-to-young references
**When to use**: ephemeral GCs promote more than expected.
**How**: find holders via the Generational Aware view (.NET 5); set fields in gen2/LOH objects to null when they no longer need young objects.
**Trade-offs**: main cause of ephemeral survival in C#. (Ch 5)

## Stop-trigger trace
**When to use**: random long GCs, long suspension, long BGC final pause.
**How**: `/StopOnGCOverMSec:15` (not BGC), `/StopOnGCSuspendOverMSec:200`, or `/StopOnBGCFinalPauseOverMSec`, with `/Process:A /DelayAfterTriggerSec:0 /CollectMultiple:3 /ClrEvents:GC+Stack /BufferSize:3000 /CircularMB:3000 /Merge:TRUE /ZIP:True`. Put the GC's time range in CPU Stacks, find no-CPU stretches, clear the process filter to see interfering processes and their priority.
**Trade-offs**: ThreadTime kernel events show waits exactly but can perturb the app; start with Default. (Ch 5)

## Pinning management
**When to use**: fragmentation from pins.
**How**: pin early and in batches; allocate pinned buffers on the POH (.NET 5). To diagnose, collect GCHandle events (`/ClrEvents:GC+Stack+GCHandle`) and read Advanced Group > Pinned Stacks.
**Trade-offs**: demotion helps but is conditional; heavy pinning still fragments gen2. (Ch 2, Ch 5)

## Heap-size dissection
**When to use**: heap larger than wanted, no OOM.
**How**: Peak large / After normal → gen0 allocation per GC (GCGen0MaxBudget, rarely). After large → which generation; full blocking GCs still large → survival; gen0 mostly fragmentation → pins. Mostly BGCs → gen2 Frag % on BGC entry from the preceding ephemeral GC or Raw XML GenData.
**Trade-offs**: GCStats tables show end-of-GC data, so BGC entry values must be read indirectly. (Ch 5)

## Reclaim unused BGC free list
**When to use**: gen2 fragmentation 70% or 80% on BGC entry after a load peak.
**How**: set GCConserveMemory ≈ (100% − desired frag%) / 10%; GC then compacts when entry fragmentation exceeds it.
**Trade-offs**: costs full compacting GCs; useful for capacity planning. (Ch 5)

## Bound the heap
**When to use**: heap size makes sense to GC but must be smaller.
**How**: container with memory limit (Server GC: at least .NET Core 3.0), GCHeapHardLimit or GCHeapHardLimitPercent, or lower GCHighMemPercent. A hard limit also prevents bookkeeping growth from a stretched heap range.
**Trade-offs**: more aggressive full blocking GCs. (Ch 2, Ch 5)

## Split Server GC processes
**When to use**: big Server GC process with long full blocking pauses, where splitting is natural.
**How**: several smaller processes with fewer heaps each (configs reduce heap count).
**Trade-offs**: awkward for many applications. (Ch 2)

## Upgrade regression isolation
**When to use**: memory regression after a .NET upgrade.
**How**: check for 2N GCs (heap at minimum means roots hold more); else compare allocation volume; else diff GC traces of both versions. Isolate with a standalone GC dll, then a swapped coreclr.dll.
**Trade-offs**: with runtime and libraries both changed, finding the cause may be hard. (Ch 6)

## Test collectability correctly
**When to use**: checking that an object dies.
**How**: allocate it in a `[MethodImpl(MethodImplOptions.NoInlining)]` method, then `GC.Collect()` and inspect a weak handle; to include the LOH, set `CompactOnce` and call `GC.Collect(2, GCCollectionMode.Forced, true, true)`.
**Trade-offs**: JIT may extend local lifetimes to the end of the method. (Ch 6)

## Isolate a long BGC pause
**When to use**: a BGC shows a long pause in GCStats.
**How**: in the Events view, follow the BGC sequence: initial SuspendEEStart/RestartEEStop, foreground GCs, then the second suspension whose SuspendEEStart reason is SuspendForGCPrep. Find which gap is long, enter that time range in CPU Stacks. Catch it with StopOnBGCFinalPauseOverMSec.
**Trade-offs**: GCStats combines the two BGC pauses; long BGC pauses come from rare runtime bugs or work done only in the STW mark phase. (Ch 5)

## Read committed bytes
**When to use**: you need total committed (the old "#Total Committed Bytes").
**How**: use Peak MB as the approximation; on .NET 5 read it from `GetGCMemoryInfo`; or add ExtraGen0Commit (summed over heaps) from the per-heap history event to GCHeapStats sizes via TraceEvent.
**Trade-offs**: After MB leaves out the gen0 budget not yet used. (Ch 5)

## Report a perf problem
**When to use**: escalating to the runtime team after your own diagnostics.
**How**: give the runtime FileVersion (PowerShell VersionInfo, `strings ... | grep "@(#)"` on Linux, windbg `lmvm coreclr`), OS, cores, memory, container limits, GC configs, what you diagnosed, a GCCollectOnly trace and a CPU-sample trace (`/KernelEvents=Process+Thread+ImageLoad+Profile ... /MaxCollectSec:600`). Summarise problem, root cause, workarounds first.
**Trade-offs**: dumps and counters rarely suffice; check the trace captured the scenario. (Ch 6)
