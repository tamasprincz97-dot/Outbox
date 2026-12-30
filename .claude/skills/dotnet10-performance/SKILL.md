---
name: dotnet10-performance
description: "Knowledge base from \"Performance Improvements in .NET 10\" by Stephen Toub. Use when tuning or reviewing code that runs on .NET 10, deciding which .NET 9-era hand-optimizations to delete, applying JIT findings (escape analysis/stack allocation, bounds checking, loop cloning, inlining, write barriers), or picking .NET 10 APIs (UnsafeAccessor, TensorPrimitives, FrozenDictionary, SearchValues, LeftJoin, JsonElement.Parse)."
---

<!-- argument-hint: [topic, optimization name, API, or chapter number] -->

# Performance Improvements in .NET 10
**Author**: Stephen Toub (Microsoft devblogs) | **Source**: ~57k-word post | **Chapters**: 14 | **Generated**: 2026-10-27

Source (scraped markdown): `dotnet11-perf\related\performance-improvements-in-net-10.md`. Companion skill: `dotnet11-performance` (what .NET 11 adds on top).

## How to Use This Skill

- **Without arguments** — use the core frameworks below
- **With a topic** — e.g. `escape analysis`, `loop cloning`, `FrozenDictionary`, `regex`; look it up in `topics.md` (or grep `chapters/`) and read that chapter
- **With chapter** — `ch03`; read `chapters/ch03-*.md`
- **Code review on .NET 10** — walk `cheatsheet.md` "Upgrade triage" and "Behavior changes" against the code

When a question is not covered below, read the relevant chapter file before answering. Numbers are micro-benchmarks from the post: directional, hardware-specific — compare ratios, re-measure locally.

---

## Core Frameworks & Mental Models

**Theme:** the JIT is the highest-leverage layer. .NET 10's biggest wins come from removing abstraction costs (allocations, interface dispatch, checks) that idiomatic code pays — so the idiomatic version is now usually the fast one.

### 1. Measure before and after (ch01)
- Multi-target `net10.0;net9.0`, BenchmarkDotNet `0.15.2`, Server GC; run `dotnet run -c Release -f net9.0 --filter "*" --runtimes net9.0 net10.0`.
- `[MemoryDiagnoser]` shows stack-allocation wins (`Allocated` = `-`); `[DisassemblyDiagnoser]` shows why. Asm tells: `CORINFO_HELP_RNGCHKFAIL` = bounds check survived; `CORINFO_HELP_NEWSFAST` = heap allocation.
- Before hand-optimizing anything, re-measure on .NET 10: the JIT may already do it.

### 2. Deabstraction — escape analysis arrives (ch02, ch09)
- **Object stack allocation**: non-escaping objects, delegates (88 B to 24 B; closure display class still allocates), small arrays and span-backed arrays go on the stack — only if every consumer inlines.
- **Array interface devirtualization**: `IList<T>`/`ReadOnlyCollection<T>` over `T[]` is cheap; plain `for` with the indexer now beats `foreach` there (624.6 ns vs 775.5 ns).
- **GDV in shared generics**: `EqualityComparer<T>.Default.Equals` in shared code 2.8 to 1.5 ns.
- **Enumerator stack allocation**: BCL collections enumerated as `IEnumerable<T>` usually allocate nothing (PGO + escape analysis, OSR profile inference). Custom enumerators: one compact `MoveNext`, single `(uint)index < (uint)array.Length`, no `MoveNextRare`, no goto-case.
- **API design rule**: if you own the API, add a `ReadOnlySpan<T>` overload; stack-allocated arrays are only a fallback when the callee inlines.

### 3. Bounds checking & cloning (ch03, ch04)
- Ranges now proven from bit math (`(x * K) >> 27`, De Bruijn), `Log2`, switch targets, `span.Length` comparisons; assertions merge order-independently. The BCL reverted its own `Unsafe` lookups (#118560).
- `switch (span.Length) { case N: ... }` removes every check for small fixed inputs.
- **Loop cloning**: the JIT emits `if (len ok) { check-free } else { original }` for array *and span* loops, write sequences and `try/finally` regions — do not hand-write that split. Code grows (114 B to 179 B); Mean drops.
- **Conditional escape analysis**: `IEnumerable<T>` sites fed arrays become 0 B on the GDV fast path (109.86 ns/32 B to 35.45 ns/0 B); needs dynamic PGO (not Native AOT, not megamorphic).

### 4. Inlining, folding, layout, barriers (ch05, ch06)
- `try/finally` helpers inline; non-throwing `try/catch` regions are deleted; inlining budget more than doubled; boosts for callees returning small arrays or boxing. Keep `catch` in callers.
- `static readonly`, `IntPtr.Size`, `Vector128<T>.Count`, `ProcessorCount` fold at tier 1 — gate config on them.
- Write barriers vanish for struct returns (stack-only return buffers) and `ref struct` locals; `sealed` element types skip the covariance check.
- Readable forms compile best: `c is ' ' or '\t'` → `bt`; `return a && b;` → branchless.
- ISA: AVX10.2, GFNI, VPCLMULQDQ, APX support; Arm SVE experimental — gate with `IsSupported`.

### 5. Runtime & threading (ch07)
- ThreadPool flushes the local queue before a pool thread blocks on a `Task` (sync-over-async starvation repro: 20,002 ms timeout to 4 ms) — a safety net, not a fix.
- `Volatile.ReadBarrier`/`WriteBarrier` half fences; `Channel<T>` waiters removed on cancel (working set ~46 MB instead of >1.5 GB); `Task.WhenAll` single-task/`IEnumerable` fast paths.
- Native AOT: static-constructor preinitialization, generic body folding, boxed-enum trimming shrink binaries — re-measure size.

### 6. Library picks that changed the answer (ch08–ch14)
| Need | Use on .NET 10 | Why |
|---|---|---|
| Private member access | `[UnsafeAccessor]` + `[UnsafeAccessorType]` | ~3.6x vs reflection, AOT-safe |
| Element-wise math | `TensorPrimitives` | 10–30x, now int/nint/Half |
| Enum/small-int map | `ToFrozenDictionary` | dense keys ~0.9 ns |
| Span lookup in string dict | `GetAlternateLookup` once, outside loops | GVM cost paid once |
| Outer join | `LeftJoin`/`RightJoin` | ~2x, ~45% less alloc |
| Random sample | `Shuffle().Take(n)` | reservoir sampling, -95% alloc |
| Owned JSON element | `JsonElement.Parse` | no pooled-array leak |
| Big JSON blobs | `WriteBase64StringSegment` | streamed, 2.5x |
| Regex queries | `IsMatch` / `Count` / `EnumerateMatches` | CA1874/CA1875 |
| Fixed-set search | `static readonly SearchValues<T>` | packed/Teddy SIMD |
| IP validation | `IPAddress.IsValid` | no allocation |
| Timing | `Stopwatch.StartNew()` | stack-allocated; delete `ValueStopwatch` |
| Pinning | `PinnedGCHandle<T>` | typed, 0.82x cost |

Watch for the **behavior change**: `BufferedStream.WriteByte` no longer flushes the inner stream (ch11).

---

## Chapter Index

| # | Title | Key Frameworks |
|---|-------|----------------|
| [ch01](chapters/ch01-benchmarking-setup.md) | Benchmarking Setup (and the .NET 10 Theme) | Compounding micro-optimizations, Side-by-side runtime comparison, Single-runtime A/B, JIT as highest-leverage layer |
| [ch02](chapters/ch02-jit-deabstraction.md) | JIT: Deabstraction | Object stack allocation (escape analysis), Delegate escape analysis, Array stack allocation, Struct/span field escape analysis, Array interface devirtualization, GDV in shared generics |
| [ch03](chapters/ch03-bounds-checking.md) | JIT: Bounds Checking | Bounds check elimination, Range from bit math, Range from Log2, Assertion merging (order-independent), Assertions to numeric ranges, Assertions from switch targets |
| [ch04](chapters/ch04-cloning.md) | JIT: Loop Cloning | Cloning (fast/slow path), Write-sequence cloning, Span loop cloning, try/finally cloning, Conditional escape analysis, Return-type retyping |
| [ch05](chapters/ch05-inlining-constant-folding.md) | JIT: Inlining and Constant Folding | try/finally inlining, non-throwing try/catch removal, GVM-caller inlining, inlining boosts (small arrays, boxing), doubled inlining budget and locals limit, null-check constant folding |
| [ch06](chapters/ch06-code-layout-write-barriers-isa-misc.md) | JIT: Code Layout, GC Write Barriers, Instruction Sets, Miscellaneous | loop-aware RPO + 3-opt/4-opt block layout, stack-only return buffers (write-barrier elision), ref struct write-barrier elision, covariance-check elimination for sealed types, GCD strength reduction, bit-test recognition |
| [ch07](chapters/ch07-native-aot-vm-threading.md) | Native AOT, VM and Threading | Native AOT preinitialization, Native AOT generic body folding / boxed-enum trimming, runtime helpers moved to C#, ThreadPool local-queue flush before blocking, Volatile.ReadBarrier/WriteBarrier half fences, linked-list Channel waiter queues |
| [ch08](chapters/ch08-reflection-primitives-numerics.md) | Reflection, Primitives and Numerics | [UnsafeAccessor] + [UnsafeAccessorType], UTF-8 parsing via IUtf8SpanParsable, GetItems bulk rejection sampling, operator-parameterized TensorPrimitives kernels, SIMD emulation (int/nint/Half), C# 14 compound operators on tensors |
| [ch09](chapters/ch09-collections-enumeration-linq.md) | Collections: Enumeration and LINQ | Enumerator stack allocation via PGO + escape analysis, merged MoveNext (no MoveNextRare), PGO inference for OSR, branch-minimal enumerators, iterator-specialized Contains, Shuffle reservoir/hypergeometric sampling, LeftJoin/RightJoin, UseSizeOptimizedLinq switch |
| [ch10](chapters/ch10-frozen-bitarray-other-collections.md) | Collections: Frozen Collections, BitArray, Other Collections | Dense integral/enum FrozenDictionary specialization, delegate-cached alternate lookup, CollectionsMarshal.AsBytes(BitArray), Dictionary constant-string lookup folding, index-returning OrderedDictionary APIs, public InlineArrayN<T> |
| [ch11](chapters/ch11-io-networking.md) | I/O and Networking | zlib-ng 2.2.5 + incremental ZipArchive update, BufferedStream.WriteByte no-flush fix, Uri O(N) path compression + no length limit, HttpClient header validation + download-helper buffering, HPACK lazy buffers + epoll socket completion, IPAddress.IsValid/UTF-8 parsing |
| [ch12](chapters/ch12-regex-searchvalues-memoryextensions.md) | Searching: Regex, SearchValues, MemoryExtensions | auto-atomicity (category disjointness, \w-subset boundaries, multi-node loops), dead-construct elimination (negative-lookaround captures, zero-width loops), alternation canonicalization (.\|\n to any-set, X\| to X?), lookahead-aware start-position search, SearchValues<string> packed/Teddy, comparer-accepting MemoryExtensions overloads |
| [ch13](chapters/ch13-json-diagnostics-crypto.md) | JSON, Diagnostics and Cryptography | JsonElement.Parse, segmented JSON writes (WriteBase64StringSegment/WriteStringValueSegment), JsonObject single-lookup + TryAdd / JsonArray.RemoveAll, stack-allocated Stopwatch via escape analysis, lock-free ActivitySource listeners + sparse EventSource IDs, OpenSSL 3 explicit digest fetch caching |
| [ch14](chapters/ch14-peanut-butter-whats-next.md) | Peanut Butter (many small wins) and What's Next | DATAS GC tuning + gen0 knobs, strongly typed GC handles, FCALL to QCALL elimination, cached Type.AssemblyQualifiedName |


Topic Index (term → chapter): [topics.md](topics.md)

## Supporting Files

- [cheatsheet.md](cheatsheet.md) — upgrade triage (what to delete), decision rules, opt-in switches, asm/benchmark tells
- [patterns.md](patterns.md) — techniques with when / how / trade-offs
- [glossary.md](glossary.md) — key terms with chapter refs
- [topics.md](topics.md) — alphabetical topic → chapter index

---

## Scope & Limits

Covers the source post(s) only, as scraped on 2026-10-27; benchmark numbers are the author's machines. PR refs and API spellings were not compiled or checked against GitHub — confirm on the target SDK before relying on exact names. Combine with `dotnet-performance`, `microbenchmarking` or `analyzing-dotnet-performance` for hands-on profiling.
