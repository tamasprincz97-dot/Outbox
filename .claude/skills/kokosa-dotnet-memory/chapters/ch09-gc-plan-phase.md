# Chapter 9: Garbage Collection – Plan Phase

## Core Idea
The Plan phase simulates a full compaction without moving anything. It splits the heap into plugs (live runs) and gaps (dead runs), stores relocation data inside the heap itself, and indexes it through a brick table. From that precise picture the GC chooses Compact or Sweep, and either phase then just consumes the data. Pinning is what makes planning complex and causes fragmentation and demotion.

## Frameworks Introduced
(This chapter's Summary has no numbered rules; Rules 17–22 for Chapters 7–10 are in Chapter 10.)

- **Plugs and gaps**: Walk the condemned (and younger) generations object by object, advancing by object size and stepping over `Free` pseudo-objects. Group adjacent marked objects into **plugs** and adjacent unmarked objects into **gaps**.
  - When to use: Use it as the mental model for what any GC "knows" after marking, both for compaction and for sweeping.
  - How: An internal bump-pointer allocator (`allocate_in_condemned_generations` / `allocate_in_older_generations`) "allocates" each plug in virtual post-compaction space. The difference between new and old address is the plug's **relocation offset**. The final allocation pointer gives the **compaction efficiency** (the bytes that would be reclaimed). Gaps become free-list items if Sweep is chosen.
- **Plug info stored in the preceding gap**: Each plug's info is written at the end of the gap that precedes it: gap size, relocation offset, and left/right child offsets. It takes 24 B on 64-bit (12 B on 32-bit).
  - When to use: Use it to understand why the minimum object size is 24 B on 64-bit, and why each generation starts with a min-size free object.
  - How: Overwriting dead memory avoids a separate side structure and keeps CPU cache locality. The plugs of a range are linked into a balanced **binary search tree** by their left/right offsets.
- **Brick table address translation**: Answers "where will the object at address X end up?"
  - When to use: The GC uses it constantly during relocation. It is also used to find the first object for card scanning.
  - How: (1) brick index = X / brick size (4,096 B on 64-bit, 2,048 B on 32-bit). (2) If the entry is < 0, jump back that many bricks and repeat. (3) If it is > 0, the plug-tree root is at brick start + (entry − 1); walk the tree to the plug that contains X. (4) The new address is X − relocation offset. An entry of 0 means the brick has no plugs.
- **Pinned plug handling (pre-plug / post-plug / extension)**: Pinned plugs get relocation offset 0 and are queued on the **pinned plug queue** (which reuses `mark_stack_array`).
  - When to use: Use it to reason about the hidden cost of pinning.
  - How: If a normal object directly precedes the pinned plug, its last 24 B are overwritten with plug info and saved as a **pre-plug** (the gap is counted artificially as 24 B). A pinned object's own memory must never be written, because unmanaged threads keep running, so the next single object after it is merged into the pinned plug (an **extended pinned plug**). If more live objects follow, a new normal plug starts there and the overwritten tail of the merged object is saved as a **post-plug**.
- **Demotion**: To avoid leaving large free gaps, the allocator fills the space before a pinned plug with normal plugs and places the generation start before the pinned plug. The pinned plug therefore stays in a younger generation than promotion rules say.
  - When to use: Use it when a pinned object "fails" to age as expected.
  - How: Three outcomes for a gen1 pinned plug: if the gap before it fits normal plugs, it is demoted to gen0; if the gap also fits the gen1 start, it stays in gen1; if the gap is too small, the plug is promoted normally to gen2 and the free space is left as fragmentation. The allocator cannot split plugs.
- **Decide on compaction** (`gc_heap::decide_on_compacting`): Compact if any of these holds: it is the last full GC before an OOM; compaction was explicitly induced; the ephemeral segment is running out; too few free regions remain for the gen0 budget; a generation's fragmentation exceeds both its size and ratio thresholds (Table 9-1); or memory load is high and compaction would reclaim enough.
- **Special regions** (experimental, `DOTNET_GCEnableSpecialRegions=1`):
  - **Swept-in-plan (SIP)**: A region with more than 90% survivors is swept directly during planning, with no compaction simulation.
  - **Dynamic promotion**: If gen2 roots keep more than 90% of such a region alive, the region (even a gen0 one) is promoted straight to gen2. This trades memory for less GC CPU.

## Key Concepts
- **Plug**: A run of adjacent marked objects that moves as a unit during compaction.
- **Gap**: A run of adjacent unmarked objects. Its tail stores the next plug's info; after a Sweep it becomes free-list space.
- **Relocation offset**: How far a plug will move during compaction (0 for pinned plugs).
- **Brick / brick table**: A 4 KB (64-bit) address range and its 16-bit entry pointing to that range's plug-tree root (positive), "no plugs" (0), or "continue N bricks back" (negative).
- **Pinned plug queue**: Side storage for pinned-plug data that does not fit in the plug info: saved pre-/post-plugs and the free space before each pinned plug.
- **Pre-plug / post-plug**: The 24-byte tails of normal objects adjacent to a pinned plug, overwritten with plug info and saved for later restoration.
- **Extended pinned plug**: A pinned plug plus the single object that follows it, which then becomes unmovable as well ("converted pin").
- **Demotion**: An object ending up in a lower generation than normal promotion would place it, or not being promoted at all. With segments, only pinned plugs can be demoted.

## Mental Models
- Think of the Plan phase as **"do the compaction on paper, then decide."** Sweep and Compact are just consumers of its output, and since gen0/gen1 GCs are usually compacting, the plan is rarely wasted.
- Think of the heap during planning as **temporarily corrupted on purpose**. Gap tails and pre-/post-plug areas are overwritten, so a dump taken during planning is not walkable.
- Think of every pinned object as **pinning its next neighbor too, and forcing copies of its other neighbors' tails**. More pins mean more memory traffic, more unmovable memory, and more fragmentation.
- Use the "short-lived or long-lived" rule for pins: a pin that dies in gen0 or lives in gen2 is cheap; a mid-life pin in the middle of the ephemeral range is what fragments.

## Anti-patterns
- **Pinning a small buffer that is followed by a big live object**: The extension rule makes that neighbor unmovable too.
- **Assuming a dump is corrupt when SOS reports "not in a valid state for traversal"**: Check whether a thread is inside `gc_heap::plan_phase`, or whether the wrong SOS version is loaded.
- **Using only `!GCHandles` to audit pinning**: It shows handle pins but misses `fixed`/stack pinning, which is often the dominant source.
- **Expecting LOH to compact on its own**: LOH is swept by default and compacts only when explicitly requested or when `GCConserveMemory` is enabled.

## Code Examples
```
> !dumpheap -stat
The garbage collector data structures are not in a valid state for traversal...
> !findstack coreclr!wks          # coreclr!srv / clr!wks / clr!srv for other flavors
Thread 000, 6 frame(s) match
  * 00 ... CoreCLR!WKS::gc_heap::plan_phase+0xa9
  * 01 ... CoreCLR!WKS::gc_heap::gc1+0x178
```
- **What it demonstrates**: How to confirm that a dump was captured mid-Plan phase. The runtime wraps `plan_phase(n)` in `GCScan::GcRuntimeStructuresValid(FALSE/TRUE)`, and that is the only such guard.

```csharp
fixed (IntPtr* ptr = this.accessor.DbBinding) { /* MEDBBINDING[] pinned */ }
```
- **What it demonstrates**: Stack pinning in `SqlCeCommand` that `!GCHandles` cannot see. `PinObjectAtGCTime` and "Pinning At GC Time Stacks" report it as "StackPinned".

## Reference Tables

**Fragmentation thresholds (compaction triggers when both are exceeded)**

| Generation | Fragmentation size (`fragmentation_limit`) | Fragmentation ratio (`fragmentation_burden_limit`) |
|---|---|---|
| Gen0 | 40,000 B | 50% |
| Gen1 | 80,000 B | 50% |
| Gen2 | 200,000 B | 25% |

**SOH vs. LOH planning**

| Aspect | SOH | LOH |
|---|---|---|
| Plug granularity | Runs of adjacent live objects | Each live object is its own plug |
| Plug info | 24 B: gap size, reloc, left/right | Relocation offset only, stored in 32 B padding (4 pointers) |
| Pre-/post-plugs | Yes, around pinned plugs | Not needed (padding) |
| Plug tree + bricks | Yes | No (direct offset) |
| Generation boundaries / demotion | Yes (segments) | No |
| Default action | Compact or sweep | Sweep (compact only on request / `GCConserveMemory`) |

## Worked Example
**Scenario 9-2, investigating pinning.** *Problem*: The `\.NET CLR Memory\# of Pinned Objects` counter (.NET Framework only) is high. Is the pinning intentional? *Tools*: (1) A PerfView session with ".NET" checked. GCStats GC Events by Time "Pinned Obj" confirms the count; on .NET Core, start here. (2) `GC/PinObjectAtGCTime` events show TypeName. Their stacks are always inside the GC, so `@StacksEnabled=true` does not help. (3) Advanced Group > "Pinning At GC Time Stacks": By Name shows NonGen2, and Goto Item in Callers (F10) shows mostly "StackPinned" `SqlCeCommand`, `SqlCeConnection`, and `MEDBBINDING[]`. (4) Grepping for `fixed` on those types finds `SqlCeCommand.ExecuteCommandText`. (5) `!GCHandles Pinned` in a dump lists only handle pins. A `.gcdump` [.NET Roots] CallTree with Fold%, FoldPats, and GroupPats cleared shows pinned locals, but only as a snapshot. *Conclusion*: `PinObjectAtGCTime` covers both sources. Act only if pinning causes real fragmentation (Chapter 13).

**Other scenarios**
- **9-1**: A dump in which SOS reports invalid GC structures was taken during `plan_phase`. Confirm with `!findstack coreclr!wks`.

## Key Takeaways
1. Use `PinObjectAtGCTime` events (PerfView "Pinning At GC Time Stacks") to audit pinning. `!GCHandles` misses `fixed` pins.
2. Keep pins either very short (dead in gen0) or permanent (gen2/POH). Mid-life pins in ephemeral memory cause fragmentation and demotion.
3. Each pinned object also pins the next object and forces pre-/post-plug copies, so pin as few objects as possible and avoid pinning next to large live objects.
4. Compaction is fragmentation-driven: gen2 compacts when fragmentation exceeds 200,000 B *and* 25% of the generation.
5. An SOS "not in a valid state for traversal" message means the dump was likely taken in `plan_phase` (or the wrong SOS is loaded). Take another dump.
6. LOH plans simply (one plug per object, 32 B padding) but is swept by default. Use `GCConserveMemory` or explicit compaction if LOH fragmentation hurts.

## Connects To
- **Ch 6**: `Free` objects make the heap walkable.
- **Ch 7**: Static data (`fragmentation_limit`, `fragmentation_burden_limit`), regions vs. segments.
- **Ch 8**: The mark and pin bits consumed here; `PinObjectAtGCTime`.
- **Ch 10**: Sweep and Compact consume all of the plan data.
- **Ch 11**: `GCConserveMemory` (LOH compaction).
- **Ch 13**: Avoiding pinning. **Ch 15**: A ClrMD pinned-handle lister.
- **SOS `!DumpGCData`**: Undocumented "interesting data points" (pre/post pins, converted pins).
