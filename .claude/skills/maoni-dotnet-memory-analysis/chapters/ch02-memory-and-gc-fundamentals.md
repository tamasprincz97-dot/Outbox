# Chapter 2: Memory and GC Fundamentals
*.NET Memory Performance Analysis, lines 274–634*

## Core Idea
`What survives usually determines how much work GC needs to do; what doesn't survive usually determines how often a GC is triggered.` Heap size only means something relative to when GCs happen, per generation, with fragmentation and the gen0 budget counted in.

## Frameworks and Mechanisms

**Virtual memory states (278–290).** A VA range is free, reserved (claimed, cannot store data) or committed (backed by physical storage). On Windows you can run out of reserve or commit space; on Linux OOM can come when memory is touched. GC memory is always private. A written page (4 KB) joins the working set; overcommitting the machine causes slow paging, which GC tries to avoid. On 64-bit, physical memory, not VA, is the concern.

**GC heap vs process memory (298–302).** If process private committed bytes are close to GC heap committed bytes, focus on the GC heap. A significant gap means look at other memory users (modules and other native memory).

**Memory load awareness (304–312).** GC is per process but watches machine physical memory load. Above the high memory load threshold it becomes aggressive and does more full blocking GCs (if it thinks they are productive) to shrink the heap. Default: 90% on machines under 80 GiB; between 90% and 97% on larger ones. Adjust with `COMPlus_GCHighMemPercent` or `System.GC.HighMemoryPercent` (runtimeconfig.json, from .NET 5). Raise it for small processes that can run comfortably with little free memory; lower it to make large processes compact sooner even when memory is plentiful. In a container the container limit is the physical memory. Data: memory load per GC is in GCStats Raw XML (`MemoryLoad`, Ch 5).

**What triggers a GC (314–324).** Mostly allocations, via the allocation budget. Also high physical memory pressure and induced `GC.Collect`. Data: GCStats Trigger Reason (AllocSmall, AllocLarge, LowMemory, Induced and others, Ch 5).

**Allocation cost (326–340).** Allocating costs even without a GC; most of it is clearing, since GC hands out zero-filled memory. Watching every allocation is too expensive; use (1) GC frequency, since most GCs are allocation-triggered; (2) sampling; (3) CPU cost in the GC methods that clear memory.

**Measure heap size relative to GCs (346–373).** Periodic samples cannot tell whether a GC happened; GC reports size on entry and exit of each GC. Snapshot-when-asked tools only suit severe, simple leaks.

**Allocation budget (375–383).** The amount of allocation GC allows before triggering the next GC; roughly the exit size of the last GC to the entry size of this one, but pinning makes it differ from that difference. Data: Gen0 Alloc MB per GC and Raw XML `FinalYoungestDesired` (Ch 5).

**Reducing allocations (381–383).** Worth it only if it changes application performance and does not make code awkward. Replacing allocations with something else may not reduce GC work.

**Generational GC (385–401).** Three generations; gen0 youngest, gen2 old; gen1 is a buffer, usually for data still in flight in a request when a GC triggers. Gen0/gen1 GCs are ephemeral; gen2 GCs are full GCs (whole heap). A genX GC collects genX and all younger. Budgets are per generation: user allocations consume gen0's budget; when exhausted a GC triggers and gen0 survivors consume gen1's budget; gen1 survivors consume gen2's. Rule: an object in genX can only be reclaimed when a genX GC happens; ephemeral GCs never free gen2 objects. Ephemeral GCs change heap size little by design; a compacting gen2 can shrink it a lot. Data: GCStats Gen column (0N, 1N, 2N, 2B).

**LOH (403–413).** Objects >= 85000 bytes go to the LOH; gen0–gen2 form the SOH. LOH is tracked as gen3 but logically part of gen2, collected only in gen2 GCs. Exhausting the LOH budget triggers a gen2 GC; churning the LOH with a big gen2 means expensive gen2 GCs. Threshold adjustable upward with `GCLOHThreshold`. LOH is not compacted by default, except in a container with a memory limit (since .NET Core 3.0). Data: Trigger Reason AllocLarge, LOH MB column.

**Compacting vs sweeping; fragmentation (415–431).** Compacting moves objects and updates all references: costly, can shrink the heap dramatically. Sweeping coalesces adjacent dead objects into free objects on the generation's free list. Fragmentation (the free list) counts in generation and heap size, and it is used to accommodate younger survivors. Data: Gen0/Gen2 Frag % columns.

**Concurrent / Background GC (425–429).** Full GCs are mostly done as BGC, running concurrently with user threads and pausing them only briefly. BGCs only sweep: their job is to build a gen2 free list for gen1 survivors. Ephemeral GCs are always blocking. Lots of gen2 free space right after a BGC is normal (gen1 GCs consume it over time); a real problem is lots of free space still there when the next BGC starts. Data: 2B in Gen column; gen2 Frag % on BGC entry (Ch 5).

**Physical layout: segments (433–469).** GC uses `VirtualAlloc`/`VirtualFree` (`mmap`/`munmap` on Linux). Gen0 and gen1 always live on one ephemeral segment, so combined they never exceed a segment. New SOH segments are acquired during a GC (the old one becomes a gen2 segment); LOH segments at allocation time. Segments with no live objects are released and segment tails decommitted, except on the ephemeral segment, which keeps about the gen0 budget committed. This is why committed exceeds heap size: under Server GC, e.g. 32 heaps x 50 MB gen0 budget = 1.6 GB more committed than the post-GC size. .NET 5 may keep a bit more committed; gen0 budget remains a good approximation. Segments matter mainly on 32-bit (2-4 GB VA), where reserving a new segment can fail.

**GC bookkeeping (471–473).** Roughly 1% of heap size, mostly for concurrent GC (proportional to heap reserve size; the rest to heap range). 

**When OOM is thrown (475–477).** Normally after a full blocking GC fails to satisfy the request; but if full blocking GCs are not effective at shrinking the heap, GC intermixes gen1 GCs, so the GC that threw may not be full blocking.

**Total vs individual pause (479–481).** Total pause ("% pause time in GC") matters for throughput; individual pause for tail latency.

**Individual GC duration (483–489).** Tracing GC: tracing from roots, work is proportional to survivors; duration is roughly proportional to work, because GC shares cores with everything else. Blocking GC duration equals its pause; a BGC lasts long but pauses briefly. Only threads running managed code are paused; native threads run until they return to managed code. Data: Pause MSec vs Promoted MB.

**Server vs Workstation GC (491–507).** WKS GC: one heap; GC runs on the user thread that triggered it, at its (usually normal) priority. SVR GC: as many heaps and GC threads as logical cores; GC threads run at `THREAD_PRIORITY_HIGHEST` and are hard affinitised to cores. Every concept applies per heap: budgets are per generation per heap and any heap exhausting its gen0 budget triggers a GC. Both have concurrent flavours. Other threads at `THREAD_PRIORITY_HIGHEST` or higher, or several SVR GC processes on one machine, lengthen GCs because each GC thread runs only on its core; configs allow fewer heaps. Splitting one big process into several smaller Server GC processes with fewer heaps gave some users better perf (smaller heap, shorter full blocking pauses) where splitting is natural. Data: CLR Startup Flags SERVER_GC (not on .NET Core), NumHeaps in Raw XML.

**Runtime update.** This is the source's classic Server GC model. DATAS was opt-in in .NET 8 and enabled by default starting in .NET 9. It can adjust the number of active heaps in response to the workload. Use effective configuration and the trace's heap counts when analyzing current runtimes. See [Microsoft's DATAS documentation](https://learn.microsoft.com/en-us/dotnet/standard/garbage-collection/datas).

**How often GCs happen; gen1 and gen2 decisions (509–519).** A GC starts when the gen0 or LOH budget is exhausted. Its first step decides the generation; a main factor is the gen1 and gen2 budgets: if gen2's budget is exhausted, it escalates to a full GC. Budgets come mostly from survival: higher survival gives a bigger budget, since re-collecting a mostly-surviving generation soon reclaims little. So gen0 (low survival) is collected most often and gen2 least. Under high memory load GC prefers full blocking GCs, which compact; BGC is good for pauses, not for shrinking. Full blocking GCs also happen without high load when gen2 fragmentation is very high and compaction looks productive; if memory is plentiful and you want to avoid the long pause, set latency mode `SustainedLowLatency` so full blocking GCs happen only when they must. Data: Condemned reasons (Ch 5).

**The one rule (521–533).** Gen0 never surviving: very frequent, very short gen0 GCs. Most of gen2 surviving: rare gen2 GCs, long if blocking. You cannot have both a very high allocation rate and a very high survival rate.

**What makes objects survive (535–621).** 1. Generational aspect: `When a generation isn't collected, it means all objects in that generation are live`. A full blocking GC only follows user roots, so what remains after `GC.Collect()` must be live. Removing gen2 objects or GC handles that do not hold the gen0 objects alive will not shorten gen0 pauses.
2. User roots: stack variables (JIT stops reporting unused locals early, not in DEBUG builds), GC handles (Strong and Pinned are strong and need Free; Weak and WeakTrackResurrection are weak; SoS !gchandles shows AsyncPinned among pinned), finalize queue.
3. Managed memory leak: a user root referring to more and more objects as the process runs, so even full blocking GCs leave a growing heap. Check the heap after gen2 GCs: in development induce full blocking GCs at points of equal expected usage (end of each request); in production read promoted bytes of gen2 GCs from a top-level GC trace. Fragmentation is never a leak.

**Pinning and demotion (563–577).** GC turns dead space before pinned objects into free objects. If pins were promoted, that free space would sit in an older generation, usable only for younger survivors. Demotion keeps pinned objects in gen0 so the space serves user allocations immediately, consuming gen0 budget without growing gen0. Demotion is not unconditional, so heavy pinning can still fragment gen2. Rule: `Pin early, pin in batches`; pin in already-compacted parts of the heap, allocate and pin a batch of buffers together. .NET 5 POH (Pinned Object Heap) places pinned objects at allocation. Data: high Gen0 Frag %; GCHandle events and Pinned Stacks (Ch 5).

**Finalizers (579–611).** Allocation needs the slow helper (rarely noticeable). Collection: finalizable objects in the collected generations are scanned each GC (costly with many in gen2 and frequent gen2 GCs). A dead finalizable object is promoted so its finalizer can run, so reclamation waits for a GC of the higher generation. `GC.SuppressFinalize` removes the promotion. The finalizer thread runs at high priority after the GC; SoS `!finalizequeue` "Ready for finalization" is usually 0 unless finalizers block. Data: GCStats Finalized Object Counts; MarkFQ in Raw XML.

**Mainline vs not mainline (623–625).** GC is optimised for stack roots; handles and finalizers are optimised assuming "there aren't too many". With a problem (e.g. high % time in GC) and many of them, suspect them.

**Thread suspension (627–633).** Part of each pause brings managed threads to safe points so references can be reported and updated. GC calls the runtime suspension mechanism; it does not do it, but suspension is reported in the GC pause. Usually very quick; slow suspension is its own problem category. Data: Suspend Msec (Ch 6).

## Key Concepts
- **Allocation budget**: allocation allowed in a generation before its next GC.
- **Ephemeral / full GC**: gen0-gen1 (always blocking) / gen2 (blocking or BGC).
- **Fragmentation**: free space inside a generation, counted in its size.
- **User roots**: stack variables, GC handles, finalize queue.

## Thresholds and Numbers
| Item | Value | Line |
|---|---|---|
| Physical page size | 4 KB | 286 |
| High memory load, machines < 80 GiB | 90% | 308 |
| High memory load, larger machines | between 90% and 97% | 308 |
| 64 GB machine, GC reacts at | 10% memory available | 308 |
| Heap budget example (Tables 1 and 2) | 3 GB | 377 |
| LOH threshold | >= 85000 bytes | 413 |
| Committed minus heap example (Server GC) | 32 * 50 = 1.6 GB | 453 |
| 32-bit virtual address space | 2-4 GB total | 469 |
| GC bookkeeping | roughly 1% of the GC heap size | 473 |

## Worked Example
Tables 1 and 2 (350–377): heap sampled each second, 3 GB budget in both. Table 1: second 4 drops from 3 GB to 1.5 GB (GC, 500 MB survived, then 1 GB allocated), so a GC is visible. Table 2: a GC in second 3 (1 GB survived, then 2 GB allocated) ends at 3 GB: invisible. Measure on GC entry and exit.

## Anti-patterns
- **Timer-sampled heap sizes**: misleading.
- **Churning the LOH**: each LOH budget exhaustion is a gen2 GC.
- **Scattered long-lived pins**: fragment gen2.

## Key Takeaways
1. Compare process private committed with GC heap committed first.
2. Fewer GCs: cut what dies young; shorter GCs: cut what survives.
3. Null out gen2/LOH references to young objects no longer needed.
4. Detect leaks from gen2 promoted bytes, not fragmentation.

## Connects To
- **Ch 3**: these become the top-level GC metrics.
- **Ch 4**: GCStats columns report these mechanisms.
- **Ch 5**: each symptom procedure applies one of them.
- **Ch 6**: FAQ #2 restates the full blocking GC rule.
