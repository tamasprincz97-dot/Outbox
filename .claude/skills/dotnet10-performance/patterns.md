# Patterns — Performance Improvements in .NET 10

## Upgrade-validation benchmark project (ch01)
**When to use**: checking whether .NET 10 sped up a hot path.
**How**: Exe csproj with `net10.0;net9.0`, BDN 0.15.2, Server GC; `dotnet run -c Release -f net9.0 --filter "*" --runtimes net9.0 net10.0`.
**Trade-offs**: micro-benchmarks are directional; only ratios within one run compare.

## Single-runtime A/B (ch01)
**When to use**: comparing two implementations.
**How**: `dotnet run -c Release -f net10.0 --filter "*"`.
**Trade-offs**: says nothing about version deltas.

## Inline-to-stack-allocate (ch02)
**When to use**: hot paths creating delegates/small arrays consumed by helpers.
**How**: keep helpers small/inlinable; .NET 10 stack-allocates non-escaping delegates, arrays, span-backed arrays.
**Trade-offs**: any NoInlining/opaque callee makes the object escape; closure object still allocates.

## Index array-backed IList<T> with for (ch02)
**When to use**: iterating `ReadOnlyCollection<T>`/`IList<T>` over `T[]`.
**How**: plain `for` with indexer (624.6 ns vs 775.5 ns foreach on .NET 10).
**Trade-offs**: on .NET 9 the opposite was true (1,960 vs 968 ns).

## Guard-then-index in same method (ch03)
**When to use**: any span/array/string access after a length check.
**How**: put the `if`/`switch`/first access before the index in the same method; .NET 10 proves it safe.
**Trade-offs**: mutable instance-field arrays indexed by constants still need checks.

## switch on span.Length (ch03)
**When to use**: small fixed-size inputs.
**How**: `switch (span.Length) { case 2: return span[0] + span[1]; ... }`.
**Trade-offs**: none; 6 checks to 0 (103 B to 70 B).

## Let the JIT clone (ch04)
**When to use**: loops/write sequences over arrays or spans with unknown lengths.
**How**: write plain indexed code; .NET 10 emits `if (len ok) {fast} else {original}`.
**Trade-offs**: larger code (114 B to 179 B); big loops may be skipped by #108771 heuristic.

## foreach over IEnumerable<T> on monomorphic sites (ch04)
**When to use**: APIs taking `IEnumerable<T>` mostly fed arrays.
**How**: rely on PGO + GDV + conditional escape analysis (109.86 ns/32 B to 35.45 ns/0 B).
**Trade-offs**: needs PGO and one dominant type; Native AOT/polymorphic sites still allocate.

## Exception-safe small helpers (ch05)
**When to use**: lock/cleanup helpers on hot paths.
**How**: write `try/finally` in the helper; .NET 10 inlines it. Keep `catch` in the caller.
**Trade-offs**: `try/catch` helpers still not inlined; inlining grows caller code size.

## Idiomatic null defaults (ch05)
**When to use**: `s ??= ""; s.AsSpan()`, `?? throw`.
**How**: plain `??`/`is not null`; the JIT folds redundant checks across inlined callees.
**Trade-offs**: only when the non-null fact is visible after inlining.

## Barrier-free reference aggregates (ch06)
**When to use**: hot code returning/building structs holding references.
**How**: return structs directly (stack-only return buffer) or use `ref struct` locals; .NET 10 emits plain `mov` stores.
**Trade-offs**: `ref struct` cannot escape to heap or cross `await`.

## Seal array element types (ch06)
**When to use**: classes stored in `T[]`/`List<T>` in hot write paths.
**How**: mark them `sealed`; the JIT drops `StelemRef`.
**Trade-offs**: no subclassing.

## Write the readable form (ch06)
**When to use**: range checks, char-set tests, bool returns.
**How**: `return a && b;`, `c is ' ' or '\t' or ...`, `x <= uint.MaxValue`; JIT emits `sub/cmp/setbe`, `bt`, `shr`.
**Trade-offs**: none; manual bit tricks now redundant.

## Survive residual sync-over-async (ch07)
**When to use**: legacy code with `.Wait()`/`.Result` on pool threads.
**How**: run on .NET 10 (local-queue flush on by default) while removing the blocking.
**Trade-offs**: only covers blocking on a `Task`; blocked thread still wasted.

## Cancellable producer/consumer (ch07)
**When to use**: hand-off queues with timeouts/cancellation.
**How**: `Channel<T>` with per-call `CancellationToken`; .NET 10 removes canceled waiters immediately.
**Trade-offs**: none; custom wrappers unnecessary.

## AOT-friendly static data (ch07)
**When to use**: Native AOT apps with static tables.
**How**: keep cctors to arrays, `.AsSpan()` over arrays and cross-type static reads so preinitialization bakes them in.
**Trade-offs**: only allow-listed constructs interpreted; rest runs at startup.

## Reflection → UnsafeAccessor (ch08)
**When to use**: hot access to private fields/methods, incl. static or with inaccessible parameter types.
**How**: `[UnsafeAccessor(Kind, Name=...)] static extern` + `[UnsafeAccessorType("Ns.T, Asm")]` on object-typed params.
**Trade-offs**: ~3.6× faster and AOT-safe, but name-bound with no compile-time check.

## Library vector kernel over hand loop (ch08)
**When to use**: element-wise math on float/double/int/Half spans.
**How**: call the `TensorPrimitives.X`, or write an operator struct for the shared-kernel pattern.
**Trade-offs**: needs the System.Numerics.Tensors package. 10–30× faster.

## Inlineable enumerator (ch09)
**When to use**: custom collections enumerated via IEnumerable<T>.
**How**: one compact MoveNext; a single `(uint)index < (uint)array.Length` check; no cold `MoveNextRare` split; `while` instead of goto-case.
**Trade-offs**: less clever code, but small enough to inline, so the enumerator becomes stack-allocatable.

## Return pipelines, not materialized lists (ch09)
**When to use**: producer methods whose consumers may only First/Contains/Count.
**How**: return the LINQ query (OrderBy/Distinct/...) instead of ToList().
**Trade-offs**: deferred execution semantics, but consumers get the O(N) or O(1) shortcuts.

## Enum → value lookup table (ch10)
**When to use**: static maps keyed by enums or small integers (status codes, error text).
**How**: `Enum.GetValues<T>().ToFrozenDictionary(...)` in a static readonly field.
**Trade-offs**: build cost at startup. Lookups ~0.9 ns when keys are dense.

## Bulk bit math via span view (ch10)
**When to use**: similarity, popcount or boolean ops over BitArray.
**How**: `TensorPrimitives.HammingBitDistance(CollectionsMarshal.AsBytes(a), CollectionsMarshal.AsBytes(b))`.
**Trade-offs**: writing through the span bypasses BitArray invariants. ~20× faster than indexer loops.

## Validate-without-allocate (ch11)
**When to use**: only need a yes/no on an IP string or UTF-8 bytes.
**How**: `IPAddress.IsValid(s)` / `IsValidUtf8(bytes)`.
**Trade-offs**: no parsed object; call Parse separately if needed later.

## Async line loop (ch11)
**When to use**: reading lines in an async method.
**How**: `while (await reader.ReadLineAsync() is string line)`.
**Trade-offs**: none; replaces EndOfStream (CA2024), which can sync-block.

## Let the optimizer canonicalize (ch12)
**When to use**: writing any backtracking regex.
**How**: write the idiomatic pattern, use `[GeneratedRegex]`, check the XML comments for "atomically".
**Trade-offs**: hand-add `(?>...)` only when you want the semantic change.

## Cheapest regex query (ch12)
**When to use**: any Regex call.
**How**: IsMatch for bool, Count for counts, EnumerateMatches for positions, Match only for captures.
**Trade-offs**: none; on NonBacktracking, Count vs Matches().Count went from 665 MB to 0 B.

## Cached SearchValues (ch12)
**When to use**: repeated searches for a fixed set of bytes, chars or strings.
**How**: `static readonly SearchValues<T> = SearchValues.Create(...)`.
**Trade-offs**: one-time creation cost.

## Owned JsonElement (ch13)
**When to use**: a JsonElement must outlive the method.
**How**: `JsonElement.Parse(json)`.
**Trade-offs**: for scoped use, `using JsonDocument` + RootElement is still fine.

## Streamed base64 property (ch13)
**When to use**: large or lazily produced binary blobs in JSON.
**How**: `WritePropertyName`, then `WriteBase64StringSegment(chunk, false)` in a loop, then `(default, true)`.
**Trade-offs**: more code than WriteBase64String; flat working set and 2.5x faster in the benchmark.

## Typed GC handles (ch14)
**When to use**: new interop or pinning code.
**How**: `new PinnedGCHandle<T>(obj)` ... `Dispose()`.
**Trade-offs**: .NET 10+ only; 0.82x cost vs untyped GCHandle.
