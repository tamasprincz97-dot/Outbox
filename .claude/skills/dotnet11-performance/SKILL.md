---
name: dotnet11-performance
description: "Knowledge base from \"Performance Improvements in .NET 11\" by Stephen Toub (plus linked docs: How async/await Really Works, C# 15 memory safety / unsafe evolution, MAUI on CoreCLR, RFC 8305). Use when evaluating or upgrading to .NET 11, deciding which hand-optimizations to delete, applying JIT deabstraction / bounds-check elimination / runtime async / SIMD findings, opting in to runtime-async or updated memory-safety rules, or benchmarking net10 vs net11."
---

<!-- argument-hint: [topic, optimization name, API, or chapter number] -->

# Performance Improvements in .NET 11
**Author**: Stephen Toub (Microsoft devblogs) + related docs | **Source**: ~52k-word post + 6 linked docs | **Chapters**: 20 | **Generated**: 2026-10-27

Sources (scraped markdown): `dotnet11-perf\` — main post `performance-improvements-in-net-11.md`, linked docs in `related\`. Companion skill: `dotnet10-performance` (the .NET 10 baseline).

## How to Use This Skill

- **Without arguments** — use the core frameworks below
- **With a topic** — e.g. `bounds checks`, `runtime async`, `SearchValues`, `SslStream`; look it up in `topics.md` (or grep `chapters/`) and read that chapter
- **With chapter** — `ch04`; read `chapters/ch04-*.md`
- **Upgrade review of a codebase** — walk `cheatsheet.md` "Upgrade triage" against the code, then confirm each candidate with the ch01 benchmark recipe

When a question is not covered below, read the relevant chapter file before answering. Numbers are micro-benchmarks from the post: directional, hardware-specific — compare ratios, re-measure locally.

---

## Core Frameworks & Mental Models

**Theme: "one louder".** .NET 11 is hundreds of compounding small wins: a bounds check removed, an allocation gone, a lock not taken, a fold to a constant. Most arrive for free on retarget; the practical job is (1) delete workarounds the JIT now makes redundant, (2) adopt a few new APIs/switches, (3) measure.

### 1. Measure before and after (ch01)
- Multi-target `net11.0;net10.0`, BenchmarkDotNet `0.16.0-preview.1`, run `dotnet run -c Release -f net10.0 --filter "*" --runtimes net10.0 net11.0`; first runtime is the ratio baseline.
- `[MemoryDiagnoser(false)]` proves allocations vanished (Alloc Ratio 0); `[DisassemblyDiagnoser]` proves *why* (devirtualized `call`, missing `CORINFO_HELP_RNGCHKFAIL`).
- Pin OOB `System.*` package versions per TFM, or you benchmark library versions, not runtimes.

### 2. Deabstraction — write the abstraction, let the JIT remove it (ch02, ch07)
- **Guarded devirtualization (GDV)**: dynamic PGO guards the hot type → direct, inlinable call. `sealed` gives the same without a guard.
- **Escape analysis / stack allocation**: objects that never escape (boxes, enumerators, delegates, comparers) live on the stack or in registers. Returned or stored = heap.
- **Conditional escape analysis (CEA)**: clones the GDV-guarded loop so `foreach` over `IEnumerable<T>` backed by an array allocates nothing (13.9 ns to 2.7 ns, 32 B to 0).
- New in .NET 11: `Nullable<T>` boxing expansion (`value is IFormattable` with `int?`: 24 B to 0), `ThrowIfNull` on struct `T` box-free at tier 0 and 1, GVM devirtualization + CSE/hoist, smaller delegates.

### 3. Bounds-check elimination — guard shape is the API (ch04, ch05)
- Recognized guards: `(uint)i < (uint)s.Length`, `(uint)(i + k) < (uint)s.Length`, `s.Length >= N`, `!=` constant tightening, switch targets, list patterns, OR-of-masked-bytes and LZCNT/TZCNT/POPCNT table indexes sized to the max.
- Constant-index runs (`a[0]..a[15]`, `a[^4]`) coalesce into one check; tail slices (`s.Slice(s.Length - N)`) prove via `x-(x+a) == -a`; `!=` loops clone with stride ±1.
- **Assertion propagation**: facts from completed ops (`new T[n]` ⇒ n ≥ 0, division ⇒ divisor ≠ 0), merge-aware null/type facts (`??=`), equality chains → one unsigned compare, if-conversion with implicit else.
- **Memory-safety audit**: the runtime replaced its own `Unsafe.Add`/`MemoryMarshal` loops with safe spans and got equal-or-faster code (e.g. `Enumerable.Sum`, dotnet/runtime#127429). Do the same: rewrite, check asm, keep `Unsafe` only where a check provably remains.

### 4. Runtime async — the JIT owns async lowering (ch03, ch20)
- Opt in per app: `<Features>$(Features);runtime-async=on</Features>`; no new syntax, no `LangVersion=preview`. The in-box framework already ships this way.
- **Await fusion**: directly awaited calls use the `AsyncCall` variant and skip intermediate `Task`s (2 layers: 21.2 ns/144 B to 6.2 ns/0 B). **Single-pass exceptions**: depth 30 throw 51.3 μs/84.2 KB to 10.7 μs/5.7 KB.
- Goal is parity with .NET 10; known regressions exist (depth 1 + yield + throw: 1.30x). Expected default in .NET 12. A/B with `[RuntimeAsyncMethodGeneration(false)]`.
- Unchanged: async void, async iterators, custom builders, tasks you store/combine/`ContinueWith`.
- Background mental model (ch20): classic async = compiler state machine + one `AsyncStateMachineBox` per suspending call; `ExecutionContext` flows always, `SynchronizationContext` skipped by `ConfigureAwait(false)`; each `AsyncLocal` write allocates.

### 5. SIMD — portable first (ch06)
- Write `Vector128/256/512` + `ConditionalSelect` + new lane APIs; the JIT picks AVX-512 embedded broadcast/masking, blends, APX. `Vector256/512.Sum` now reduce at full width; `Vector128.Dot` ~2x via multiply+permute.
- `Unsafe.BitCast<TStruct, Vector128<T>>` keeps vector-shaped structs in one register. Arm SVE scalable `Vector<T>` still experimental.

### 6. Memory safety — C# 15 preview (ch19)
- Pointer *plumbing* (declare, `&`, `fixed`, `sizeof`) no longer needs `unsafe`; *dereference* does. `unsafe(expr)` scopes one expression; `safe` marks sound boundaries on `extern`/explicit-layout.
- Opt in: `<LangVersion>preview</LangVersion>` + `<Features>$(Features);updated-memory-safety-rules</Features>` — violations are errors. Migrate by moving `unsafe` from signatures into bodies with `// SAFETY:` comments first.

### 7. Library picks that changed the answer (ch08–ch18)
| Need | Use on .NET 11 | Why |
|---|---|---|
| Timeout on a task | `t.WaitAsync(timeout)` | `WhenAny`+`Delay` leaks a timer; CA2027 |
| Hot regex | `[GeneratedRegex]` / `Compiled` | prefix extraction 40–90x |
| Custom sort | struct `TComparer` to `Span.Sort` | no box, 0.30x |
| Outer join | `Enumerable.FullJoin` | 16x vs hand-rolled |
| Fresh set from set | empty `HashSet` with same comparer + `UnionWith` | storage clone, 19x |
| Span compression | `DeflateEncoder`/`ZLibEncoder`/`GZipEncoder` | new span primitives |
| ASN.1 parsing | `ValueAsnReader` | 0 B, ~2.5x |
| Big-int/UTF-8 parse | `BigInteger`/`Complex` UTF-8 APIs | no transcoding |
| Dual-stack connect | `ConnectAlgorithm.Parallel` (opt-in socket overload) | Happy-Eyeballs-like; not HttpClient default |
| MAUI regression | `<UseMonoRuntime>true</UseMonoRuntime>` | Mono opt-back through servicing |

---

## Chapter Index

| # | Title | Key Frameworks |
|---|-------|----------------|
| [ch01](chapters/ch01-benchmarking-setup.md) | Benchmarking Setup (and the .NET 11 theme) | Cross-runtime comparison, Single-runtime comparison, Per-TFM package versioning, JIT-first improvement model |
| [ch02](chapters/ch02-jit-deabstraction.md) | JIT: Deabstraction | Guarded devirtualization (GDV), Escape analysis / stack allocation, Conditional Escape Analysis (CEA), Nullable boxing expansion, Generic virtual method devirtualization, Delegate layout shrink |
| [ch03](chapters/ch03-runtime-async.md) | JIT: Runtime Async | Runtime async (JIT-owned lowering), Dual MethodDescs / AsyncCall variant, Await fusion across call chains, Single-pass exception propagation, Async profiler event stream |
| [ch04](chapters/ch04-bounds-checks.md) | JIT: Bounds Checks | != constant range tightening, Same-block assertion accumulation, Range-check cloning + constant-index coalescing, Tail-slice identity x-(x+a)==-a, Loop cloning with != (stride ±1), Memory-safety audit (unsafe to safe rewrite) |
| [ch05](chapters/ch05-assertion-propagation-simplification.md) | JIT: Assertion Propagation and Simplification | Implicit facts from completed operations, Merge-aware null/type facts, Equality chain to unsigned range check, Jump threading + redundant-branch elimination, If-conversion (implicit else, bit-test normalization), Compile-time SequenceEqual folding |
| [ch06](chapters/ch06-vectorization-intrinsics.md) | JIT: Vectorization and Intrinsics | AVX-512 embedded broadcast/masking, Blend simplification, Full-width Vector256/512.Sum + wide constant propagation, Unpromoted SIMD/bitcast-struct locals, New intrinsic recognition (Enum.Equals, Log2, PopCount/TZC), Arm64 mask-consumer recognition |
| [ch07](chapters/ch07-regalloc-gc-frozen-data-jit-throughput.md) | JIT: Register Allocation, Write Barriers & GC, Runtime Knowledge & Frozen Data, JIT Throughput | Packed-register field extraction, Expanded array-store helper (covariance + write barrier), Struct-copy heap-destination analysis + store coalescing, Dependent-handle aging, Precise runtime-helper side effects (GVM CSE/hoist), Repeated tail merging + dead-code sweeps |
| [ch08](chapters/ch08-startup-deployment-threading.md) | Startup, Deployment and Threading | Host TPA/deps.json cost reduction, R2R-compilable default comparers, Source-generated EventSource metadata, .NET MAUI on CoreCLR, Monitor condition variable on lock, CA2027 Task.Delay timeout analyzer |
| [ch09](chapters/ch09-numerics.md) | Numerics | Native-width BigInteger limbs (uint→nuint), Number.BigInteger limb widening for float parse/format, UTF-8 BigInteger/Complex parse-format, X86Base.X64.BigMul intrinsic, Vectorized TensorPrimitives kernels, Half comparison rework |
| [ch10](chapters/ch10-globalization.md) | Globalization | TimeZoneInfo per-year transition cache, DateTime.Now cached offset with next-recompute instant, Managed ASCII-first invariant casing, "O" fractional-digit direct tick parse, Invariant DateTime "G" fixed-format fast path, Hashtable→ConcurrentDictionary caches |
| [ch11](chapters/ch11-strings-spans.md) | Strings and Spans | Vector-wide UTF-16→UTF-8 counting (Arm64), Cheap-test-first then locate lane (UTF-8 decode), Vectorized Base64 InsertLineBreaks, Vectorized in-place Base64 decode, Normalize slice lengths for JIT (CommonPrefixLength), Roslyn span[start..]→Slice(start) lowering |
| [ch12](chapters/ch12-searching-comparing.md) | Strings and Spans: Searching and Comparing | Final regex cleanup pass, Improved regex prefix extraction (ignore-case/captures), Multi-literal prefix search via SearchValues<string>, Up-front exact-length reject, Compiled/source-gen parity (alternation switch, SequenceEqual backrefs), Non-boxing struct comparer in Span.Sort |
| [ch13](chapters/ch13-collections-linq.md) | Collections and LINQ | Compatible-hash-table clone (UnionWith), Comparer-aware SetEquals fast paths, Count flow through LINQ iterators, Inline stack buffer for small results (Array.FindAll), Deferred overflow check / vector reduction (Sum, Min, Max), Flat AsyncEnumerable concatenation |
| [ch14](chapters/ch14-io.md) | I/O | Overlapped pipes for redirected Process output, hEvent low-bit sync wait (RandomAccess.Read), Exact-size encode (TarWriter), Pooled central-directory buffer (ZipArchive), Public Deflate/ZLib/GZip Encoder/Decoder |
| [ch15](chapters/ch15-networking.md) | Networking | ConnectAlgorithm.Parallel (Happy-Eyeballs-like connect), Blocking-mode restore after ConnectAsync (Unix), Copy-on-write Winsock extension-function cache, Zero-copy custom OpenSSL BIO (SslStream Linux), SocketsHttpHandler header/multipart allocation cuts, SearchValues-based Uri parsing |
| [ch16](chapters/ch16-json.md) | JSON | Precomputed SearchValues for default escaping, Range-limited escape writer, Vectorized SkipWhiteSpace |
| [ch17](chapters/ch17-diagnostics.md) | Diagnostics | Vectorized W3C trace-context validation, Single-block argv/envp marshalling, posix_spawn on macOS, Trimmable remote-process support, Direct single-value observable callbacks, Cache-line-separated MemoryCache counters |
| [ch18](chapters/ch18-cryptography.md) | Cryptography (and What's Next) | ValueAsnReader, Vectorized ASN.1 string validation, One-shot stack SHA-1, AES key-wrap native cipher reuse, Linux CRL cache, Shared AIA downloads |
| [ch19](chapters/ch19-memory-safety-unsafe-evolution.md) | Memory Safety and Unsafe Evolution (C# 15 preview) | Pointer relaxations, Requires-unsafe members, safe keyword, unsafe(expression), Compat mode, Runtime unsafe-code audit |
| [ch20](chapters/ch20-how-async-await-really-works.md) | Background: How async/await Really Works | APM (Begin/End, CompletedSynchronously), EAP + SynchronizationContext, Task / TaskCompletionSource, ValueTask + IValueTaskSource, Compiler async state-machine transform, AsyncStateMachineBox single-allocation model |


Topic Index (term → chapter): [topics.md](topics.md)

## Supporting Files

- [cheatsheet.md](cheatsheet.md) — upgrade triage (what to delete), decision rules, opt-in switches, asm/benchmark tells
- [patterns.md](patterns.md) — techniques with when / how / trade-offs
- [glossary.md](glossary.md) — key terms with chapter refs
- [topics.md](topics.md) — alphabetical topic → chapter index

---

## Scope & Limits

Covers the source post(s) only, as scraped on 2026-10-27; benchmark numbers are the author's machines. PR refs and API spellings were not compiled or checked against GitHub — confirm on the target SDK before relying on exact names. Combine with `dotnet-performance`, `microbenchmarking` or `analyzing-dotnet-performance` for hands-on profiling.
