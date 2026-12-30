# Chapter 8: Memory-Bound Benchmarks

## Core Idea
Memory-bound performance is dominated by things your code never mentions: cache lines, cache levels, associativity, alignment, store buffers and the GC. Microbenchmarks run with a warm cache and a small working set, which is the opposite of real apps, so explore working-set sizes, access patterns, layouts and GC settings before generalizing.

## Frameworks Introduced
- **Three lenses**: CPU Cache, Memory Layout, Garbage Collector. Each has four case studies in the Source → Results → Explanation → Discussion format.
- **Cache line**: the atomic unit of caching and synchronization, typically **64 B** (8 longs). Hierarchy: registers > L1 > L2 > L3 > RAM > disk.
- **Critical stride** = cache size / associativity. Accesses at that stride collide in the same set.
- **True sharing vs false sharing**: two cores writing the same variable / different variables on the same line.
- **Store buffer / store forwarding**: the model behind 4K aliasing.
- **Performance loan**: allocation is cheap now; you "repay the loan" in GC later.
- **"Ultimate GC collect"**: `GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();` between measurements.
- **Advanced exploration of the performance space**: vary working-set size, access pattern, layout and GC config so conclusions generalize.

## Reference Tables

**CPU cache**

| Case | Result | Lesson |
|---|---|---|
| Access patterns | 512×512 `long[,]`: row-wise 334.8 µs, column-wise 692.0 µs (2.13×), same instructions | Test sequential, worst (new line every access), random and real patterns |
| Cache levels | i7-6700HQ, 64 B stride: about 18.7 ms (≤32 KB), 21.6 (≤256 KB), 36.5 (≤2 MB), 41 (4 MB), 67/85/92 ms (8/16/32 MB) | Each level is a plateau; sweep working-set sizes |
| Associativity | Max over the first column of `int[N,N]`: N=1023 2.03 µs, **N=1024 4.45 µs**, N=1025 2.01 µs | A 4 KB row stride = L1 critical stride; avoid pure power-of-two sizes |
| False sharing | 4 tasks incrementing `x[p]`: step 1 215.7 ms vs step 256 61.5 ms | Keep per-thread data > 64 B apart; the effect is layout-unstable |

**Critical strides**: L1 32 KB 8-way → 4 KB; L2 256 KB 4-way → 64 KB (8-way → 32 KB); L3 6 MB 12-way → 512 KB. Typical associativity is 4–24. Skylake moved L2 from 8-way to 4-way.

**Memory layout**

| Case | Result | Lesson |
|---|---|---|
| Struct alignment | 7-byte struct array: LegacyJIT-x86 7.33 vs 2.41 ns for 8 bytes (3×); Mono pads and is equal | Layout policy is runtime-specific; `[StructLayout]`/`[FieldOffset]` give control |
| Cache bank conflicts | `ptr[0]<ptr[16]` 20% slower on Ivy Bridge, equal on Skylake | Same address bits 2–5, different set → conflict (Sandy/Ivy Bridge only) |
| Cache line splits | A `ulong` straddling 64 B: 3.04 vs 1.63 µs (1.87×) | Watch manual offsets and unsafe code |
| 4K aliasing | `Array.Copy` 16 KB with src/dst 24 KB + offset 1..31 apart: about 1–2.1 µs vs about 0.3–0.5 µs | The store-forwarding check uses the low 12 bits, so a false match costs about 5 cycles per load. Intel fixes: align to 32 B, change offsets, use 16 B accesses. Counter: `LD_BLOCKS_PARTIAL.ADDRESS_ALIAS` |

**GC**

| Case | Result | Lesson |
|---|---|---|
| GC modes | `new byte[10 KB]`: Server 745 ns (Gen0 0.19/1k), Workstation 481 ns (Gen0 3.27/1k); `stackalloc` about 4.5 ns | Workstation = many small GCs (responsiveness); Server = few large ones (throughput) |
| Mono nursery | 1 MB 6.06 µs vs 4 MB 7.67 µs; raising it to 64 MB doubled Rider's startup speed | No setting is universally better; SGen ≠ CLR GC |
| LOH | `byte[84900]` 3.02 µs vs `byte[85000]` 4.51 µs, with Gen2 collections | ≥85,000 B goes to the LOH: not compacted by default, collected with Gen2. Mono threshold is 8000 B |
| Finalization | Empty class 2.2 ns vs with an empty finalizer 153 ns (68.6×) | Even empty finalizers cost; use the ultimate collect |

GC settings: `gcServer`, `gcConcurrent`, `GCCpuGroup`, `gcAllowVeryLargeObjects`, `GCHeapCount`, `GCgen0size`, `GCSegmentSize`, set via app.config (Framework) or runtimeconfig.json / `COMPlus_*` (Core). Mono uses `MONO_GC_PARAMS` and `mono --stats`. LOH compaction is available on demand via `GCSettings.LargeObjectHeapCompactionMode` (4.5.1+).

## Key Concepts
- **Cache miss**: data not in the cache, loaded from a slower level.
- **Associativity**: the number of lines (ways) a memory address can map to.
- **Cache line split**: one access spans two lines and needs two memory accesses.
- **4K aliasing**: a load falsely matched to a store 4 KB away.
- **LOH**: the large object heap, for objects ≥ 85 KB.
- **Nursery**: Mono SGen's young generation (2 generations: Minor/Nursery and Major).
- **Size classes**: allocators round up sizes (Mono: a 2729 B object gets a 4088 B slot).

## Worked Example
**Cache levels sweep.**
- Goal: does an algorithm that "wins" in a microbenchmark still win in the app?
- Benchmark: touch one long per 64 B line of a buffer, with the same number of operations for buffer sizes from 1 KB to 32 MB.
- Results: flat plateaus at L1 (≤32 KB), L2 (≤256 KB), L3 (≤6 MB), then RAM. Cache misses jump from about 1k to 6.2M and the time rises about 5×.
- Interpretation: a benchmark with a 16 KB input measures L1 performance. If production touches 100 MB, the ranking of two data structures can flip.
- Method: sweep sizes around each cache boundary and beyond L3, include non-power-of-two sizes, and use pre-allocated states totalling ≥ 10× the cache (ch05) for a cold-cache measurement.

## Key Takeaways
1. Sweep working sets at L1, L2, L3 and well beyond L3.
2. Include non-power-of-two sizes and strides.
3. Test sequential, worst-case, random and realistic access patterns.
4. Separate per-thread written data by more than 64 B.
5. Be careful with `[FieldOffset]`, unsafe code and bulk copies (splits, 4K aliasing, bank conflicts).
6. Don't exclude GC from allocation benchmarks; it's a real cost. Run enough iterations for a stable GC share, and report GC counts (MemoryDiagnoser).
7. Benchmark under the production GC configuration.
8. Findings don't transfer across runtimes (CLR vs SGen) or CPU generations.

## Connects To
- **ch07**: CPU-bound counterparts.
- **ch05**: cache-fair warmed-up test setup.
- **Related skill**: `kokosa-dotnet-memory` for GC internals in depth.
