# Chapter 8: Garbage Collection – Mark Phase

## Core Idea
The Mark phase decides liveness by tracing from roots (stack/register slots described by GC info, finalization queues, cross-generation card roots, and GC handles) through the object graph; every "memory leak" in managed code is simply a root you did not expect still holding a graph, so diagnosis means finding that root.

## Frameworks Introduced
(This chapter's Summary has no numbered rules; Rules 17–22 covering Chapters 7–10 are listed in Chapter 10.)

- **Object traversal and marking (mark stack)**: Starting at a root address, the GC (1) converts an interior pointer to the containing object's start, (2) sets the pinned bit in the object header if the root is pinned (POH objects count as pinned anyway), (3) walks outgoing references depth-first using an explicit heap-allocated **mark stack** rather than recursion.
  - When to use: Use this model to reason about why a subgraph stays alive or why marking cost scales with live objects rather than dead ones.
  - How: For each popped object, skip it if it is already marked or lives in an older (non-condemned) generation. Otherwise set the mark bit in the low bits of the MethodTable pointer and push its reference fields (offsets come from the MethodTable). The mark and pinned bits exist only during GC; the Plan phase clears them. (Source entry points: `GCHeap::Promote`, `gc_heap::mark_object_simple`, `mark_object_simple1`.)
- **Root kinds scanned in order**: stack roots, then finalization roots, then card roots, then handle roots. An already-marked object is never revisited, so each later kind only extends the graph. As a result, the per-kind byte counts in `MarkWithType` events are incremental.
- **Eager root collection**: In Release builds, once a method is at Tier1, the JIT reports a local as a live root only up to its last use, not to the end of its lexical scope. An object can even die while one of its own instance methods is still running.
  - When to use: Use it to explain anything that behaves one way in Debug and another in Release, especially Timers, Mutexes, file handles, and finalizers that fire early.
  - How: Extend lifetime with `GC.KeepAlive(obj)` placed after the last point where the object must stay alive, or better, call `Dispose()` / use a `using` block at that point. To reproduce the behavior, disable Tiered Compilation (`<TieredCompilation>false</TieredCompilation>`) or mark the method `[MethodImpl(MethodImplOptions.AggressiveOptimization)]`.
- **Memory leak investigation procedure**:
  - When to use: Use it when process memory grows over time.
  - How: (1) Work out which part of memory is growing and rule out an unmanaged leak first (Chapter 4). (2) Confirm a managed leak: memory must keep growing *despite* compacting gen2 GCs. Check gen2 GC counts and condemned reasons in PerfView GCStats. If no full GC has happened yet, force one by enabling keyword `0x800000` (CLR_MANAGEDHEAPCOLLECT_KEYWORD). (3) Analyze either one snapshot (look for large out-of-place groups, usually gen2/LOH) or, preferably, diff two or more snapshots taken during growth. (4) In production, prefer a `.gcdump` (dotnet-gcdump/PerfView) over a full dump. (5) Do not start with strings: they always dominate.
- **Generational aware analysis**: The runtime can capture, by itself, a nettrace showing which younger objects were kept alive by older-to-younger references during a specific GC.
  - When to use: Use it when `MarkWithType` shows GC_ROOT_OLDER (type 3) dominating promotions.
  - How: Set `DOTNET_GCGenAnalysisGen` (the minimum generation), `DOTNET_GCGenAnalysisBytes` (the promotion threshold, in hex), and optionally `DOTNET_GCGenAnalysisIndex` (skips the first N GCs). Run the app until `gcgenaware.PID.nettrace.completed` appears, then open the trace in PerfView and use the Gen 0 / Gen 1 Walkable Objects Stacks views.

## Key Concepts
- **Mark stack**: A growable, heap-allocated stack that lets the GC traverse the graph depth-first without recursion, so marking cannot overflow the thread stack.
- **Stack roots**: Live reference-holding locals and arguments of every frame on every managed thread's call stack. They can sit in stack slots or in CPU registers.
- **GC info**: Dense, JIT-emitted per-method data that records which register/stack slots hold live references at each safe point (partially interruptible code) or at each instruction range (fully interruptible code).
- **Untracked root**: A slot with no lifetime information, treated as live for the whole method body whenever it is non-zero. This is the one case where nulling a local can help.
- **Pinned local**: An IL local marked `pinned`, created by `fixed`. It becomes a pinned root only while the GC is running, so a memory dump never shows it. Track it with the `PinObjectAtGCTime` ETW event instead.
- **Interior pointer**: A reference into the middle of an object, such as an array element or an embedded struct field. The GC maps it back to the start of the containing object.
- **GC internal (card) roots**: Older-to-younger references found by scanning set cards during gen0/gen1 GCs. Bricks are used to find the first object of a card range in the SOH.
- **Card efficiency ratio**: How many of the scanned cards actually point into gen0. If it falls below 30% (set with `DOTNET_GCLowSkipRatio`), the GC condemns gen1 instead (an "Internal Tuning" condemned reason).
- **Handle roots**: Entries in the global handle table: Strong, Pinned, AsyncPinned (unpinned automatically when the I/O completes), SizedRef, and RefCounted. Statics and interned strings are reachable through POH `Object[]` arrays held by handles.

## Mental Models
- Think of a local's lifetime as running to its **last use, not to its closing brace**, in optimized code. Debug builds and Tier0 code stretch it to the end of the scope, which is why the bug "only happens in Release."
- Think of statics and interned strings as **ordinary objects referenced from a POH `Object[]` that a handle keeps alive**. Many `System.Object[]` roots in `!gcroot` output usually mean "this is a static," not that something is wrong.
- Use "what root holds this graph?" as the only useful leak question. Reachability determination is never buggy; something keeps holding a reference.
- Think of a growing heap without compacting full GCs as **not yet a leak**. It may just be that no full GC has been needed yet, or fragmentation left behind by background GCs.

## Anti-patterns
- **Setting locals to `null` "to help the GC"**: The JIT already knows the last use and removes the redundant stores. The only exception is untracked locals holding very expensive resources.
- **Relying on lexical scope to keep a side-effecting object alive** (a `Timer`, a `Mutex`, a file lock): in Release/Tier1 it can be collected right after creation and the timer silently stops.
- **Calling it a leak without confirming compacting gen2 GCs**: Gen2 growth before any full GC, or fragmentation from non-compacting background GCs, looks the same at first glance.
- **Starting leak analysis from `System.String`**: Strings dominate every dump. Follow other leads first.
- **Hunting `fixed` pinning in dumps**: Pinned locals are pinned only during a GC. Use `PinObjectAtGCTime` events or PerfView Heap Snapshots instead.

## Code Examples
```csharp
static void Main()
{
    var timer = new Timer(_ => Console.WriteLine(DateTime.Now), null, 0, 100);
    Console.WriteLine("Hello World!");
    GC.Collect();          // in Release/Tier1 the timer is already unreachable here
    Console.ReadLine();
    GC.KeepAlive(timer);   // extends the root up to this point (or: timer.Dispose())
}
```
- **What it demonstrates**: Eager root collection stops the Timer after one tick unless `GC.KeepAlive` (an empty, `NoInlining`, JIT-intrinsic method since .NET 5) or `Dispose` keeps it reachable.

```
> !name2ee MyApp.dll!MyApp.Scenarios.LexicalScopeExample   -> MethodDesc
> !gcinfo <MethodDesc>        # safe points / live slots (+rax, +sp+30(pinned)(interior))
> !u -gcinfo <MethodDesc>     # JITted code interleaved with GC info
> !gcroot <addr>              # path from root: Thread/register, HandleTable (pinned/strong handle)
> !gcwhere <addr>             # which heap/segment/generation ("pinned" = POH)
> !gchandles                  # list Strong/Pinned/WeakShort/WeakLong handles
```
- **What it demonstrates**: The SOS workflow for inspecting GC info and root kinds. "is a safepoint" lines mean partially interruptible code; "interruptible" plus `+rax`/`-rax` liveness changes mean fully interruptible code.

```
dotnet-trace collect -p <pid> --providers Microsoft-Windows-DotNETRuntime:800000
```
- **What it demonstrates**: Subscribing with keyword 0x800000 (CLR_MANAGEDHEAPCOLLECT_KEYWORD) forces a full GC, so you can confirm a leak without waiting for one.

## Reference Tables

**Root kinds (`_GC_ROOT_KIND`, the `Type` field of the `MarkWithType` ETW event)**

| Value | Kind | Meaning |
|---|---|---|
| 0 | GC_ROOT_STACK | Stack/register roots from GC info |
| 1 | GC_ROOT_FQ | Finalization queue (ready-for-finalization objects) |
| 2 | GC_ROOT_HANDLES | Strong/pinned handles |
| 3 | GC_ROOT_OLDER | Older-to-younger references found through cards |
| 4 | GC_ROOT_SIZEDREF | Sized-ref handles (not incremental) |
| 5 | GC_ROOT_OVERFLOW | Mark stack overflow processing |
| 6 | GC_ROOT_DH_HANDLES | Dependent handles |
| 7 | GC_ROOT_NEW_FQ | New finalization queue entries |
| 8 | GC_ROOT_STEAL | Mark stealing (Server GC) |
| 9 | GC_ROOT_BGC | Background GC |

**Pinning sources**

| Source | Root lives in | Visible in dump? | How to find |
|---|---|---|---|
| `fixed` / pinned IL local | Stack (GC info, untracked + pinned) | No (pinned only during GC) | `PinObjectAtGCTime` event, PerfView |
| `GCHandle.Alloc(o, GCHandleType.Pinned)` | Handle table | Yes | `!gchandles`, `!gcroot` |
| AsyncPinned handle | Handle table (runtime I/O) | Yes | Ignore unless massive async I/O causes fragmentation |
| POH object | Always treated as pinned | Yes | `!gcwhere` shows "pinned" |

## Worked Example
**Scenario 8-1, nopCommerce memory leak?** A JMeter load test (home page, category, tag, in a loop) shows managed memory climbing even though gen2 GCs run regularly. *Approach 1, single snapshot*: In PerfView Take Heap Snapshot, sorted By Name on Inc, Autofac holds about 74% of objects and many `Microsoft.Extensions.Caching.Memory.CacheEntry` objects are present. Referred-From leads to `MemoryCacheManager` held by `ProductTagService`. This is ambiguous: IoC containers normally hold most objects, and that reference is transient. *Approach 2, diff two snapshots* taken 3 minutes apart: the Diff By Name view shows positive Exc/Inc for `CacheEntry` and other caching types. Under steady traffic, new entries should balance expired ones (net about zero), so the caching mechanism is the culprit. The real cause was a badly prepared load test. **Conclusion**: diffing finds the growth much faster than reading one snapshot.

**Other scenarios**
- **8-2**: Export `MarkWithType` events to CSV and chart promoted bytes per root kind.
- **8-3**: Generational aware analysis traces dominant Older roots in WordStatsApp to a LOH `String[]` referencing gen0 strings.

## Key Takeaways
1. Never null out locals for the GC. Use `GC.KeepAlive` or `Dispose`/`using` only when an object with side effects must outlive its last use.
2. When behavior differs between Debug and Release, suspect eager root collection (Tier1 only). Reproduce it with `TieredCompilation=false` or `AggressiveOptimization`.
3. Confirm a managed leak only after compacting gen2 GCs fail to stop the growth. Force a GC with keyword `0x800000` if needed.
4. Diff two or more heap snapshots (PerfView Diff, dotnet-gcdump) rather than staring at one. In production, prefer `.gcdump`.
5. Use `!gcroot`, `!gchandles`, and `!gcwhere` to classify roots. `Object[]` in the POH under a handle means statics or interned strings.
6. Use `MarkWithType` events and generational aware analysis (`DOTNET_GCGenAnalysis*`) to find out which root kind, especially older-to-younger, keeps young objects alive.

## Connects To
- **Ch 4**: Unmanaged leak diagnosis and handle types.
- **Ch 5**: Cards and remembered sets (internal roots); Scenario 5-2 is the same nopCommerce leak.
- **Ch 7**: Safe points, interruptibility, EE suspension, and the Internal Tuning condemned reason.
- **Ch 9**: The Plan phase consumes and clears the mark and pin bits; Scenario 9-2 covers pinning.
- **Ch 12**: Finalization roots and weak handles.
- **Ch 15**: ClrMD for walking roots programmatically.
- **PerfView / dotnet-gcdump / WinDbg+SOS**: Snapshots, diffs, GCStats, and the root commands.
