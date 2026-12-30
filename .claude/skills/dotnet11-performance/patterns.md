# Patterns — Performance Improvements in .NET 11

## Multi-targeted runtime A/B (ch01)
**When to use**: deciding whether a runtime upgrade makes existing code faster, or whether a manual workaround can go.
**How**: `<TargetFrameworks>net11.0;net10.0</TargetFrameworks>` + `dotnet run -c Release -f net10.0 --filter "*" --runtimes net10.0 net11.0`.
**Trade-offs**: numbers depend on hardware, OS and load.

## Same-runtime approach A/B (ch01)
**When to use**: choosing between two source shapes or compiler switches.
**How**: `dotnet run -c Release -f net11.0 --filter "*"` with `[Benchmark(Baseline = true)]`.
**Trade-offs**: says nothing about cross-version gains.

## Seal for exact-type devirtualization (ch02)
**When to use**: leaf classes not designed for inheritance on hot paths.
**How**: mark them `sealed`; the JIT emits direct calls and can inline.
**Trade-offs**: closes off extension; without it you depend on PGO guards.

## Keep temporaries non-escaping (ch02)
**When to use**: boxes, enumerators, comparer arguments, interface receivers created per call.
**How**: use locally; never return or store them; .NET 11 stack-allocates or removes them.
**Trade-offs**: a returned/stored box still costs a heap allocation.

## Opt in and measure (ch03)
**When to use**: .NET 11 services with deep async helper chains or exceptions crossing many async frames.
**How**: add `<Features>$(Features);runtime-async=on</Features>`; benchmark classic vs runtime with the escape-hatch attribute.
**Trade-offs**: target is parity with .NET 10; some cases still slower (depth 1 + yield + throw: 1.30x); expected on by default in .NET 12.

## Decompose freely (ch03)
**When to use**: tempted to flatten async helpers or drop an `await` to save Task allocations.
**How**: keep idiomatic helpers; under runtime async fused edges cost no Task.
**Trade-offs**: tasks stored, combined or with continuations attached are still allocated.

## Guard-then-index (ch04)
**When to use**: parsers, lookahead, tail reads.
**How**: one guard in a recognized shape — `(uint)i < (uint)s.Length`, `(uint)(i+k) < (uint)s.Length` or `s.Length >= N` — then index or `Slice` normally.
**Trade-offs**: none in .NET 11; on .NET 10 some follow-on checks remain.

## Safe sliced vector loop (ch04)
**When to use**: replacing `GetReference`/`LoadUnsafe`/`Unsafe.Add` walks.
**How**: `while (d.Length >= N) { acc += Vector128.Create(d); d = d.Slice(N); }`, then `foreach` the tail.
**Trade-offs**: matches or beats unsafe on .NET 11 (Enumerable.Sum #127429); may keep a check per iteration on .NET 10.

## Memory-safety audit (ch04)
**When to use**: pointer/`Unsafe` loops whose only purpose is avoiding bounds checks.
**How**: rewrite as safe C#, benchmark net10 vs net11 with DisassemblyDiagnoser, keep safe version if gap is gone.
**Trade-offs**: if still slower, keep unsafe and file a dotnet/runtime repro; interop still needs `unsafe`.

## Readable chains over manual range tricks (ch05)
**When to use**: tests for small contiguous value sets.
**How**: write `v == 0 || … || v == 4` or `x == 3 || x == 4 || x == 5`; .NET 11 emits `(uint)v < 5` / `(uint)(x-3) <= 2`, branchless.
**Trade-offs**: none in .NET 11; .NET 10 merged only part of the chain.

## Lean on merged facts (ch05)
**When to use**: `??=` lazy init, or polymorphic factories followed by `is`.
**How**: write the natural code; the null check or `is` test after the merge folds away.
**Trade-offs**: allocations and side effects stay; only checks go.

## Portable-first SIMD (ch06)
**When to use**: any vectorized algorithm.
**How**: write Vector128/256/512 + ConditionalSelect + new lane APIs (zip/unzip, concat, reverse, sequences); JIT picks broadcast/masked/blend/APX forms.
**Trade-offs**: drop to Avx512F/AdvSimd only when a specific instruction is required.

## SIMD-backed value type (ch06)
**When to use**: numeric structs laid out like a vector (two doubles, four floats).
**How**: `Unsafe.BitCast<TStruct, Vector128<T>>`, operate, bitcast back; .NET 11 keeps it in one register.
**Trade-offs**: those locals lose field-level promotion.

## Measuring GC-side wins (ch07)
**When to use**: evaluating handle/GC changes.
**How**: build state in `[GlobalSetup]`, force compacting gen2, benchmark forced gen0 `GC.Collect`.
**Trade-offs**: synthetic; confirm with production GC traces.

## Write the readable form (ch07)
**When to use**: struct assignments, short-circuit predicates, GVM calls in loops.
**How**: whole-struct `=`, natural `&&`/`||`, plain calls; JIT coalesces stores, builds one bit test, hoists lookups.
**Trade-offs**: verify with DisassemblyDiagnoser on hot paths.

## Timeout via WaitAsync (ch08)
**When to use**: "wait for X but not longer than T".
**How**: `await task.WaitAsync(timeout)` instead of `WhenAny(task, Task.Delay(timeout))`; CA2027 flags the old form.
**Trade-offs**: throws TimeoutException instead of returning a sentinel; adapt callers.

## MAUI CoreCLR migration (ch08)
**When to use**: moving a MAUI app to net11.0-android/ios/maccatalyst.
**How**: Release build, measure cold/warm startup and APK/IPA size vs .NET 10 on devices, test full flows, Hot Reload, reflection/codegen libraries.
**Trade-offs**: large Android apps have regressed; fallback `<UseMonoRuntime>true</UseMonoRuntime>` through .NET 11 servicing.

## Span-Kernel Over Element Loop (ch09)
**When to use**: applying Math/MathF/bit ops over arrays.
**How**: `TensorPrimitives.X(src, dest)`.
**Trade-offs**: package dependency; benchmark per-TFM separately.

## Intrinsic 128-bit Product (ch09)
**When to use**: hashing, fixed-point, modular math.
**How**: `Math.BigMul(a, b, out low)` → single mul/imul on x64 (65 B→12 B).
**Trade-offs**: x64-specific gain; verify with DisassemblyDiagnoser.

## Cached Offset With Expiry (ch10)
**When to use**: hot local-time calls.
**How**: .NET 11 DateTime.Now caches offset + next transition (76→34 ns).
**Trade-offs**: DateTime.UtcNow/TimeProvider still cheaper for stored timestamps.

## ASCII-First Casing (ch10)
**When to use**: casing identifiers/headers/keys.
**How**: ToUpperInvariant/ToLowerInvariant take managed ASCII path, avoid ICU init.
**Trade-offs**: non-ASCII still goes to ICU; allocation unchanged.

## Test Cheap, Locate Rarely (ch11)
**When to use**: vector scan loops with rare hits.
**How**: vector-wide any-match test first; compute lane index only on hit.
**Trade-offs**: slightly more code.

## Slice To Equal Length (ch11)
**When to use**: walking two spans together.
**How**: `a = a.Slice(0, b.Length)` up front so JIT proves equal lengths.
**Trade-offs**: must ensure b not longer first.

## Prefer Generated Regex (ch12)
**When to use**: any hot regex.
**How**: [GeneratedRegex] or Compiled; new prefix analyses only apply there.
**Trade-offs**: source-gen needs partial class; Compiled costs startup.

## Struct Comparer Sort (ch12)
**When to use**: custom ordering in hot paths.
**How**: `span.Sort(new MyReadonlyStructComparer())` → no box, inlined Compare (0.30x, 88 B→0).
**Trade-offs**: more code per comparer; large structs copy-expensive.

## Whole-Input Whitespace Scan (ch12)
**When to use**: validating no whitespace / long scans.
**How**: IndexOfAnyExceptWhiteSpace/ContainsAnyWhiteSpace (10x vs scalar on 256 chars).
**Trade-offs**: fixed setup cost loses when answer at index 0–1 (trim).

## Keep facts visible to fast paths (ch13)
**When to use**: calling UnionWith, SetEquals, SequenceEqual or ToFrozenDictionary.
**How**: pass a concrete T[], List<T>, HashSet<T> or ICollection<T> with the same comparer, not a projected IEnumerable.
**Trade-offs**: must keep comparers aligned.

## Built-in outer joins (ch13)
**When to use**: outer-join semantics in LINQ to Objects.
**How**: FullJoin (.NET 11) or LeftJoin/RightJoin (.NET 10+).
**Trade-offs**: FullJoin needs net11; hand-rolled GroupJoin+SelectMany+Concat+Any was 16x slower and allocated 2x more.

## Span-based compression primitives (ch14)
**When to use**: hot-path compression with owned/pooled buffers.
**How**: DeflateEncoder/ZLibEncoder/GZipEncoder (+ decoders) Compress/Decompress/Flush or one-shot TryCompress/TryDecompress, BrotliEncoder shape.
**Trade-offs**: .NET 11 only; you manage OperationStatus/partial buffers; keep *Stream types for stream-to-stream.

## Mixed sync/async on one file handle (ch14)
**When to use**: handle used mostly async with occasional sync reads.
**How**: open with FileOptions.Asynchronous; on .NET 11 sync RandomAccess.Read is allocation-free and skips IOCP.
**Trade-offs**: still overlapped under the hood, but 40% cheaper than .NET 10.

## Opt-in dual-stack racing (ch15)
**When to use**: clients on uncertain dual-stack networks where connect tail latency matters.
**How**: `Socket.ConnectAsync(SocketType.Stream, ProtocolType.Tcp, saea, ConnectAlgorithm.Parallel)` with a DnsEndPoint, wrapped in SocketsHttpHandler.ConnectCallback for HttpClient.
**Trade-offs**: may briefly open two connections; lacks RFC 8305's 50 ms resolution delay, 250 ms stagger and interleaving; useless on single-stack data-center paths.

## Commit a socket to one I/O model (ch15)
**When to use**: Unix sockets.
**How**: async connect followed by sync Send/Receive is now native blocking (19% faster); otherwise stay all-async.
**Trade-offs**: any later async I/O makes the socket non-blocking permanently.

## Bulk scan, act on the exception (ch16)
**When to use**: parsers/writers looking for rare special bytes or skipping runs of boring bytes.
**How**: static readonly SearchValues<byte> + IndexOfAny / IndexOfAnyExcept.
**Trade-offs**: tiny setup cost; big win on long runs, little on dense special chars.

## Lazy delegate for heavy rare paths (ch17)
**When to use**: API with a cheap common path and a heavy rare one (e.g. remote machine).
**How**: common path gets its own code; heavy one reached through a delegate set only on first use.
**Trade-offs**: indirection on the rare path; trimmer can drop the heavy code (ProcessSize AOT exe 1,599,488 to 1,326,080 bytes).

## Cache-line-padded counters (ch17)
**When to use**: counters written concurrently by different cores.
**How**: named fields spread across cache lines; group counters one operation updates together.
**Trade-offs**: padding memory; MemoryCache.Get 75.83 to 51.76 ns at 32 threads.

## Value-type cursor parsing (ch18)
**When to use**: hot or deeply nested ASN.1 parsing.
**How**: swap AsnReader for ValueAsnReader; same calls (ReadSequence, HasData, ThrowIfNotEmpty).
**Trade-offs**: ref struct restrictions; 79.81 to 31.05 ns, 240 B to 0.

## Move unsafe inward, then opt in (ch19)
**When to use**: migrating code with unsafe members.
**How**: `<LangVersion>preview</LangVersion>`; validate inputs, drop unsafe from signatures, wrap only the dereference in unsafe(...) with a // SAFETY: comment; then add updated-memory-safety-rules.
**Trade-offs**: errors with no region opt-out once flipped; keep unsafe on a signature only when callers must uphold a precondition.

## Safe rewrite of bounds-check-avoidance code (ch19)
**When to use**: pointer/Unsafe.Add/MemoryMarshal loops written only to skip bounds checks.
**How**: rewrite with spans, Slice, Vector.Create(span), foreach; benchmark with DisassemblyDiagnoser on .NET 11; file a dotnet/runtime repro if slower.
**Trade-offs**: rare residual gaps; runtime precedent Enumerable.Sum (#127429) got faster.

## Synchronous-completion fast path (ch20)
**When to use**: hot async APIs where data is often already available.
**How**: complete without suspending; builder returns a cached Task or Task.FromResult, or use ValueTask<T>.
**Trade-offs**: ValueTask must be consumed once (CA2012), larger return value.

## Library ConfigureAwait(false) (ch20)
**When to use**: library code not needing the caller's context.
**How**: `await x.ConfigureAwait(false)` skips SynchronizationContext/TaskScheduler lookup and wrapper continuation allocation.
**Trade-offs**: adds distinct awaiter fields; nothing else.

## Shrink the state machine (ch20)
**When to use**: hyper-optimizing allocation size of hot async methods.
**How**: fewer locals live across awaits, fewer distinct awaiter types, no partial expressions before an `await`.
**Trade-offs**: small gains; readability cost.
