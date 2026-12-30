# Chapter 4: .NET Fundamentals

## Core Idea
A .NET process is much more than the GC heap. It holds images, stacks, JIT code, loader heaps, native heaps and several managed heaps. Value types and reference types are defined by semantics (data held in place vs. a reference, copy vs. share, no identity vs. identity), not by "stack vs. heap". Where data actually lives is a JIT implementation detail, and you can exploit it for performance through structs, passing by reference, and avoiding boxing.

## Frameworks Introduced
- **Rule 6 – Measure Your Program**: You cannot say whether a program is "big" until you know which metric you mean.
  - When to use: Any "how much memory does it need?" question, and the first step of every memory investigation.
  - How: Look first at the **private working set** (physical RAM, the metric that matters most for containers). Then check **private bytes / commit size** (RAM plus page file; if it is much bigger than the working set, suspect paging). Then check **virtual bytes** (reserved plus committed; only a real concern for the 2 GB limit of 32-bit processes). Track trends over time, not single values. Related: Scenario 4-1.
- **Rule 7 – Do Not Assume There Is (No) Memory Leak**: Managed code still leaks, and high memory use is not proof of a leak either.
  - When to use: Before you declare a leak or rule one out.
  - How: (1) Wait long enough to see private committed bytes grow. Memory rises until GCs trigger. (2) Force a compacting gen2 GC with `GC.Collect()`. (3) Call `GC.WaitForPendingFinalizers()`. (4) Call `GC.Collect()` again to remove the finalized objects. (5) Check that committed bytes still grow, and repeat over time. Combine with Rule 5 (Measure GC Early) and Rule 6. Related: Scenarios 4-2, 4-3, 4-4.
- **Rule 8 – Consider Using Struct**: Add structs to your toolbox instead of reaching for classes by reflex.
  - When to use: For small, data-centric types on hot paths or in large collections, once measurement shows the area matters.
  - How: Learn pass-by-value vs. pass-by-reference semantics. Exploit the "leaky" details: stack or register allocation, JIT inlining, dense arrays. Pass large structs with `ref`/`in`/`out`, ref locals and ref returns to avoid copies. Remember that the stack is a precious, limited resource.
- **Rule 9 – Consider Using String Interning**: Deduplicate dynamically created strings only when duplicates are numerous and long-lived.
  - When to use: Many identical strings that stay in memory for minutes or hours, especially when they are compared often.
  - How: First measure how many duplicates exist (e.g., `dotnet-dstrings`). Check their lifespan and uniqueness. Do not intern bursts of temporary input strings. Interned strings live until the process ends (or the AppDomain unloads), so treat interning as a risky, deliberate decision. Related: Scenario 4-6.
- **Rule 10 – Avoid Boxing**: Boxing is a hidden heap allocation plus a copy, and it is usually implicit.
  - When to use: Allocation-heavy code, and wherever value types meet `object` or interfaces.
  - How: Learn the typical implicit-boxing sites. Use Rule 5 to see whether you allocate a lot. Spot boxing with the Clr Heap Allocation Analyzer (Visual Studio) or the Roslyn C# Heap Allocation Analyzer (ReSharper). Links to Rule 14 – Avoid Allocations.
- **Collectible AssemblyLoadContext (cooperative unloading)**: Since .NET Core 3.0 you can unload assemblies by loading them into a collectible `AssemblyLoadContext`. Unloading finishes only when (a) no thread has a method from those assemblies on its call stack, and (b) no strong references or handles to instances of their types remain (weak references are fine).
- **Escape Analysis ("object stack allocation")**: The JIT can stack-allocate a reference-type instance that provably does not escape the method. It is partial and off by default in .NET 8; enable it with `DOTNET_JitObjectStackAllocation=1`. It is blocked for arrays, strings, boxed structs, classes over 8 KB, types in a different ReadyToRun versioning bubble, and allocations inside loops. There is no interprocedural analysis, so passing the object to a non-inlined call usually blocks it.

## Key Concepts
- **MethodTable / TypeHandle**: The runtime's per-type structure. It holds GCInfo, flags, the base instance size, an EEClass pointer (cold data), method slots and static data. The TypeHandle is its address.
- **Object layout**: An object header (sync block index or hash code, at a negative offset) is followed by the MethodTable pointer and then the fields. A reference points at the MethodTable pointer. The minimum object size is 12 B on 32-bit and 24 B on 64-bit, because one pointer-sized field slot is always reserved.
- **Loader Heap**: The collective name for the High Frequency, Low Frequency, Stub and Virtual Call Stub heaps of each domain. They hold type metadata and primitive statics, and they are never freed until their AppDomain/ALC unloads.
- **NonGC Heap (formerly Frozen heap)**: Holds read-only, immortal objects such as string literals (< 64 KB), `System.Type` instances, and boxed reference-free static structs. The GC never scans or moves them.
- **String interning**: Literals are interned automatically (the `ldstr` guarantee). Dynamic strings are interned only through `string.Intern`. Interned strings are rooted by a `PinnedHeapHandleTable` in the POH, so they are immortal.
- **Boxing / unboxing**: Boxing allocates the boxed type on the heap and copies the value into it (IL `box`). Unboxing (`unbox` gives a managed pointer, `unbox.any` = `unbox` + `ldobj`) only copies and never allocates.
- **Data locality**: An array of structs is one contiguous block of data. An array of classes is a contiguous block of references to objects that may be scattered anywhere.

## Mental Models
- Think of **value vs. reference** as three axes: *lifetime* (a value lives as long as its container, while the lifetime of referenced data is undefined), *sharing* (values are copied, references are shared), and *identity* (values are equal when their bits are equal, references are equal when their locations are equal). Stack vs. heap is just the JIT's mapping of those semantics.
- Think of **value type storage by location**: locals, arguments and the local memory pool go on the stack or in registers. Instance fields live wherever the containing object lives. Statics live on the heap. Evaluation-stack temporaries go wherever the JIT likes, usually registers. Closures and boxing push values onto the heap.
- Use **"one runtime per process, not a VM"**: .NET reuses OS memory, threads and stacks. Each process has its own runtime and GC, so a GC in process A does not directly affect process B.

## Anti-patterns
- **Repeating "value types live on the stack"**: This is false for fields of heap objects, statics, captured locals and boxed values. It leads to wrong performance assumptions.
- **`+=` string building in loops**: Each `+=` compiles to `String.Concat` and allocates a temporary string. Use `StringBuilder` for complex or aggregated building. For a few pieces, use `string.Concat` (up to 3 args), `string.Format` or interpolation.
- **`new XmlSerializer(...)` with overloads other than `(Type)` / `(Type, String)`**: Each call generates a new dynamic assembly that is never unloaded, so memory grows without bound. Use those two constructors or cache the serializers.
- **Plugin code that subscribes to host events without unsubscribing**: The host object keeps plugin instances alive, so the collectible ALC never unloads.
- **Interning short-lived input strings**: Strings that would have been collected become immortal gen2 residents.
- **Allocating single 4 KB pages with `VirtualAlloc`**: Windows allocation granularity is 64 KB, so each call wastes 60 KB of address space as "Unusable".

## Code Examples
```csharp
// Listing 4-9 + 4-11: struct local passed by value...
public int Main(int data) {
    SomeStruct sd = new SomeStruct();   // 4 ints = 16 B
    sd.Value1 = data;
    return Helper(sd);                  // copy by value in IL (ldloc.0)
}
// ...RyuJIT x64 Release output:  mov eax, edx ; ret
// No struct, no copy, Helper inlined. Debug build: ~50 lines.
// Adding a 5th int field defeats the optimization -> pass by ref to be sure.
```
- **What it demonstrates**: IL semantics (copy) and machine reality (registers only) can differ completely for small structs. The class version calls `JIT_TrialAllocSFastMP_InlineGetThread` and allocates 32 B.

```csharp
string s1 = "Hello world!";               // literal: interned (NonGC heap since .NET 5)
string s3 = "Hello " + GetWorld();        // dynamic: NOT interned
ReferenceEquals(s1, s3);                  // False
string s4 = string.IsInterned(s3);        // returns interned instance or null
string s6 = string.Intern(message);       // registers 'message' forever
```
- **What it demonstrates**: Only literals are interned by default. `IsInterned` looks up without registering, while `Intern` registers the string and makes it immortal.

```
bp coreclr!EEShutDown                     // deferred bp; stop before exit
!name2ee CoreCLR.HelloWorld.dll!HelloWorld.Program.Main   // -> JITTED Code Address
!U 00007ffb47df0ab0                       // disassemble JITted method
```
- **What it demonstrates**: How to see the JIT's machine code for a method with WinDbg and SOS (Microsoft x64 convention: args in RCX, RDX, R8, R9 / XMM0–3, return value in RAX).

## Reference Tables

| VMMap region | .NET meaning |
|---|---|
| Images | Runtime, framework and system DLLs (mostly shared) |
| Stacks | One per thread; little is committed |
| Heap / Private Data | Runtime native data: card tables, mark list, interning map, JIT temporaries. **Execute/Read/Write** private regions hold JITted code and grow with heavy JITting |
| Managed Heap | GC heap, NonGC heap, domain loader heaps |
| Unusable | Address space lost to 64 KB allocation granularity |

| Static field kind | Where it lives | JIT access |
|---|---|---|
| Primitive | Statics blob in the High Frequency Heap | Single `mov` from an absolute address |
| Reference type | GC heap, rooted via an `Object[]` in the POH (PinnedHeapHandleTable), ends up in gen2 | Handle dereference, then field access |
| Struct with refs, or from a collectible assembly | Boxed on the GC heap | Like a reference type |
| Reference-free struct, non-collectible (.NET 7+) | Boxed in the NonGC Heap | Direct address |

The *field's* type decides the storage, not the containing type. Statics are per AppDomain (Framework) or per ALC (.NET).

| Benchmark (.NET 8) | Mean | Allocated |
|---|---|---|
| ConsumeStruct | 0.0327 ns | 0 B |
| ConsumeClass | 4.3562 ns | 32 B |
| StructArrayAccess (1M) | 491.2 µs | 0 B |
| ClassArrayAccess (1M) | 2247.6 µs | 0 B |

| Leak type (Scenarios 4-2..4-4) | Counter signal | Tool and option |
|---|---|---|
| Native heap (`malloc`/`new`) | Private WS grows, managed heap flat, ~16 MB Heap regions appear | PerfView *OS Heap Exe/Process*, then *Net OS Heap Alloc Stacks* (high overhead) |
| Virtual (`VirtualAlloc`) | Private and virtual bytes grow, WS flat, huge "Unusable" | PerfView *VirtAlloc*, then *Net Virtual Alloc Stacks* |
| Dynamic assemblies | `.NET CLR Loading\Bytes in Loader Heap`, `Current Classes Loaded`, `Current Assemblies` grow; dotnet-counters `Number of Assemblies Loaded`, `Number of Methods Jitted` | PerfView Additional Providers `Microsoft-Windows-DotNETRuntime:LoaderKeyword:Always:@StacksEnabled=true`, then `Loader/AssemblyLoad` events, then *Open Any Stacks* |

Process-size counters: `\Process(x)\Working Set - Private`, `\Process(x)\Private Bytes`, `\Process(x)\Virtual Bytes`, `\.NET CLR Memory(x)\# Total committed Bytes`. With dotnet-counters (`monitor -p <pid>`): managed size ≈ `Gen 1 Size` + `Gen 2 Size` + `LOH Size` + `POH Size`, alongside `Working Set (MB)` and `GC Committed Bytes (MB)` (all heaps including NGCH, free lists and fragmentation).

## Worked Example
**Scenario 4-6 – My Program's Memory Usage Is Too Big.** After hours of automated testing, the managed heap grows to gigabytes.
1. Counters and VMMap show the growth is in the managed heap.
2. Run `dotnet tool install -g dotnet-dstrings`, then `dotnet dstrings string-duplicates.dmp`. Gen2 holds 5,602 KB of strings: 98% of the size and 100% of the instances (780,927 of 1,561,916) are duplicates, with ~31,000 copies each of "go", "be", "see", "think"... By default it lists strings with >128 duplicates (`-c`) and ≥100 KB cumulative size (`-s`), showing the first 64 characters (`-l`).
3. PerfView with *.NET Alloc* (expensive; start the app after collection begins) or the cheaper *.NET SampAlloc*, then *GC Heap Net Mem*. Strings top the list, and their allocation stack is `System.IO.ReadLinesIterator.MoveNext()`, i.e., a `File.ReadLines` loop that stores every line in a dictionary and a list.
4. Fix: `var line2 = string.Intern(line);` and store only `line2`. Each per-line string becomes short-lived and the long-lived copies are deduplicated. Equality checks also hit the `ReferenceEquals` fast path. This only pays off because there are few unique values and they are kept a long time. Otherwise interning degrades performance.

Other scenarios:
- **4-1**: How big is my program? Pick working set, private bytes or virtual bytes (Task Manager, PerfMon, VMMap, `top`, dotnet-counters).
- **4-2**: Native leak. PerfView OS Heap stacks point to `new int[size]` that is never freed in an unmanaged library.
- **4-3**: Virtual growth. 37 GB is "Unusable" because of single-page `VirtualAlloc` calls.
- **4-4**: Managed leak invisible in GC counters. `XmlSerializer` keeps generating assemblies (75,000+ assemblies, 500,000+ JITted methods).
- **4-5**: Plugins never unload. In dotMemory, comparing snapshots and using Similar Retention reveals an `OnCommandExecuted` event subscription from plugin to host.

## Key Takeaways
1. Before calling something a leak, decide which memory is growing: working set, private bytes, virtual bytes, GC heap, loader heap or native heap. Each one points to a different tool.
2. A flat GC heap with a growing process means native, virtual or loader-heap growth. Use PerfView's OS Heap, VirtAlloc or Loader providers.
3. Structs avoid heap allocation, header overhead (24 B minimum per object on 64-bit) and pointer chasing. Small ones may vanish entirely into registers. Pass big ones by `ref`/`in`, and never let them box.
4. Interned strings and statics are rooted forever through POH handle tables. Anything they reference ends up in gen2.
5. Dynamic assemblies and types are only reclaimable through a collectible `AssemblyLoadContext`, and only once every reference to them is gone.
6. Escape Analysis is off by default and very limited in .NET 8. Do not count on the JIT to stack-allocate classes.

## Connects To
- **Ch 2**: Reserved vs. committed memory, 64 KB allocation granularity, working set definitions.
- **Ch 3**: The tools used here: VMMap, PerfView, WinDbg/SOS, dotnet-counters, dotnet-dstrings.
- **Ch 5**: SOH, LOH, POH and NGCH, and the PinnedHeapHandleTable.
- **Ch 6**: Allocation internals, hidden allocations, Rule 14 – Avoid Allocations.
- **Ch 12**: Finalization (Rule 7), event-handler leaks.
- **Ch 13/14**: Managed pointers, `ref`/`in`/`out`, `Span<T>`, inline arrays, struct layout.
- **ECMA-335 / Book of the Runtime**: The authoritative sources for CLI semantics and runtime internals.
