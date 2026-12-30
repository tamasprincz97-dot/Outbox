# Chapter 7: JIT: Register Allocation, Write Barriers & GC, Runtime Knowledge & Frozen Data, JIT Throughput
<!-- source: performance-improvements-in-net-11.md lines 3607-4035 -->

## Core Idea
.NET 11 cuts the hidden costs around ordinary code: fewer spills, cheaper reference stores (covariance checks and write barriers exposed to the JIT), wider struct stores, GC handles that age with their objects, runtime helpers the JIT can CSE and hoist, and tail merging plus dead-code sweeps that shrink branches. Most of it needs no code change; the payoff is in reference-heavy arrays, struct copies, `ConditionalWeakTable`, and generic virtual methods.

## Frameworks Introduced
- **Packed-register field extraction** (`dotnet/runtime#112740`)
  - When it applies: small structs passed with several fields packed into one register (e.g. `Memory<T>` length on Arm64).
  - How: extract fields directly from the register instead of spilling to a stack slot and reloading each field.
- **LSRA conflict handling** (`#125214`, `#125219`, `#126552`)
  - How: resolve more register conflicts directly; steer short-lived values away from registers the next op overwrites; drop prolog jumps that only satisfied an old encoding rule.
- **Expanded array-store helper** (`dotnet/runtime#126547`)
  - When it applies: storing a reference into a reference-type array (`object[]`, `TBase[]`).
  - How: the opaque store helper is split into covariance check + write barrier. With exact array type known, the JIT drops the covariance check and picks a cheaper barrier. 0.56x time on a 4096-element store loop.
- **Heap-destination analysis for struct copies** (`#128238`, `#128542`)
  - When it applies: copying a struct with mixed reference and non-reference fields to the heap.
  - How: choose barriers per reference field and copy non-reference data with vector stores, replacing a one-field-at-a-time helper. 0.74x time.
- **Store coalescing** (`#130535`, `#126562`, `#130107`, `#127487`)
  - When it applies: copying small reference-free structs (`Int128`), assigning adjacent fields of promoted locals or statics (`s_point.X = 1; s_point.Y = 2;`).
  - How: merge adjacent narrow writes into one wider write (64-bit `mov`, 16-byte `vmovups`). For stack-protected struct-param copies, use consistently sized writes to avoid store-forwarding stalls.
- **Vectorized mark-list sort on Arm64** (`dotnet/runtime#110692`)
  - How: the compacting GC sorts survivor addresses to form plugs; the `vxsort` vectorized sort, already on x86/x64, now runs on Arm64.
- **Dependent-handle aging** (`dotnet/runtime#78746`)
  - When it applies: `ConditionalWeakTable<TKey,TValue>` or other dependent handles whose objects reached gen2.
  - How: handles now age with their referents and move back younger when needed, so gen0/gen1 collections skip old handles. Gen0 GC with 1M entries: 10.7 ms to 0.31 ms.
- **Precise runtime-helper side effects** (`dotnet/runtime#122017`)
  - When it applies: generic virtual method calls (`b.Foo<string>()`) that need a runtime lookup.
  - How: the JIT knows which exceptions the lookup helper can throw and that it has no other side effects, so it CSEs repeated lookups and hoists invariant ones out of loops. 0.53x time.
- **Instrumenting inlinees for PGO** (`dotnet/runtime#119658`)
  - How: inlined code is now instrumented too, so Dynamic PGO sees hot paths that inlining used to hide.
- **JIT throughput and cleanup**
  - Trim Global Assertion Propagation bookkeeping that did not pay for itself (`#123856`).
  - OSR + PGO: estimate path likelihood when reconstructed profile does not match mid-method entry, instead of asserting or dropping the profile (`#127363`).
  - Re-run dead-block removal whenever flow-graph structure changes (`#126223`).
  - Repeated tail merging of equivalent `return`/`throw` endings (`#128515`).
  - After inlining a never-returning call (always throws), drop the rest of the block and mark it as throw-terminated (`#128513`).

## Key Concepts
- **Spill**: storing a register value to a stack slot and reloading it later; each avoided spill removes a store and a load.
- **GC write barrier**: small JIT-emitted code on reference stores that records old-to-young references for generational GC.
- **Array covariance check**: runtime type check on stores into reference arrays, needed because `string[]` can be used as `object[]`.
- **Plug**: group of adjacent surviving objects that the compacting GC relocates together, built from a sorted mark list.
- **Ephemeral collection**: gen0 or gen1 GC; frequent and should not revisit gen2 state.
- **Dependent handle**: GC handle keeping a secondary object alive while the primary is reachable; the basis of `ConditionalWeakTable`.
- **GVM lookup**: runtime helper that resolves a generic virtual method for the receiver type and type argument.
- **OSR**: on-stack replacement; swaps a running method to optimized code mid-loop.
- **Tail merging**: combining identical method-exit blocks so branches share one exit; can expose more pattern folding.

## Mental Models
- Think of a reference-array store as three things: bounds check, covariance check, write barrier. .NET 11 exposes the last two to the JIT, so exact-typed arrays pay less.
- Use `ConditionalWeakTable` for long-lived attached state without fear of gen0 overhead: old entries no longer get rescanned on every young GC.
- Think of `_dst = _src` on a mixed struct as a SIMD copy plus targeted barriers in .NET 11, not a per-field helper call.
- Write predicates as natural `&&`/`||` chains; tail merging lets the JIT turn the whole set into one bit test.

## Anti-patterns
- **Manual `ConditionalWeakTable` workarounds for GC cost** (e.g. side `Dictionary<WeakReference,...>` caches written to dodge gen0 scanning): dependent handles now age; measure again before keeping them.
- **Hand-hoisting generic virtual method calls out of loops into delegates or caches**: the JIT now CSEs and hoists the GVM lookup itself.
- **Splitting struct assignments into field-by-field writes for "speed"**: the JIT now coalesces adjacent field writes and vectorizes whole-struct copies; whole assignment is at least as good.
- **Sealing or exact-typing arrays only to dodge covariance checks via `Unsafe` tricks**: with a known exact type the JIT now removes the check itself. Keep plain typed arrays.
- **Rewriting short-circuit predicates into bit tricks by hand**: tail merging now produces the single `bt` bit test from the readable form.

## Code Examples
```csharp
private ConditionalWeakTable<object, object> _table = new();
private object[] _keys = [];

[Params(100_000, 1_000_000)]
public int Handles { get; set; }

[GlobalSetup]
public void Setup()
{
    _table = new();
    _keys = new object[Handles];
    for (int i = 0; i < _keys.Length; i++)
    {
        object key = new();
        _keys[i] = key;
        _table.Add(key, new object());
    }
    GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
}

[Benchmark]
public void CollectGen0() =>
    GC.Collect(0, GCCollectionMode.Forced, blocking: true, compacting: false);
```
- **What it demonstrates**: how to measure GC-side wins in BenchmarkDotNet: build state in `[GlobalSetup]`, promote it to gen2, then time a forced gen0.

```csharp
public void GvmCseHoist()
{
    Base b = _b;
    b.Foo<string>();
    b.Foo<int>();
    b.Foo<string>();
    b.Foo<int>();

    for (int i = 0; i < 10; i++)
        b.Foo<double>();
}
```
- **What it demonstrates**: repeated GVM lookups now shared; the loop's lookup runs once, not ten times.

## Reference Tables

| Method | Runtime | Param | Mean | Ratio |
| --- | --- | --- | --- | --- |
| MemoryLengthExtract_Loop (Arm64) | .NET 10.0 | | 27.15 μs | 1.00 |
| MemoryLengthExtract_Loop (Arm64) | .NET 11.0 | | 23.95 μs | 0.88 |
| CovariantStore_Loop | .NET 10.0 | | 10.85 μs | 1.00 |
| CovariantStore_Loop | .NET 11.0 | | 6.042 μs | 0.56 |
| HeapStructCopy | .NET 10.0 | | 4.132 ns | 1.00 |
| HeapStructCopy | .NET 11.0 | | 3.071 ns | 0.74 |
| CollectGen0 | .NET 10.0 | 100000 | 1.522 ms | 1.00 |
| CollectGen0 | .NET 11.0 | 100000 | 255.5 μs | 0.17 |
| CollectGen0 | .NET 10.0 | 1000000 | 10.737 ms | 1.00 |
| CollectGen0 | .NET 11.0 | 1000000 | 310.7 μs | 0.029 |
| GvmCseHoist | .NET 10.0 | | 45.75 ns | 1.00 |
| GvmCseHoist | .NET 11.0 | | 24.06 ns | 0.53 |

Code-size wins:

| Pattern | .NET 10 | .NET 11 |
| --- | --- | --- |
| `_int128 = 123456789` | 2 scalar stores, 15 B | 1 `vmovups`, 14 B |
| `s_point.X = 1; s_point.Y = 2;` | 2 x 32-bit stores | 1 x 64-bit store |
| `IsLinearWhiteSpace` (4-value predicate) | 43 B, bit test + extra `cmp` | 33 B, single bit test |

## Worked Example
`value <= 32 && (value == 32 || value == 10 || value == 13 || value == 9)`

- .NET 10: tail merging combined the `return false` exits but not both `return true` exits. The JIT's switch-to-bit-test covered three values (`mov eax, 0FFFFDBFF; bt rax, rcx`) and needed a separate `cmp ecx, 9; sete al` path. 43 bytes, two return blocks.
- .NET 11 (`#128515`): equivalent `return true` endings merge repeatedly. All four values fold into one mask (`mov ecx, 0FFFFD9FF; bt rcx, rax; jb`), with one shared `xor eax, eax; ret` exit. 33 bytes.
- Lesson: readable short-circuit predicates now compile to the bit test you would write by hand. Check with `[DisassemblyDiagnoser]` and `[Arguments((byte)9)]`.

## Key Takeaways
1. Reference stores into exact-typed arrays and heap struct copies are noticeably cheaper (0.56x, 0.74x); no code change needed.
2. `ConditionalWeakTable` and other dependent handles no longer tax every gen0 GC once entries are old: up to 34x faster gen0 with 1M entries.
3. Generic virtual method calls in loops get their runtime lookup hoisted; you no longer need to cache them manually.
4. Adjacent field writes and small struct copies are coalesced into wider stores; keep whole-struct assignment.
5. Dynamic PGO sees through inlinees and survives OSR better, so tiered code for hot loops is better informed.
6. Verify GC-side changes with forced `GC.Collect` benchmarks after promoting setup state to gen2; verify codegen with `[DisassemblyDiagnoser]`.

## Connects To
- **Ch 1**: BenchmarkDotNet `[Params]`, `[GlobalSetup]`, `[DisassemblyDiagnoser]` techniques used here.
- **Ch 2**: devirtualization and inlining feed the GVM CSE/hoist and no-return cleanup.
- **Ch 5**: assertion propagation throughput trim (`#123856`) and branch simplification.
- **Ch 6**: SIMD stores used for struct copies and `Int128`; LSRA changes around FMA.
- **Ch 8**: startup and tiering; OSR and PGO behavior during warm-up.
- **Ch 13**: collections built on reference arrays benefit from cheaper covariant stores.
- **Ch 19**: `InlineArray` and unsafe struct layout.
- **GC fundamentals**: https://learn.microsoft.com/dotnet/standard/garbage-collection/fundamentals
- **ConditionalWeakTable**: https://learn.microsoft.com/dotnet/api/system.runtime.compilerservices.conditionalweaktable-2

## Key PRs
- `dotnet/runtime#112740` — extract packed struct fields from registers without spilling.
- `dotnet/runtime#126547` — expand array-store helper; drop covariance check for exact types.
- `dotnet/runtime#128238` / `#128542` — heap-destination analysis and SIMD copy for mixed structs.
- `dotnet/runtime#130535` / `#126562` / `#130107` — coalesce adjacent stores (structs, promoted locals, statics).
- `dotnet/runtime#78746` — dependent handles age with their referents.
- `dotnet/runtime#110692` — vectorized `vxsort` GC mark-list sorting on Arm64.
- `dotnet/runtime#122017` — precise side effects for runtime helpers; GVM lookup CSE and hoisting.
- `dotnet/runtime#119658` — PGO instrumentation of inlined code.
- `dotnet/runtime#128515` — repeated tail merging of return/throw blocks.
- `dotnet/runtime#128513` — prune code after inlined never-returning calls.
