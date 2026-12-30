# Chapter 10: Garbage Collection – Sweep and Compact

## Core Idea
Sweep and Compact just carry out the plan computed in the Plan phase, yet they are where the GC pays most of its cost, because touching and moving memory is expensive. Sweep is cheap and local (it turns gaps into free-list items). Compact first updates every reference and then slides plugs down, so its cost scales with survivor size and reference density. LOH is only swept unless you explicitly ask for compaction.

## Frameworks Introduced
- **SOH Sweep steps**: (1) Turn each gap larger than two minimal objects into a free-list item; smaller gaps are counted as fragmentation. (2) Restore the saved pre-/post-plugs. (3) Update the finalization queue for the new generation boundaries and age or rejuvenate handles. (4) Delete, decommit, or hoard (VM hoarding) segments/regions that are no longer needed. (Source: `make_free_lists`, `recover_saved_pinned_info`.)
- **UOH (LOH/POH) Sweep**: There is no Plan phase. The GC walks objects and creates free-list items between marked ones. It is fast, but its only drawback is fragmentation.
- **SOH Compact steps**:
  1. Get a new or expanded ephemeral segment if needed (segments only).
  2. **Relocate references** before moving anything (`relocate_phase` / `relocate_address`, which uses bricks and plug trees). The GC updates stack roots, card-marked cross-generation references (non-full GCs), fields of surviving SOH/UOH objects, saved pre-/post-plugs, finalization queue entries, and handle tables.
  3. **Compact objects**: copy each plug by its relocation offset (`compact_phase` → `compact_in_brick` → `compact_plug`), then restore the pre-/post-plugs.
  4. Fix generation boundaries. With regions, take a region from the free list or create one.
  5. Delete or decommit segments.
  6. Create free-list items before each pinned plug, using the size saved in the pinned plug queue.
  7. Age roots: update the finalization queue and handle ages.
- **Sliding compaction with pointer-wise memcopy**: Plugs can overlap their own destination. The GC copies lower addresses first, in pointer-sized units, so no data is ever overwritten before it is copied. Relocation is always at least one pointer, and the copy loop is unrolled four pointers at a time. No temporary buffer is needed, so memory is copied only once.
- **Order: UOH sweep/compact before SOH compaction**: In a full GC, LOH/POH are swept first, so only survivors remain there when SOH reference relocation scans them one by one without bricks.
- **LOH compaction (on demand)**: A single loop copies marked objects by their relocation offsets. Free objects are created before pinned objects, and the 32 B padding between objects is kept.
  - When to use: Use it only when LOH fragmentation is proven and you cannot pool, for example in third-party code.
  - How: Set `GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce` (available since .NET Framework 4.5.1 and .NET Core 1.0), then trigger a blocking `GC.Collect()`. Background GCs ignore the setting. LOH compaction becomes automatic under a hard memory limit (containers) or with `GCConserveMemory` (Chapter 11).

### Rules 17–22 (summarizing Chapters 7–10)
- **Rule 17 – Watch Runtime Suspensions**
  - Applicability: General but rare.
  - Justification: EE suspension normally takes a fraction of a millisecond, so a consistently long suspension means something is blocking it.
  - How: Check the suspension times in the PerfView GCStats GC Events table. Anything above 1 ms deserves attention. Run a native profiler during suspensions to find high-priority threads or long synchronous I/O. Related: Scenario 7-4.
- **Rule 18 – Avoid Mid-Life Crisis**
  - Applicability: General and very popular.
  - Justification: Objects that live just long enough to reach gen2 and then die there break the generational hypothesis and force expensive gen2 GCs.
  - How: Apply it reactively, once % Time in GC is high. Inspect gen2 contents (dotnet-gcdump, PerfView), what dies in gen2 (PerfView "Gen 2 Object Deaths"), the top allocations (Scenario 6-2), and the gen2 condemned reasons (Scenario 7-5). Watch finalizers, since finalizable objects survive one extra GC. Related: Scenarios 5-1, 6-2, 7-5, 10-1.
- **Rule 19 – Avoid Old Generation and LOH Fragmentation**
  - Applicability: General and very popular.
  - Justification: Fragmentation that never drops makes memory grow unpredictably. In gen2 it means expensive compactions and more segments/regions; LOH never compacts by itself.
  - How: Monitor fragmentation ratios through ETW/EventPipe. Decide whether it actually costs GC time or memory. If it does, diagnose the sources as in Scenario 10-1 and reduce them, usually by pooling arrays. Ephemeral fragmentation is cheap and can be ignored. Related: Scenario 10-1.
- **Rule 20 – Avoid Explicit GC**
  - Applicability: General and very popular.
  - Justification: `GC.Collect` bypasses the GC's own tuning.
  - How: Think twice or three times before every explicit call. Only the few cases listed in Chapter 7 ("Explicit Trigger") justify one. Related: Scenario 7-3.
- **Rule 21 – Avoid Memory Leaks**
  - Applicability: General and very popular.
  - Justification: Leaks degrade or crash the app. Small, bounded leaks, often in third-party code, can be accepted.
  - How: Look for hidden roots (statics, events, misconfigured IoC containers) holding graphs that keep growing. Use dotnet-gcdump, WinDbg/SOS, and PerfView. Related: Scenarios 5-2, 8-1, 8-2, 9-1, and 1-1 to 1-5 for telling managed leaks from unmanaged ones.
- **Rule 22 – Use Pinning Carefully**
  - Applicability: Moderately popular in general; important for high-performance code.
  - Justification: Pinning causes fragmentation and GC overhead. Mid-life pins are the worst, because they constrain generation planning and can make segments barely usable.
  - How: Prefer allocating in the POH. Otherwise, pin very briefly (`fixed` in a tiny scope costs nothing unless a GC happens during it) or create long-lived pinned buffers once and reuse them, so they settle in gen2 together. Monitor the amount of pinning, but only act when it causes fragmentation. Related: Scenario 9-2.

## Key Concepts
- **Sweep**: Turning gaps into free-list items in place. No objects move and memory traffic is low.
- **Compact**: Reference relocation followed by copying plugs, which removes fragmentation at the cost of heavy memory traffic.
- **Relocate phase**: Rewriting every reference to a moving object to its planned new address *before* any object moves.
- **Sliding compaction**: An in-place, low-to-high copy in pointer-sized chunks that safely handles a source and destination that overlap.
- **VM hoarding**: Keeping freed segments/regions on a reuse list instead of releasing them to the OS.
- **Handle aging**: Updating each handle's age to match its target's generation, so later GCs scan only the relevant handles.
- **`GCLargeObjectHeapCompactionMode.CompactOnce`**: A one-shot request to compact the LOH at the next *blocking* GC.
- **LOH Frag %**: The PerfView GCStats column showing the share of the LOH that is free space.

## Mental Models
- Think of the Plan phase as the brain and Sweep/Compact as the muscle. The muscle does no thinking, but it burns the energy.
- Think of compaction cost as **survivor bytes × reference density**. Every reference field is something the relocate step must visit, so avoid reference-heavy structures on hot paths.
- Think of LOH holes as **fossils with no record of what made them**. You have to infer the culprit from what is still alive or not yet collected in the newest segment.
- Use pooling, not compaction, when you own the code. LOH compaction is a stopgap whose pause grows linearly with survivors.

## Anti-patterns
- **Periodic forced LOH compaction as the "fix"**: It inherits every problem of an explicit GC, and the pause grows with LOH survivors: 100–200 ms for a few hundred MB, more than 1 s for several GB.
- **Setting `CompactOnce` and waiting**: Background GCs ignore it, so it may never happen until a blocking GC occurs.
- **Allocating ever-slightly-growing large buffers** (`ReadBytes(size)` with increasing sizes): The holes left behind are always slightly too small to reuse, which produces classic LOH fragmentation.
- **Believing `IDisposable` triggers collection**: It is only a lifetime contract and has no connection to the GC.

## Code Examples
```csharp
if (GC.GetTotalMemory(false) > LOH_COMPACTION_THRESHOLD)
{
    GCSettings.LargeObjectHeapCompactionMode =
        GCLargeObjectHeapCompactionMode.CompactOnce;
    GC.Collect();   // blocking full GC so the request is honored
}
```
- **What it demonstrates**: Threshold-triggered LOH compaction. Use it only when pooling is impossible, and budget for a pause proportional to the LOH survivors.

```cpp
// gc.cpp memcopy: copy low-to-high, 4 pointers per iteration
if (size >= sz4ptr) {
    do {
        ((PTR_PTR)dmem)[0] = ((PTR_PTR)smem)[0];
        ((PTR_PTR)dmem)[1] = ((PTR_PTR)smem)[1];
        ((PTR_PTR)dmem)[2] = ((PTR_PTR)smem)[2];
        ((PTR_PTR)dmem)[3] = ((PTR_PTR)smem)[3];
        dmem += sz4ptr; smem += sz4ptr;
    } while ((size -= sz4ptr) >= sz4ptr);
}   // then copy remaining 16 and/or 8 bytes
```
- **What it demonstrates**: Sliding compaction. Copying pointer-wise from lower addresses makes overlap harmless, with no buffer and a single pass.

```
> !heapstat -inclUnrooted          # Free space % and Unrooted % per gen and LOH
> !eeheap -gc                      # list LOH segments (later = newer data)
> !dumpheap <segBegin> <segAllocated>   # alternating live arrays and Free holes
> !gcroot <addr>                   # who keeps a survivor (or "0 unique roots" = garbage-to-be)
```
- **What it demonstrates**: The SOS workflow for LOH fragmentation: measure, find the oldest and newest segments, and look at the pattern and roots.

## Reference Tables

**Sweep vs. Compact**

| Aspect | Sweep | Compact |
|---|---|---|
| Uses Plan phase output | Gaps become free-list items | Relocation offsets, bricks, plug trees |
| Moves objects | No | Yes (sliding, plug by plug) |
| Updates references | No | Yes: stacks, cards, object fields, pre/post-plugs, finalization queue, handles |
| Memory traffic | Low, local | High; dominant in full compacting GCs |
| Fragmentation after | Remains (free list reuses it) | Only around pinned plugs |
| Default for | LOH/POH; gen2 in background GC | Most gen0/gen1 GCs |

**LOH compaction pause (Figure 10-10, i7-4770K, 16 GB)**

| LOH survivors | Approximate pause |
|---|---|
| A few hundred MB | 100–200 ms |
| Several GB | > 1 s |
| Server GC (8 heaps) | Somewhat faster: per-heap LOH compacts in parallel |

## Worked Example
**Scenario 10-1, LOH fragmentation.** *Problem*: A batch image processor reads frames larger than 85,000 B, produces slightly larger outputs, and keeps a `List<byte[]>` of 102,400-byte blocks. LOH ends up about 1.5–1.7 times the expected size (686 MB vs. 410 MB at 4,000 objects). *Tools and data*: (1) PerfView "GC Collect Only": GCStats "LOH Frag %" is about 48%. (2) PerfView ".NET": "Gen 2 Object Deaths (Coarse Sampling) Stacks" (includes LOH) shows dying `System.Byte[]`. Goto Item in Callers shows `Processor.Process` allocating thousands of them. Sampling uses `GCAllocationTick`, emitted every 100 KB per heap (`AllocationKind`: 0 SOH, 1 LOH, 2 POH). (3) SOS `!heapstat -inclUnrooted`: LOH 22% free plus 25% unrooted. `!eeheap -gc` lists 15 LOH segments. In the oldest segment, `!dumpheap` shows live 102,424 B arrays (rooted from `largeBlocks`) alternating with 78,974 B Free holes. In the newest segment, `!gcroot` on the roughly 99,6xx B arrays in between shows 0 roots or `DataFrame` locals. *Conclusion*: Short-lived, growing frame buffers die and leave holes that the long-lived blocks keep apart. Fix with `ArrayPool`/pooling (Chapter 6); fall back to `CompactOnce` or `GCConserveMemory`.

## Key Takeaways
1. Expect the cost of a compacting GC to scale with surviving bytes and the number of references. Keep hot data structures reference-light.
2. Pool large arrays (`ArrayPool<T>`) rather than relying on LOH compaction. Use `CompactOnce` plus a blocking `GC.Collect()` only when you cannot change the allocating code.
3. Diagnose LOH fragmentation with GCStats "LOH Frag %", "Gen 2 Object Deaths" callers, and SOS `!heapstat` / `!eeheap -gc` / `!dumpheap` on the oldest and newest segments.
4. Treat a suspension longer than 1 ms as a red flag (Rule 17), mid-life objects as the main gen2 cost (Rule 18), and pins as cheap only when very short or permanent (Rule 22).
5. Under container memory limits or `GCConserveMemory`, LOH compaction can happen automatically. Account for its pauses.

## Connects To
- **Ch 5**: Cards, segments/regions, 128 MB LOH segments (64-bit Workstation).
- **Ch 6**: The free-list reuses swept gaps; `ArrayPool` and object pools.
- **Ch 7**: Suspension (Rule 17), explicit GC (Rule 20), automatic LOH compaction under hard limits.
- **Ch 8 / Ch 9**: Roots relocated here (Rule 21); the plan data consumed here.
- **Ch 11**: Background GC never compacts gen2; `GCConserveMemory`.
- **Ch 12**: Finalization queue and `IDisposable`. **Ch 13**: POH and avoiding pinning.
