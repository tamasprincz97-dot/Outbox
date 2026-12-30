# Chapter 6: Memory Allocation

## Core Idea
Allocation in .NET is cheap only on the fast path: a pointer bump inside a per-thread, pre-zeroed allocation context. When that context runs out, allocation becomes a slow state machine (free-list search, committing memory, triggering GCs, and finally OutOfMemoryException). So in hot paths the best allocation is the one you avoid, and many allocations are hidden in ordinary C# constructs.

## Frameworks Introduced
- **Rule 14 – Avoid Allocations on the Heap in Hot Paths**
  - When to use: performance-critical code that runs often, after measurement (Rule 5 – Measure GC Early) shows allocations matter.
  - How: every allocation adds memory traffic, may talk to the OS, and may trigger a GC. Remove explicit allocations with value types or pools. Learn the common hidden-allocation sources so you can spot them in review, and catch the rest with tools (dotnet-trace gc-verbose, PerfView, Clr Heap Allocation Analyzer in the IDE). Related scenarios: 6-2, 6-3.
- **Rule 15 – Avoid Excessive UOH Allocations**
  - When to use: code that frequently allocates objects of 85,000 bytes or more (LOH), or pinned arrays (POH).
  - How: UOH allocation has no allocation-context fast path, and its cost is dominated by zeroing (several MB can take tens of ms). Big objects are usually needed and too large for the stack, so pool them (ArrayPool, RecyclableMemoryStream, a custom pool).
- **Rule 16 – Allocate on the Stack When Appropriate**
  - When to use: small, method-local data in frequently executed, impactful code.
  - How: reach for structs instead of classes by habit, small arrays of structs instead of object collections, and `stackalloc` into `Span<T>` for small temporary buffers. Pass structs by `ref`/`in` instead of fearing copies. Don't over-engineer cold code.
- **Bump pointer (sequential) allocation**: fast path: if `alloc_ptr + size <= alloc_limit`, return `alloc_ptr` and advance it. Otherwise the context grows by an allocation quantum (default 8 kB, tuned between 1,024 and 8,096 B) of pre-zeroed memory. Contexts are thread-affine, so no lock is needed (the Java term is TLAB), and they can be placed inside free gaps.
- **Bucketed free-list allocation**: per-generation buckets of free gaps, doubling in size (one bucket behaves as first-fit, many approximate best-fit). Gaps are fake "free object" arrays, so the heap stays walkable. Gen2 uses a doubly linked list (.NET 6+); the others use singly linked lists with an "undo" slot so a planned promotion can be reverted if the GC chooses to sweep.
- **SOH slow path (`soh_try_fit`) / UOH path (`uoh_try_fit`)**: try a free-list gap, then committed space, then commit reserved memory, then trigger a GC (possibly several), then throw OOM (GC reason `AllocSmall`). UOH has no fast path and always runs this sequence across all LOH/POH segments.
- **Heap balancing (Server GC)**: one heap per logical CPU. On the slow path the GC moves a heavy-allocating thread to a less loaded heap (`SetThreadIdealProcessorEx`, Windows only). LOH is balanced since .NET 4.5.

## Key Concepts
- **Allocation context**: a per-thread region of zeroed memory between the allocation pointer and the allocation limit, where lock-free bump allocation happens. SOH commits memory in larger steps (16 pages, about 64 kB).
- **Fast / slow path**: the fast path is a few instructions (`JIT_TrialAllocSFastMP_InlineGetThread`). The slow path is `JIT_New`, a state machine that may GC. Objects with finalizers or large sizes always use `JIT_New`.
- **Free object**: a dummy array that marks a gap. Gaps under 2× the minimum object size are not put on the free-list, and leftovers under 48 B (64-bit) become unusable fragmentation.
- **UOH (User Old Heap)**: the shared LOH+POH code path. LOH objects are aligned and POH objects are not. Pinned arrays always go to POH, even when large.
- **POH API**: `GC.AllocateArray<T>(len, pinned: true)` / `GC.AllocateUninitializedArray<T>(..., pinned: true)` (.NET 5+). The no-references element restriction was lifted in .NET 8.
- **Hidden allocation**: a heap allocation produced by compiler or library machinery (boxing, closures, delegates, iterators, params arrays, async state machines) rather than an explicit `new`.
- **`stackalloc` / `localloc`**: allocates an unmanaged-type buffer in the stack frame. It is freed when the method returns, implicitly pinned, and its contents are undefined. With `Span<T>` it needs no unsafe code.
- **Midlife crisis**: objects that live just long enough to reach gen1/gen2 and then die, which is the worst case for a generational GC. Pooling fixes it.

## Mental Models
- Think of allocation cost as bimodal: usually a pointer bump, occasionally an unpredictable trip through free-lists, OS commits and GCs. "Allocations are cheap" is true only on average.
- Think of an OutOfMemoryException as "the address space or the commit limit is exhausted", not "the GC forgot to run". A full compacting GC has already been tried before it is thrown.
- Use structs, ValueTuple, `stackalloc` and pools when data is local, short-lived and on a hot path. Use classes freely everywhere else.
- Think of every lambda, `foreach` over an interface, `params` call, `async` method and LINQ operator as a possible `new` until a decompiler (dnSpy) or a profiler proves otherwise.

## Anti-patterns
- **Calling GC.Collect after an OOM**: the runtime already ran GCs, including a full compacting one. The exception is an LOH OOM, where an explicit LOH compaction can help.
- **Unbounded `stackalloc` (e.g. `stackalloc T[list.Count]`)**: StackOverflowException cannot be caught and kills the process. Keep buffers around 1 kB or less. `RuntimeHelpers.TryEnsureSufficientExecutionStack` only guarantees 64 kB (32-bit) / 128 kB (64-bit) for an "average function".
- **Pooling objects that die in gen0 anyway**: the generational hypothesis already handles them cheaply, and a naive thread-safe pool can cost more than the allocations it saves.
- **Making ValueTask the default return type**: it holds two fields, makes async state machines larger, and `AsTask()` for WhenAll/WhenAny allocates. Use it only for methods that usually complete synchronously.
- **Trusting single-threaded ArrayPool benchmarks**: under heavy concurrency the pool is exhausted and you pay for the lookup plus the allocation.
- **Growing MemoryStream for large payloads**: the buffer doubles, gets copied, lands on the LOH, and fragments the heap.
- **Leaving `procdump -i` installed machine-wide**: every crashing process will write a full dump until you uninstall with `-u`.

## Code Examples
```csharp
// Safer stackalloc: stack for small inputs, heap fallback otherwise
Span<DataStruct> data = list.Count < 100
    ? stackalloc DataStruct[list.Count]
    : new DataStruct[list.Count];
```
- **What it demonstrates**: Rule 16 with a guard. Zero allocations for typical inputs (Table 6-4 below), with no stack-overflow risk for large ones.

```csharp
var pool = ArrayPool<int>.Shared;
int[] buffer = pool.Rent(minLength);   // may be LONGER than requested (power-of-2 bucket)
try { Consume(buffer); }
finally { pool.Return(buffer); }
```
- **What it demonstrates**: the Rent/Return discipline. Use the full length you actually receive (e.g. copy in 1024-byte chunks if you got 1024 instead of 512).

```csharp
var h = new DefaultInterpolatedStringHandler(0, 4,
            CultureInfo.InvariantCulture, stackalloc char[16]);
h.AppendFormatted<int>(i1, "D4"); h.AppendFormatted<int>(i2, "D4");
h.AppendFormatted<int>(i3, "D4"); h.AppendFormatted<int>(i4, "D4");
return h.ToStringAndClear();   // only the final string is allocated
// Or, when the exact length is known:
// string.Create(16, (i1,i2,i3,i4), (span, s) => { s.i1.TryFormat(span[..4], out _, "D4"); ... });
```
- **What it demonstrates**: what `$"..."` compiles to (.NET 6+), plus a stack buffer and generic `AppendFormatted` that avoids boxing.

## Reference Tables
**Allocation-avoidance catalogue**

| Source | Hidden? | Fix |
|---|---|---|
| Small class for method-local data | no | struct / record struct; pass by `ref`/`in`; arrays of structs (≈ half the allocations in the book's benchmark) |
| `Tuple<>` / anonymous types | no | `ValueTuple` `(a, b)` (88 B → 0 B, ~4× faster) |
| Temp arrays | no | `stackalloc` into `Span<T>` (small); `ArrayPool<T>.Shared` (large/frequent) |
| `MemoryStream` churn | no | `RecyclableMemoryStreamManager.GetStream()`; System.IO.Pipelines |
| Costly-to-init or midlife objects | no | `Microsoft.Extensions.ObjectPool` (`IResettable.TryReset`, `IPooledObjectPolicy<T>`); Roslyn-style CAS pool |
| `async Task<T>` that often completes synchronously | yes (Task from `SetResult`) | `ValueTask<T>`; pooled `IValueTaskSource<T>` for the async path |
| Delegates (method group or lambda) | yes | hoist/cache outside loops; non-capturing lambdas are cached statically (method groups too since .NET 8) |
| Boxing: `object` params (`string.Format`), struct passed as interface | yes | generic method `Helper<T>(T x) where T : IFoo`; interpolation handlers |
| `foreach` over `IEnumerable<T>` that is really a `List<T>` | yes (boxed struct enumerator) | accept the concrete `List<T>` on hot paths |
| Struct `GetHashCode`/`ToString` not overridden, `GetType()`, delegate to a struct method | yes | override; avoid |
| Closures (captured locals → `<>c__DisplayClass`) | yes | capture fewer variables; a local function that doesn't escape as a delegate gets a struct closure |
| `yield return` | yes (iterator object) | acceptable; cheaper than a LINQ chain |
| `params object[]` | yes (array + boxing) | 1–2 argument or generic overloads; zero args uses `Array.Empty` |
| `s += x` in loops | yes | `StringBuilder` (21.22 KB → 3.13 KB); `+` for 2–3 parts (`string.Concat`) |
| `List<T>`/`Queue<T>`/`Stack<T>` growth | yes | pass a capacity to the constructor |
| LINQ: delegates, closures, iterators (`WhereArrayIterator` ~48 B, `WhereSelectArrayIterator` ~56 B), `let` → anonymous type | yes | plain loops; roslyn-linq-rewrite, LinqOptimizer |
| UTF-8 work through UTF-16 strings | yes | `"..."u8`, `Utf8.TryWrite`, `IUtf8SpanFormattable`, `Utf8.FromUtf16/ToUtf16` (check `OperationStatus.DestinationTooSmall`) |

**String formatting, 4 ints (.NET 8, Table 6-8)**: concat 295 ns/368 B · StringBuilder 211/256 · string.Format 205/208 · `$""` 132/56 · handler with stackalloc 102/56 · `String.Create` 80/56.

**Task.FromResult caching**: `Task<bool>` both values; `Task<int>` −1..9; many numeric types 0; null. Everything else allocates.

**Free-list buckets (Table 6-1)**: Gen0/1: 1 bucket (Int.Max). Gen2: first 256 B (64-bit) / 128 B (32-bit), 12 buckets. LOH: first 64 kB, 7 buckets. POH: first 256 B, 19 buckets.

**Limits and knobs**
| Item | Value |
|---|---|
| Max object size | 2 GB; `<gcAllowVeryLargeObjects enabled="true"/>` lifts it for arrays only; max index stays 0x7FFFFFC7 (bytes) / 0x7FEFFFFF |
| ArrayPool shared | 27 buckets starting at 16 elements, doubling; trimmed on gen2 GCs (.NET 5+) |
| ArrayPool tuning | `DOTNET_SYSTEM_BUFFERS_SHAREDARRAYPOOL_MAXPARTITIONCOUNT`, `..._MAXARRAYSPERPARTITION`; `ArrayPool<T>.Create(maxLen, maxPerBucket)` |
| ArrayPool ETW | `*System.Buffers.ArrayPoolEventSource[:::@StacksEnabled=true]`; watch `BufferAllocated` with `OverMaximumSize` / `PoolExhausted` |
| RecyclableMemoryStream | blockSize 128 kB, largeBufferMultiple 1 MB, maximumBufferSize 128 MB; ETW `Microsoft-IO-RecyclableMemoryStream` (enable by GUID B80CD4E4-890E-468D-9CBA-90EB7C82DFC7); `MemoryStreamOverCapacity` |
| Per-thread allocation counter | `GC.GetAllocatedBytesForCurrentThread()` |

**OOM causes and remedies**: virtual address space exhausted (fragmentation; 32-bit has only 2–3 GB) or commit exhausted (RAM + page file, system-wide). Free RAM can still be visible. After fixing leaks: allocate less, pool, use VM hoarding, recompile to 64-bit.

## Worked Example
**Scenario 6-2 – Investigating Allocations.** WordStatsApp parses Gutenberg books into a trie. dotnet-counters shows an allocation rate of about 200 MB/s, which tells you nothing without detail.
1. Capture from startup: `dotnet-trace collect --profile gc-verbose --show-child-io -- .\WordStatsApp.exe --pages 5` (sampled allocations, cross-platform).
2. In PerfView open **GC Heap Alloc Ignore Free (Coarse Sampling) Stacks**. Sort **By Name** on Exc descending, then *Goto Item in Callers* on a top type (e.g. `System.CharEnumerator`).
3. For one method: set GroupPats to [No grouping], Find `TryNormalize`, then *Goto Item in Callees*.
4. Finding: `TryNormalize` allocated over 200 MB of `Char[]`, plus more from `ToLowerInvariant().Trim(...)` (new strings) and `result.Any(c => !char.IsLetter(c))` (delegate plus boxed enumerator). Other suspects: the `<EnumerateChildren>d__19` iterator and a dictionary `Enumerator`.
5. Conclusion: rewrite these with spans and loops. The .nettrace also opens in Visual Studio (Allocations tab); dotMemory with "Full" collection is an alternative.

Other scenarios:
- **6-1 Out of Memory**: run `procdump -ma -i <dumpFolder>` machine-wide, open the dump in WinDbg, run `!analyze -v` (STACK_TEXT, FAULTING_SOURCE_CODE). `!analyzeoom` works on .NET Framework only. The faulting thread may not be the culprit, so check the largest and most numerous objects.
- **6-3 Azure Functions**: billing rounds memory up to 128 MB and time up to a 100 ms minimum (≥0.0125 GB-s per call). Track Function Execution Units (MB-ms) and profile locally as in 6-2.

## Key Takeaways
1. Any allocation can unpredictably hit the slow path or a GC, and finalizable objects always take the slow helper. Measure, then remove allocations from hot paths only (200 vs 800 bytes once a minute doesn't matter).
2. Treat LOH/POH allocations as expensive (always slow path plus zeroing). Pool large buffers.
3. Default to struct, ValueTuple, guarded `stackalloc` (≤1 kB) and ArrayPool for local temporary data (e.g. 3272 B → 0 B, 4× faster).
4. Learn the hidden-allocation list above and confirm with dnSpy or a profiler.
5. An OOM means address space or commit is exhausted. Fix leaks and allocation volume, and don't add GC.Collect calls.

## Connects To
- **Ch 1 / Ch 2**: the abstract Allocator (sequential vs free-list); virtual vs committed memory and 32-bit limits behind OOM.
- **Ch 3 / Ch 4**: allocation-measuring tools; value types, boxing, string immutability.
- **Ch 5**: segments/regions, ephemeral segment, LOH 85,000 B threshold, VM hoarding.
- **Ch 7**: allocation budgets; the slow path is the main GC trigger (`AllocSmall`/`AllocLarge`).
- **Ch 9 / Ch 11**: Plan phase uses free-lists and "undo" for promotion; concurrent sweep motivates the gen2 doubly linked list; Server GC heaps.
- **Ch 12**: finalizers (Rule 25 – Avoid Finalizers), `Gen2GcCallback` used by ArrayPool trimming.
- **Ch 14 / Ch 15**: `Span<T>`, ref locals, System.IO.Pipelines; NonGC heap APIs.
- **PerfView / dotnet-trace / dotMemory / dnSpy**: allocation sampling and decompiling compiler-generated allocations.
