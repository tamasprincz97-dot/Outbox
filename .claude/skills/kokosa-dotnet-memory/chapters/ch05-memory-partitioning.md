# Chapter 5: Memory Partitioning

## Core Idea
The GC heap is partitioned so the GC never has to treat gigabytes uniformly. It is split by **size** (SOH vs. LOH at 85,000 bytes), by **lifetime** (generations 0/1/2, built on the generational hypothesis) and by **kind** (POH for pinned buffers, NonGC Heap for immortal read-only objects). Cross-generation references are tracked cheaply by write barriers, card tables and card bundles. Physically, the heap is made of segments before .NET 7 and of regions in 64-bit .NET 7+.

## Frameworks Introduced
- **Rule 11 – Monitor Generation Sizes**: The generational GC relies on the generational hypothesis. Allocation patterns that violate it hurt GC performance.
  - When to use: Load tests, pre-production soak tests, and any suspected leak.
  - How: Track gen0, gen1, gen2 and LOH sizes over time (PerfMon, ETW `GCHeapStats_V2`, dotnet-counters). Watch for two red flags. (1) A generation **grows constantly**, even slowly and across many GCs, which means a likely leak. (2) A generation **changes very frequently**, which means heavy promotion/death traffic and expensive GCs. Also measure CPU overhead (`% Time in GC`), because a stable but churning gen2 can still be costly. Related: Scenarios 5-1, 5-2.
- **Rule 12 – Avoid Unnecessary Heap References**: The cheapest cross-generational reference is one that does not exist.
  - When to use: Designing long-lived caches, buffers, trees and graphs that constantly receive new objects.
  - How: Assigning young objects into old containers dirties cards and adds work to every ephemeral GC. Where feasible, replace object references with indices into an array (e.g., `uint left_index` instead of `Node left`). Benchmark the trade-off: array allocation strategy and the extra lookup per traversal step.
- **Rule 13 – Monitor Segment Usage**: Segments and regions are normally invisible, but their layout offers diagnostic clues and can cause problems, especially in 32-bit.
  - When to use: Low-level dump analysis, OOM investigations, 32-bit processes.
  - How: Inspect with `!eeheap` (WinDbg/SOS) or VMMap. Segment sizes reveal bitness and GC mode (see Table 5-3). Use segment address ranges to scope `!dumpheap`. Related: Scenarios 5-2, 5-3.
- **Generational hypothesis**: *Weak* (infant mortality): most young objects die quickly, which is well confirmed. *Strong*: the older an object, the longer it is likely to live, which is only partially confirmed. .NET promotes a survivor of a gen N GC to gen N+1, with exceptions called *demotion*. Collecting gen N also collects all younger generations, so the only possible GCs are **gen0**, **gen0+1**, or **full (0+1+2+LOH/POH)**.
- **Remembered set via write barrier + card table**: The JIT emits a write barrier (`JIT_WriteBarrier`, or `JIT_CheckedWriteBarrier` when the target may not be on the managed heap) for every store of a managed reference into a heap object's field. The barrier performs the store and, if the stored reference points into the ephemeral range, sets the card byte for the destination address to `0xFF`. During an ephemeral GC, objects in set cards of older generations are treated as extra roots.
- **Card bundles**: A second-level, coarser bitmap over card words. Ephemeral GCs scan bundles first, then only the dirty card words. Since .NET 5 the write barrier maintains it in software on all OSes (`FEATURE_MANUALLY_MANAGED_CARD_BUNDLES`). Earlier, Windows used the OS write watch (`MEM_WRITE_WATCH` + `GetWriteWatch`, read in `gc_heap::update_card_table_bundle()`).
- **Segment / region reuse**: Before regions, an empty segment was either released with `VirtualFree` or *hoarded* (kept reserved, mostly decommitted, and put on a reuse list). Hoarding is off by default. Enable it with `GCRetainVM` (env var or registry) or `System.GC.RetainVM`; IIS-hosted ASP.NET turns it on. With regions, empty regions go into per-heap `region_free_list`s (basic, large, huge). Each one ages by one per GC (max 99), and regions older than max(20, #heaps) are decommitted at the end of a non-concurrent GC. The reserved range is never released, so hoarding settings do not apply.

## Key Concepts
- **SOH (Small Object Heap)**: Objects < 85,000 bytes (shallow size). It is split into generations and can be compacted or swept, as decided in the Plan phase. Alignment is 4 B on 32-bit and 8 B on 64-bit.
- **LOH (Large Object Heap)**: Objects ≥ 85,000 bytes, mostly arrays and big strings. It is generation 3 internally but logically gen2 (collected only with gen2). It is swept by default, always 8-byte aligned. The threshold can only be raised, via `LOHThreshold`.
- **POH (Pinned Object Heap)**: Since .NET 5. Allocate into it with `GC.AllocateArray<T>(n, pinned: true)` / `GC.AllocateUninitializedArray<T>(n, pinned: true)`. It was intended for blittable arrays (I/O buffers in Kestrel, `System.Net.Sockets`); before .NET 8 non-blittable `T` throws `ArgumentException`. It also hosts the runtime's `PinnedHeapHandleTable` arrays.
- **NonGC Heap (NGCH, "Frozen heap")**: Holds string literals < 64 KB, `RuntimeType` objects from `typeof()`/`GetType()`, and reference-free static structs. They are never collected or moved, so the JIT embeds direct addresses without write barriers. `GC.GetGeneration` returns 2 before .NET 8 and `int.MaxValue` in .NET 8.
- **PinnedHeapHandleTable**: Linked buckets of pinned `Object[]` arrays in the POH. They root the string intern pool, per-domain statics and reflection data. Before .NET 7 they were in the LOH (`LargeHeapHandle`).
- **Ephemeral generations / segment**: Gen0 + gen1. Before regions, a single *ephemeral segment* held them, with all other SOH segments being gen2-only.
- **Card**: 256 B (64-bit) or 128 B (32-bit) of old-generation memory, one bit each. The barrier writes whole bytes, so the effective granularity is 2,048 B.
- **Regions**: The 64-bit .NET 7+ heap unit. *Basic* regions (normally 4 MB) hold gen0/1/2, each region exactly one generation. *Large* regions (8× basic, normally 32 MB) hold LOH/POH. *Huge* regions are sized to fit an oversized LOH object. Free regions can be reused across generations, which enables DPAD (Ch 8).
- **heap_segment**: The runtime class describing a segment or region (`mem`, `allocated`, `gen_num`, `flags`). It is used by `gc_heap`, which holds one heap's GC logic (static in Workstation mode, one instance per core in Server mode).

## Mental Models
- Think of **generations under segments** as movable boundaries in contiguous memory: promotion moves the boundary, not the objects. With **regions**, a generation is a *list of regions*.
- Think of **card tables** as a precision/cost dial. A card per object would be an exact remembered set. One card per generation would mean a full-graph scan. .NET picks 256 B cards written as 2 KB bytes, then 2 MB bundle bytes on top.
- Use **"reserved ≠ committed"** whenever VMMap shows terabytes or half-empty LOH segments. Only committed memory costs RAM or page file. Reserved memory costs only address space, which matters in 32-bit.
- Use **gen2 sawtooth = normal, rising gen2 peaks = suspicious**. Gen0 and gen1 are small and noisy, so leaks show up as a creeping gen2 (or LOH) maximum.

## Anti-patterns
- **Reading `\.NET CLR Memory\Gen 0 heap size` as the gen0 size**: For legacy reasons it reports the gen0 *allocation budget*. Use ETW `GCHeapStats_V2` (`GenerationSize0`) for the real value.
- **Trusting 1-second PerfMon samples for gen0/gen1 dynamics**: Several GCs per second are invisible. Use PerfView *GC Collect Only* ETW traces.
- **Assuming an object with a big array field is "large"**: The 85,000-byte rule uses shallow size. The field is just a reference, and the array itself goes to the LOH.
- **Churning `double[]` of ≥1,000 elements on 32-bit**: They go to the 8-byte-aligned LOH and fragment it. Pool them instead (Scenario 6-1).
- **Mistaking many Domain High/Low Frequency heaps for a leak**: Check the `.NET CLR Loading` counters first. If they are flat, the heaps are just a large but stable type population.
- **Running a busy server app on 32-bit Workstation GC unknowingly**: You get tiny 16 MB segments and a constrained address space. Check with `!eeversion` / `lmf`.

## Code Examples
```csharp
// 32-bit runtime only: double arrays >= 1000 elements go to the LOH
double[] a1 = new double[999];  Console.WriteLine(GC.GetGeneration(a1)); // 0
double[] a2 = new double[1000]; Console.WriteLine(GC.GetGeneration(a2)); // 2 (LOH)
// Pinned-from-birth buffer in the POH (.NET 5+)
byte[] buf = GC.AllocateUninitializedArray<byte>(4096, pinned: true);
```
- **What it demonstrates**: The alignment-driven LOH exception (an 8,000-byte object in the LOH) and the explicit POH allocation API.

```asm
; JIT_WriteBarrier_PostGrow64 (rcx = dest field address, rdx = stored ref)
mov  [rcx], rdx                  ; the actual store
mov  rax, <ephemeral_low>  ; cmp rdx, rax ; jb Exit    ; ref not ephemeral -> done
mov  r8,  <ephemeral_high> ; cmp rdx, r8  ; jae Exit
mov  rax, <card_table>
shr  rcx, 0Bh                    ; dest / 2048 -> card byte index
cmp  byte ptr [rcx+rax], 0FFh
jne  UpdateCardTable             ; set whole byte = 8 cards = 2 KB
```
- **What it demonstrates**: The barrier checks only that the *source* reference is ephemeral, never that the destination is old, so young-to-young stores also dirty cards (they are ignored at Mark time). Variants are patched in at runtime by `WriteBarrierManager::ChangeWriteBarrierTo`: `PreGrow64`/`PostGrow64` (Workstation), `SVR64` (sets cards unconditionally), and `WriteWatch_*`.

```
!eeheap                                  // segments/regions per generation, POH, LOH, Frozen heap
!heapstat                                // per-gen sizes + free space %
!dumpheap -stat <begin> <end>            // type stats within one segment/region
!dumpheap -mt <MT> <begin> <end>         // instances of one type in range
```
- **What it demonstrates**: How to scope heap analysis to one segment or region, e.g., the oldest gen2 segments, to find long-lived leakers.

## Reference Tables

| Generation | ETW `GCHeapStats_V2` | PerfMon `\.NET CLR Memory(x)\` | dotnet-counters |
|---|---|---|---|
| 0 | GenerationSize0 | Gen 0 heap size (**budget**) | Gen 0 Size (B) |
| 1 | GenerationSize1 | Gen 1 heap size | Gen 1 Size (B) |
| 2 | GenerationSize2 | Gen 2 heap size | Gen 2 Size (B) |
| 3 (LOH) | GenerationSize3 | Large Object Heap size | LOH Size (B) |
| 4 (POH) | GenerationSize4 | Pinned Object Heap size | POH (Pinned Object Heap) Size (B) |

All of them measure the heap state right after a GC. `GC.GetGeneration` returns 2 for LOH/POH objects (internally `gen_to_oh()` maps a generation to object heap 0 = SOH, 1 = LOH, 2 = POH).

**Table 5-3 – Default segment size (pre-.NET 7)**

| | Workstation 32-bit | Workstation 64-bit | Server 32-bit | Server 64-bit |
|---|---|---|---|---|
| SOH | 16 MB | 256 MB | 64 MB (≤4 CPU) / 32 MB (≤8) / 16 MB (>8) | 4 GB (≤4 CPU) / 2 GB (≤8) / 1 GB (>8) |
| LOH | 16 MB | 128 MB | 32 MB | 256 MB |

Initial reservation patterns: all-at-once (one block), two-stage (SOH block + LOH block), each-block (Server, one block per segment). Each segment's first page (0x1000) holds the `heap_segment` header.

| Card structure (64-bit) | Covers |
|---|---|
| 1 card bit | 256 B (128 B on 32-bit) |
| 1 card byte | 2,048 B |
| 1 card word (32 cards, DWORD) | 8,192 B |
| 1 card bundle bit (32 card words) | 256 KB |
| 1 card bundle byte | 2 MB |
| 1 card bundle word | 8 MB |

For a 2 GB gen2: 1 MB of card table vs. 1,024 B of card bundles.

| Regions (.NET 7+, 64-bit) | Value |
|---|---|
| Reserved range | `GCHeapHardLimit` if set; else min(½ virtual address space, max(2 × physical RAM, 256 GB)) |
| Basic region | 4 MB if range/2/#heaps/19 ≥ 4 MB, else 2 MB, else 1 MB (practically always 4 MB unless >1,724 cores) |
| Large region (LOH/POH) | 8 × basic (32 MB) |
| Initial layout | POH, gen2, gen1, gen0, LOH regions in one block (per heap in Server mode); 1 page committed each |
| NGCH | Separate on-demand frozen segments: first 4 MB reserved / 64 KB committed, size doubles when full |
| Revert to segments | `DOTNET_GCName=clrgc.dll` (Windows) / `libclrgc.so` (Linux, macOS) |

Segment/region lifecycle ETW events: `GCCreateSegment_V1` (Address, Size, ClrInstanceID, Type = SmallObjectHeap / LargeObjectHeap / ReadOnlyHeap / PinnedObjectHeap (= 3)) and `GCFreeSegment_V1`.

## Worked Example
**Scenario 5-2 – nopCommerce Memory Leak?** This was a one-hour JMeter load test (home page, then a category, then a tag, with think times).
1. PerfMon: `# Total committed Bytes` climbs for ~20 minutes, drops, and repeats. Gen0 (budget) is stable at 4,194,300–6,291,456. Gen1 is noisy but flat. The LOH grows only to ~38 MB. **Gen2 shows a sawtooth peaking at 1,314,381,592 bytes**, so it is the suspect.
2. VMMap shows lots of Domain 1 Low/High Frequency heaps. This is a false lead: the `.NET CLR Loading` counters (`Bytes in Loader Heap`, `Current Assemblies`, ...) stay flat. VMMap also shows short addresses, a single ephemeral segment and 16 MB gen2 segments, which means a 32-bit Workstation GC. WinDbg confirms it (`.loadby sos clr`, then `!eeversion` gives `4.7.2117.0 ... Workstation mode`, and `lmf` shows the 32-bit `clr.dll`).
3. `!heapstat`: gen2 = 1,217,024,356 B with only 10,981,728 B free, so fragmentation is not the issue. `!eeheap` lists dozens of ~16 MB segments.
4. `!dumpheap -stat` on an early (old) segment shows ~33,800 `Microsoft.Extensions.Caching.Memory.CacheEntry` objects plus their `PostEvictionDelegate`s and strings. `!dumpheap -mt`, then `!DumpObj` shows keys like `Nop.pres.widget-79740-1-left_side_column_after_category_navigation-DefaultClean`. Netext `!wfrom` lists thousands of keys that differ only in the leading number.
5. `!gcroot` shows the path ProductTagService, then MemoryCacheManager, then MemoryCache, then CacheEntry. The widget cache key includes `CurrentCustomer.Id`, which comes from a cookie for anonymous users. The JMeter script lacked an **HTTP Cookie Manager**, so every request created a new customer and a new cache entry per widget.

Conclusion: knowing about generations and segments showed *where* to look (the old gen2 segments). The root cause was the test setup, not the product.

Other scenarios:
- **5-1**: Healthy-app baseline. A 170-minute nopCommerce load test shows a stable gen0 budget, a noisy gen1 and a gen2 sawtooth (52 MB–447 MB) with no upward trend. It also compares 1-second PerfMon samples with exhaustive ETW `GCHeapStats_V2` data.
- **5-3**: "LOH waste?" On 64-bit Workstation, 128 MB LOH segments each fit only one ~76 MB array (10,000,000 refs × 8 B), so ~52 MB per segment stays *reserved*, not committed. The OOM was genuine RAM and page-file exhaustion. This only matters for address space in 32-bit, where splitting the arrays would help.

## Key Takeaways
1. Remember **85,000 bytes** (shallow size): at or above it, objects go to the LOH, which is collected only with gen2 and swept rather than compacted by default. Large temporary buffers are therefore expensive.
2. Healthy apps collect older generations less often. A rising gen2 or LOH *maximum* across GCs is the classic leak signature, so always pair sizes with `% Time in GC`.
3. Every reference store into a heap object runs a write barrier. Old-to-young references cost card scanning on every ephemeral GC, so prefer designs with fewer of them (indices, value types).
4. Use the POH (`pinned: true`) for long-lived pinned I/O buffers instead of pinning gen0 objects.
5. Regions (.NET 7+, 64-bit) replace segments. Expect 256 GB+ reserved with tiny commits, one generation per region, and free-region reuse. Segment-era knobs like `GCRetainVM` do not apply. On segment-era runtimes, segment sizes reveal GC mode and bitness.

## Connects To
- **Ch 1**: Mutator.Write, write barriers, copying vs. sweeping collectors.
- **Ch 2**: Reserved vs. committed memory, `MEM_WRITE_WATCH`, address-space limits.
- **Ch 4**: Interning and statics rooted through the PinnedHeapHandleTable, NonGC Heap literals, loader heaps.
- **Ch 6**: Allocation into segments and regions, Rule 15 – Avoid Excessive LOH Allocations, array pooling (Scenario 6-1).
- **Ch 7–10**: The Mark phase using cards, Plan (sweep vs. compact), DPAD and demotion (Ch 8), brick tables (Ch 9), Rule 18 – Avoid Mid-Life Crisis (Ch 10).
- **Ch 11**: Workstation vs. Server GC, `GCHeapHardLimit`, `LOHThreshold`.
- **Ch 15**: An undocumented API for custom frozen segments.
- **Mono**: Uses an 8,000-byte threshold (Large Object Space), a 4 MB Nursery and a Major Heap, and promotes by copying.
