# Chapter 2: Low-Level Memory Management

## Core Idea
Memory is not a flat array of bytes you can read from anywhere at the same cost. DRAM rows, 64-byte cache lines, cache coherency, pages, and TLBs all reward sequential, local, unshared access. The .NET GC was designed around these hardware and OS constraints, and your own code is subject to the same penalties, managed or not.

## Frameworks Introduced
- **Rule 2 – Random Access Should Be Avoided, Sequential Access Should Be Encouraged**
  - When to use: Mostly in low-level, performance-oriented code that processes large data sets.
  - How: Remember that the CPU loads 64-byte cache lines, so any access smaller than a line wastes the rest of it, and random patterns defeat hardware prefetching. "Random" here means any pattern the prefetcher cannot detect, not only true randomness. Pack data into arrays for contiguity, iterate in memory order (row-major for `int[,]`), and avoid pointer-chasing structures such as doubly linked lists in hot paths. Ch 13 builds on this with data-oriented design.
- **Rule 3 – Improve Spatial and Temporal Data Locality**
  - When to use: Low-level, performance-oriented code.
  - How: Keep data that is used together close in memory (spatial) and reuse it soon after loading (temporal). Keep data structures reasonably small, pre-allocate them, and reuse them. Accept non-intuitive layouts in the hottest code (Ch 13).
- **Rule 4 – Consider More Advanced Possibilities**
  - When to use: Extremely low-level code such as serializers, messaging buffers, or very fast event processors, and only after you have identified a hotspot.
  - How: Reach for OS- and CPU-specific mechanisms such as large pages, non-temporal stores, aligned SIMD, and page locking. Expect code that is painful to write and maintain, fragile across OS versions, and easy to make *slower* by mistake. Study OS internals first.
- **Reserve/commit two-step allocation**: This is how the CLR obtains GC heap memory.
  - How: On Windows, call `VirtualAlloc(MEM_RESERVE, PAGE_READWRITE)` once for a large contiguous range, then commit pages as objects need them (the OS zeroes them on first touch). Decommit with `VirtualFree(MEM_DECOMMIT)` when GC frees space. On Linux, mimic this with `mmap` using `PROT_NONE` (the "reserve"), then remap sub-ranges with normal access rights (the "commit"). Contiguity reduces fragmentation and TLB misses and helps the cache.
- **Write watch vs write barrier**: The GC must know which pages were modified.
  - How: On Windows, allocate with `MEM_WRITE_WATCH` and query `GetWriteWatch`. Linux has no equivalent, so .NET Core moved this tracking into the runtime's write barrier (Ch 5).
- **False-sharing avoidance**: Data written by different threads must sit on different cache lines.
  - How: Pad per-thread slots by 64 bytes, and keep them off the cache line that holds the array header (method table pointer and length), which every bounds check reads.

## Key Concepts
- **Stall**: CPU cycles wasted waiting on memory. CPUs run at 3+ GHz while the internal DRAM clock runs at only 200–400 MHz.
- **Cache line**: The 64-byte unit of transfer between RAM and the cache. You can never read or write less than one line.
- **Temporal / spatial locality**: Data used once is likely reused soon. Data next to used data is likely needed next. These are the two assumptions every cache bets on.
- **Cache coherency (MESI)**: The protocol (Modified, Exclusive, Shared, Invalid) that keeps per-core L1/L2 copies consistent. Writing a shared line invalidates it in every other core.
- **False sharing**: Threads modify logically independent data that happens to share a cache line, which causes constant cross-core invalidation.
- **Virtual memory / page / TLB**: Each process gets its own virtual address space, mapped in 4 kB pages through a four-level page directory. The TLB caches those translations, and a TLB miss forces a full page-directory walk.
- **Large pages**: Huge, non-pageable, physically contiguous pages that reduce TLB misses. Enable them for the GC with `DOTNET_GCLargePages` (formerly `COMPlus_GCLargePages`, available since .NET Core 3.0, see Ch 11).
- **Allocation granularity**: Windows reserves address-space regions at 64 kB start/size multiples (page size 4 kB). On Linux the granularity is the page size (4 kB).
- **NUMA / NUMA factor**: CPUs are grouped into nodes, each with local memory. Remote access costs extra hops. The .NET GC is NUMA-aware (`GCNumaAware`, on by default).
- **CPU groups**: On Windows, more than 64 logical processors are split into groups, and a process is confined to one group unless `GCCpuGroup` is enabled (together with `gcServer`).

## Mental Models
- Think of memory as **a hierarchy of increasingly distant warehouses** (registers, L1, L2, L3, RAM, disk). Every miss sends a truck to the next warehouse, and the truck always carries a full 64-byte crate.
- Think of **DRAM as a book you read row by row**. Changing the column is cheap (tCL). Changing the row is expensive (precharge tRP, then tRCD and tCL). Sequential access stays on the open row.
- Use **"which cache lines do my threads write?"** whenever you see poor scaling of parallel code on shared arrays or adjacent fields.
- Think of **"how much memory does my process use?"** as an ill-posed question. Name the set you mean (private bytes, working set, RSS, and so on) before you measure (Ch 3).

## Anti-patterns
- **Column-major traversal of `int[,]`**: Each access touches a new cache line and possibly a new DRAM row. It is roughly 4–8 times slower (Table 2-1).
- **Per-thread counters in adjacent array slots**: Causes false sharing, roughly 7 times slower (Table 2-3).
- **Scattering tiny metadata across memory**: You load a whole 64-byte line to read one byte. The GC's own design avoids this.
- **Treating non-temporal stores or prefetching as default "fast memory" tricks**: They need correct alignment, `sfence` for visibility to other cores, and careful timing. Prefetch too early and the data is evicted before use. Prefetch too late and it is useless.
- **Watching only the private working set for leaks**: Leaked memory may be paged out, so private bytes grow while the working set does not.
- **Running 32-bit processes for memory-hungry long-running servers**: They face 2/3/4 GB limits and virtual memory fragmentation (the classic 32-bit IIS ASP.NET restart problem).

## Code Examples
```csharp
int[,] tab = new int[n, m];          // n = m = 5000
for (int i = 0; i < n; ++i)
   for (int j = 0; j < m; ++j)
      tab[i, j] = 1;                 // by rows: sequential, 52 ms (PC)
// tab[j, i] = 1;                    // by columns: strided, 401 ms (PC)
```
- **What it demonstrates**: The same work at very different cost. Strided access uses one int per cache line and keeps switching DRAM rows (Rule 2).

```csharp
fixed (float* p = outputArray)
   for (; i <= len - Vector<float>.Count; i += Vector<float>.Count)
   {
      var v = new Vector<float>(inputArray, i) * vec2;
      v.StoreAlignedNonTemporal(p + i);   // JIT emits MOVNTxx, bypasses cache
   }
```
- **What it demonstrates**: Non-temporal stores through hardware intrinsics (.NET Core 3.0+). The target must be aligned: use `NativeMemory.AlignedAlloc` (.NET 6+), or start at the first aligned element of the array and process the remainder with ordinary stores. `LoadAlignedNonTemporal` and `LoadAlignedVector256`/`StoreAligned` are the related APIs.

```xml
<configuration><runtime>
   <GCCpuGroup enabled="true"/>
   <gcServer enabled="true"/>
</runtime></configuration>
```
- **What it demonstrates**: How to let Server GC create heaps and threads across all Windows CPU groups on machines with more than 64 logical processors.

## Reference Tables

**Latency (Haswell i7, 2.3 GHz, about 0.4 ns per cycle)**

| Level | Latency | Size (i7-4770K) |
|---|---|---|
| L1 cache | < 2.0 ns | 32 KiB data + 32 KiB instructions per core |
| L2 cache | 4.8 ns | 256 KiB per core |
| L3 cache | 14.4 ns | 8 MiB shared |
| Main memory | 71.4 ns | — |
| HDD | 150,000 ns | — |

The sequential-read benchmark (Listing 2-5, a 64-byte struct per element) shows access time per element jumping at roughly 256 KiB and 8 MiB, the L2 and L3 sizes.

**False sharing benchmark (Listing 2-6, 4 threads)**

| Version | PC | Laptop | Raspberry Pi 2 |
|---|---|---|---|
| #1 offset=1, gap=0 | 5.0 s | 6.7 s | 29.0 s |
| #2 offset=16, gap=0 | 2.4 s | 2.6 s | 13.8 s |
| #3 offset=16, gap=16 | 0.7 s | 0.8 s | 12.1 s |

**Row vs column traversal (5000×5000 ints)**: by rows 52 ms (PC), 127 ms (laptop), 918 ms (Raspberry Pi). By columns 401 ms, 413 ms, 2001 ms.

**Virtual address space (user/kernel)**

| Process | Windows 32-bit | Win 8 / Server 2012 (64-bit OS) | Win 8.1+ / 2012 R2+ | Linux |
|---|---|---|---|---|
| 32-bit | 2/2 GB | 2/2 GB | 2/2 GB | 3/1, 2/2 or 1/3 GB |
| 32-bit, large address aware (/3GB) | 3/1 GB | 4 GB / 8 TB | 4 GB / 128 TB | — |
| 64-bit | — | 8/8 TB | 128/128 TB | 128/128 TB (48-bit canonical) |

**Process memory sets: Windows vs Linux**

| Windows | Meaning | Linux (`top` column) |
|---|---|---|
| Virtual bytes | Reserved and committed address space | Virtual / vsz (VIRT) |
| Working set | Pages resident in RAM | RSS (RES) |
| Private working set | Private committed pages in RAM | Private resident (MM_ANONPAGES) |
| Shared working set | Shared resident pages | Shared resident (SHR, MM_FILEPAGES) |
| Private bytes | All private committed pages (in RAM or paged) | Private (DATA) |
| Paged bytes | Stored in the page file | swapped |

**OS memory APIs**: Windows `VirtualAlloc`/`VirtualFree`/`VirtualLock`/`VirtualUnlock` (used by the CLR for GC heaps) and `HeapAlloc`/`HeapFree` (used by the C/C++ runtime and the CLR's internal `new`). Heap types are NT, Low-Fragmentation, and Segment (UWP). Linux has `mmap` (the CLR uses anonymous private mappings) and `brk`/`sbrk`. `malloc` switches between them at `M_MMAP_THRESHOLD` (set through `mallopt`).

**DRAM timings (for example DDR3 9-9-9-24)**: tCL (CAS latency), tRCD (RAS-to-CAS delay), tRP (row precharge), tRAS (row active time). DDR4-2400 (PC4-19200) has a 300 MHz internal clock, quadrupled to a 1200 MHz I/O clock, double-pumped to 2400 MT/s. Multiplied by 8 bytes, that gives 19,200 MB/s. DDR5 has a burst length of 16.

**Default thread stack size on Windows**: 1 MB for 32-bit and 4 MB for 64-bit builds, taken from the EXE header. On Linux, stacks grow on demand and are not contiguous reservations.

## Worked Example
**False sharing (Listing 2-6).** Four threads each increment their own element of a static `int[] sharedData` 100 million times on a four-core machine.
1. **Version #1 (offset=1, gap=0)**: All four ints sit in one 64-byte line. Each increment invalidates the line in the other cores through MESI. It takes 5.0 s on the PC.
2. **Version #2 (offset=16, so each slot is 16 ints = 64 B apart)**: Each thread now writes its own line, and the time drops to 2.4 s. It is still slow because element 0 shares the first line with the array header (method table pointer and **length**). Every `sharedData[i]` bounds check reads the length, so core 1's writes keep invalidating a line that the other three cores read.
3. **Version #3 (offset=16, gap=16)**: Shift all slots one more cache line past the header. Now the header line is only ever read, so it stays Shared in every core, and each core writes only its private line. It takes 0.7 s, about 7 times faster than #1.
Conclusion: the managed runtime cannot hide cache coherency. Object headers (Ch 4 and Ch 13) take part in false sharing too, so pad by a full line and also skip the header line.

## Key Takeaways
1. Design hot loops for sequential, cache-line-friendly access. A 5–8 times difference is common even in C#.
2. Keep each thread's mutable data on its own 64-byte line, and remember that hidden object headers count.
3. The GC reserves big contiguous ranges and commits on demand. This is why "reserved" and "committed" memory differ, and why fragmentation matters most in 32-bit processes.
4. Decide which memory metric you are reading: private bytes (Windows) or private resident (Linux) for leak hunting, and working set or RSS for RAM pressure.
5. On large servers, check NUMA awareness and `GCCpuGroup` together with `gcServer` for machines with more than 64 logical processors. Consider `GCLargePages` for huge, randomly accessed heaps.
6. Use intrinsics, non-temporal stores, and prefetching only in measured hotspots (Rule 4).

## Connects To
- **Ch 1**: The stack, heap, and fragmentation concepts made physical here.
- **Ch 3**: Measuring private bytes, working set, and RSS with real tools.
- **Ch 4**: Object headers and method table pointers (why the array length line is shared), and changing the stack size.
- **Ch 5**: Write barriers and card tables (replacing write watch on Linux), and segments and regions built on reserve/commit.
- **Ch 6**: The CLR's own allocator inside committed pages.
- **Ch 10**: Decommit policy after sweep and compact.
- **Ch 11**: `GCLargePages`, `GCHeapAffinitize*`, and Server GC with NUMA and CPU groups.
- **Ch 13**: Data-oriented design, struct layout, and alignment.
- **Ch 15**: Custom CLR hosts using page locking.
- **Hardware intrinsics / `System.Numerics.Vector<T>`**: SIMD with aligned and non-temporal access.
- **Raymond Chen's "Why is address space allocation granularity 64K?"**: The historical reason for the 64 kB granularity.
