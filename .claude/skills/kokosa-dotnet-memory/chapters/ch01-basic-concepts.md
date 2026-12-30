# Chapter 1: Basic Concepts

## Core Idea
Automatic memory management is a simulation of a computer with infinite memory: the Mutator only ever asks for more, and a Collector must guess which objects are dead. Because it can only approximate liveness with *reachability* from roots, even a fully automatic GC leaves room for leaks, overhead, and nondeterminism, so you must still understand it.

## Frameworks Introduced
- **Rule 1 – Educate Yourself**: Keep expanding your knowledge of how your platform and the hardware under it actually work, the way a racing driver needs "Mechanical Sympathy" (Jackie Stewart, brought into IT by Martin Thompson).
  - When to use: Always. This is the book's most general rule and reaches well beyond memory management.
  - How: Make a deliberate effort to leave your comfort zone, because daily tasks alone will not do it. Read books on computer and runtime internals, take online training, attend conferences and user groups, write your own diagnostic tools, and blog or teach (teaching is the best way to learn). See the Software Craftsmanship manifesto.
- **Mutator / Allocator / Collector triad**: The academic decomposition of any memory-managed runtime.
  - When to use: When you reason about GC designs, read GC papers, or discuss "overhead on the Mutator."
  - How: The Mutator (usually a thread) exposes `New(amount)`, `Write(address, value)` and `Read(address)`. The Allocator exposes `Allocate(amount)` and `Deallocate(address)`, and `Deallocate` is *not* exposed to the Mutator under automatic management. The Collector reclaims memory. Each of the three Mutator operations is an injection point where a GC can add a **read barrier** or **write barrier**.
- **Reference Counting**: Each object keeps a counter that `Write` increments on the new referent and decrements on the old one. At zero, the object is deallocated.
  - When to use: When you need deterministic, immediate reclamation without runtime support (C++ `shared_ptr`, Rust smart pointers, Swift ARC).
  - How: Wrap assignment so it adjusts counters, synchronizing when multithreaded. Prevent or break cycles at the language level. Variants such as Deferred and Coalesced Reference Counting cut overhead but give up immediacy.
- **Tracking (Tracing) Garbage Collector – Mark + Collect**: Finds true reachability by traversing the whole object graph from the roots, then reclaims whatever was not marked.
  - When to use: This is what "GC" means in .NET and the JVM. In .NET it extends to Mark-Plan-Sweep-Compact.
  - How: (1) Mark: start from the roots and traverse depth-first or breadth-first, marking visited objects so cycles are visited only once. Do this either with Mutators stopped (stop-the-world) or concurrently, as in .NET, CMS and G1. (2) Collect: either **Sweep** (record dead space as free, usually in a free-list) or **Compact** (move objects to remove gaps).
- **Conservative vs Precise collection**: A Conservative GC treats any word that looks like a valid heap address as a pointer. A Precise GC gets exact object layouts and stack roots from the compiler and runtime.
  - When to use: Conservative suits runtimes that do not yet have type information (early runtime stages, C/C++ via Boehm GC, Mono before 2.8). .NET is Precise (and ships a conservative mode, disabled by default).
  - How: A conservative GC cannot move objects, because it cannot update something it only *assumes* is a pointer. It needs Allocator help, such as segregating objects into equal-size segments. Mono 2.8's SGen is a hybrid: it scans the stack and registers conservatively and the heap precisely.
- **Free-list allocation: first-fit vs best-fit**: These are ways to find a free gap after a Sweep.
  - How: First-fit stops at the first gap that is large enough, which is faster but fragments more. Best-fit scans all entries for the tightest match. Free-lists must merge adjacent free blocks, and you can keep several lists bucketed by gap size.

## Key Concepts
- **Word**: The architecture's natural data size (32 or 64 bits). It sets register size, maximum address, and pointer size.
- **Stack / activation frame**: A per-thread LIFO region. Each call pushes a frame (arguments, return address, locals) by decrementing the stack pointer ("grows downward"), and returning frees the frame just by moving the stack pointer back.
- **Heap (free store)**: A pool that hands out contiguous blocks of any size at runtime. Those blocks must be referenced through pointers.
- **Fragmentation**: Total free space is enough for a request, but no single contiguous gap is.
- **Mutator**: The entity that runs application code and changes memory (allocates, writes references). In practice it is a thread, but it can also be a green process (Erlang) or a fiber.
- **Roots**: Where reachability starts: locals and arguments on the stack or in registers, statics and globals, and the Collector's internal structures.
- **Reachability vs liveness**: An object is reachable if a reference chain from a root leads to it. It is live if it *will* be used. Reachable-but-never-used objects are the source of most managed memory leaks.
- **Null (Zero) GC**: A collector that never frees anything. It is valid for very short-lived processes such as serverless functions (Ch 15 drafts one).
- **Stack machine vs register machine**: A register machine computes on registers (x86/x64, ARM). A stack machine computes on an evaluation stack. The CLR's IL and the JVM are virtual stack machines that the JIT maps onto register hardware.
- **Copying vs In-Place Compacting**: Copying moves every survivor to a fresh region, which needs double the memory and is used for small regions. In-place slides objects toward each other, which is what .NET does (Ch 9–10).

## Mental Models
- Think of the GC as a **simulation of infinite memory**. Since there is no `Deallocate` for you to call, your only lever is to stop keeping things reachable.
- Think of **manual memory management as a manual gearbox**: full control and potentially optimal, but it distracts from the trip (business logic) and every forgotten gear change is a bug.
- Use **"is it reachable from a root?"** instead of "is it still needed?" when you hunt a leak. A static event handler or a cache can keep a graph reachable forever.
- Think of **stack vs heap** as cheap scoped bump allocation vs a global, pointer-addressed pool that has to be managed.

## Anti-patterns
- **Assuming automatic means problem-free**: GCs cause trouble too. Even the very first LISP GC demo famously failed in public. Memory issues still top the list in large .NET applications, and memory use costs money directly on GB-second billing (Azure Functions).
- **Manual C/C++ memory pitfalls**: Wrong `sizeof` (buffer overflow), unsafe casts, skipped NULL checks, double free, forgotten free (leak), dangling pointers, and an exception that skips `delete`. Multithreading makes all of them worse (a check-then-use race on a pointer).
- **Relying on naive reference counting for cyclic graphs**: In a doubly linked list the counters never reach zero, so the memory leaks.
- **Comparing GCs in isolation** ("Java's GC vs .NET's"): A GC is tightly coupled to its runtime, allocation patterns and hardware, so measure throughput, latency and pause time of the whole system (Ch 3).
- **Expecting deterministic finalization from a tracing GC**: Reclamation happens an unpredictable amount of time after an object becomes unreachable.

## Code Examples
```text
// Register machine (2 registers) for s = x + (2*y) + z
Load A, y ; Multiply A, 2 ; Load B, x ; Add A, B ; Load B, z ; Add A, B ; Store s, A
// Stack machine (how IL works) – no registers, evaluation stack only
Push 2 ; Push y ; Multiply ; Push x ; Add ; Push z ; Add ; Pop s
```
- **What it demonstrates**: Why IL (Ch 4) is denser and hardware-independent. Opcodes take no operands, and the JIT is left to map the stack onto real registers.

```text
Mutator.Write(address, value) {          // reference counting barrier
   if (address != NULL) RC.DecreaseCounter(address);  // may Deallocate at 0
   *address = value;
   if (value != NULL) value.counter++;
}
```
- **What it demonstrates**: The cost reference counting adds to every assignment: extra memory writes, synchronization, and poor cache behavior. A tracing GC avoids this cost on the Mutator.

## Reference Tables

| Property | Stack | Heap |
|---|---|---|
| Lifetime | Function scope (push on entry, pop on exit) | Explicit (allocate/free) or until the GC reclaims it |
| Scope | Local to a thread | Global (anyone holding a pointer) |
| Access | Local variables, arguments | Through a pointer |
| Access time | Fast (hot, likely in CPU cache) | Slower (may even be paged to disk) |
| Allocation / free | Move the stack pointer (very fast) | Depends on the allocator strategy |
| Capacity | Limited (a few MB per thread) | Virtually unlimited (at most 4 GB on 32-bit) |
| Variable size / fragmentation | No / No | Yes / Likely |
| Main risk | Stack overflow (`StackOverflowException`) | Leaks, fragmentation |

| | Reference Counting | Tracking GC | Conservative GC |
|---|---|---|---|
| Pros | Deterministic, immediate reclaim, low memory pressure, no runtime support needed | Transparent, handles cycles, little Mutator overhead | Works without runtime type information |
| Cons | Mutator overhead, thread synchronization, cycles leak | Complex, nondeterministic, stop-the-world (non-concurrent), dead objects linger and raise memory use | Inaccurate (false pointers retain memory), cannot compact |

| Prefix | Decimal | Binary |
|---|---|---|
| k / Ki | 1000 | 1024 |
| M / Mi | 10^6 | 1024^2 |
| G / Gi | 10^9 | 1024^3 (RAM sold as "GB" is really GiB) |

## Worked Example
**Mark phase on a small graph (Figure 1-13).** Objects A–G. A is a root. A references B and D, D references E, and E references G. C and F are referenced by nothing reachable. Objects are white (unvisited), light gray (queued) or dark gray (marked).
1. All objects start white. A is queued as the first root.
2. Visit A: queue B and D, then mark A.
3. Visit B: it has no outgoing references, so mark it.
4. Visit D: queue E and mark D. Visit E: queue G and mark E. Visit G: mark it.
5. The queue is empty, and C and F are still white, so they are unreachable (dead).
6. Collect: a **Sweep** marks the C and F slots as free-list entries, leaving gaps that may fragment the heap. A **Compact** slides the survivors together to remove the gaps.
Conclusion: if threads ran during marking, the graph could change under the traversal. That is why non-concurrent GCs stop the world. Unreachable objects can never become reachable again, so a stale view is still safe for them.

## Key Takeaways
1. A managed leak means "still reachable." Find the root chain rather than looking for a missing free.
2. The GC's three hooks (allocate, write, read) are where its cost lands. .NET uses write barriers (Ch 5 and Ch 8), not reference counting, to keep Mutator overhead low.
3. Sweeping is cheap but fragments memory. Compacting removes fragmentation at the price of copying. .NET does both and chooses per GC (Ch 9).
4. The stack is far cheaper than the heap. Data that can stay in stack frames costs the GC nothing (structs, Ch 4 and Ch 14).
5. Precise GC (as in .NET) is what makes compaction possible. Anything that hides pointers from the GC (pinning, unmanaged memory) limits it.
6. Benchmark the whole runtime, never "the GC" alone.

## Connects To
- **Ch 2**: How the hardware actually implements the stack, the heap, RAM and caches.
- **Ch 3**: Throughput, latency and pause time, the measures used to compare GCs.
- **Ch 4**: IL as a stack machine, the stack vs heap placement of value and reference types, escape analysis, and sequential vs free-list allocators.
- **Ch 5**: Heap partitioning, generations and write barriers.
- **Ch 7–10**: .NET's Mark-Plan-Sweep-Compact in depth.
- **Ch 11**: Concurrent marking (Background GC).
- **Ch 15**: Building a Zero/Null GC for .NET.
- **Boehm–Demers–Weiser GC / Mono SGen**: Real conservative and hybrid collectors.
- **C++ RAII, `unique_ptr`/`shared_ptr`, Rust ownership, Swift ARC**: Reference-counting alternatives to tracing.
