# Chapter 2: JIT: Deabstraction
<!-- source: performance-improvements-in-net-11.md lines 86-438 -->

## Core Idea
"Deabstraction" means the JIT proves that the cost of an abstraction (virtual or interface dispatch, boxing, heap allocation of a short-lived object, a delegate) cannot be observed, and then removes it. .NET 11 removes many false-positive "escapes" and unblocks more devirtualization. Clean interface-, generic- and enumerator-heavy code now runs at hand-specialized speed in more cases, often with zero allocation.

## Frameworks Introduced
- **Devirtualization (exact-type)**: replace a virtual or interface call with a direct call. The inliner can then work on the callee.
  - When it applies: the receiver's exact type is provable. Three cases: (1) the object was just allocated with `new Dog()`, possibly through an inlined factory; (2) the static type is a `sealed` class; (3) under NativeAOT whole-program analysis, an abstract base has only one derived type in the app.
  - How: emits `call Dog.Speak` instead of three dependent loads plus `call [rax+20]`.
  - Limits: no proof means no devirtualization. Then PGO is the fallback.
- **Guarded devirtualization (GDV)**: a "guess and verify" step driven by dynamic PGO.
  - When it applies: virtual and interface call sites in methods that tiered compilation promotes from Tier 0 (instrumented) to Tier 1 (optimized).
  - How: Tier-0 probes record which concrete types appear at each call site. Tier 1 then emits `if (obj.GetType() == typeof(Dog)) ((Dog)obj).Speak(); else obj.Speak();`. The fast path is direct and inlinable, and the fallback keeps correctness.
  - Limits: the fallback branch keeps the original virtual call. Interface dispatch costs more than virtual dispatch because interface slots do not map to fixed vtable positions.
- **Escape analysis / object stack allocation**: if a new object's reference provably never leaves the method, the JIT allocates the object on the stack, or promotes its fields to scalar locals. That has zero GC impact.
  - When it applies: short-lived boxes, enumerators, closures, delegates and helper objects. .NET 9 and .NET 10 already covered delegates, closures, `Nullable<T>` temporaries and small helpers.
  - Limits: the analysis is conservative and largely flow-insensitive. Any path to an unknown call counts as "escapes". An object that is returned or stored still goes on the heap.
- **Nullable boxing expansion (.NET 11)**: the JIT now expands `Nullable<T>` boxing inline. Before, a runtime helper hid the box. Escape analysis can now see the temporary box and remove it.
  - When it applies: `value is IFormattable f` (and similar casts) in generic code instantiated with `T = int?`.
  - Limits: a box that you return (`(object?)_nullableValue`) still allocates. It only gets faster (9.2 ns to 4.1 ns).
- **Conditional Escape Analysis (CEA)**: added in .NET 10 and broadened in .NET 11. It handles the GDV + `foreach` pattern where an enumerator "escapes" only through a fallback interface call.
  - How: CEA records the link between the fast-path allocation and the enumerator local that later guards test. If every apparent escape sits behind a failed type check, the JIT clones the loop region. In the hot clone the checks are known to succeed, so the enumerator is stack-allocated and promoted to scalars. The original region stays as the slow path.
  - New in .NET 11: "chained" `GetEnumerator()`, where a wrapper's `GetEnumerator()` returns another `GetEnumerator()`. An example is the compiler-generated read-only array wrapper behind `IEnumerable<int> x = [1, 2, 3];`.
- **`constrained.` receiver fix**: the receiver of a `constrained. callvirt` (as in `ObjectEqualityComparer<T>.Equals` calling `value.Equals(other)`) is now a direct value load instead of an indirect read through a local's address. Taking that address had marked the local as exposed and blocked stack allocation.
- **Tier-0 box elimination for `ArgumentNullException.ThrowIfNull(value)`**: in generic code with a struct `T`, the boxing was already removed in optimized code. It is now also removed at Tier 0, so there are no more startup allocations and no more profiler noise.
- **Generic virtual method (GVM) devirtualization**: non-shared GVMs, then shared GVMs and default interface methods that need an instantiating stub, can now be devirtualized and inlined. The JIT carries the generic context along. This also works in ReadyToRun and NativeAOT; for NativeAOT, the "fat pointer" transform is deferred until after exact-type devirtualization.
  - Limits: more inlining can increase code size. That is the intended trade-off.
- **Class-handle preservation on spill temps**: when the JIT spills an expression into a temporary, it keeps the exact class handle. A call that was devirtualizable stays devirtualizable, and the box plus interface call disappears.
- **Inliner budget relief for `[Intrinsic]` types**: small wrappers on `Span`, `Vector` and similar types get a more favorable inlining budget. More of them inline and become intrinsic nodes that the JIT can optimize together with nearby indexing, bounds checks and vector operations.
- **Delegate layout**: CoreCLR delegates lose one pointer-sized field (8 bytes on 64-bit). The target object and method pointer are now adjacent, which allows paired loads on Arm64. NativeAOT reorders its four fields, so `Equals` and `GetHashCode` reach the method identity directly.

## Key Concepts
- **Deabstraction**: removing the runtime cost of an abstraction once its effects are proven unobservable.
- **Method table (vtable) pointer**: the type handle at offset 0 of every object. Virtual dispatch loads it, then the vtable chunk, then the slot.
- **Inlining**: the real prize of devirtualization. It exposes the callee to constant propagation, dead-code elimination, bounds-check elimination and further devirtualization.
- **Tiered compilation / Tier 0 / Tier 1**: methods first compile quickly with instrumentation probes (Tier 0). Hot methods are then recompiled with the profile data applied (Tier 1).
- **Dynamic PGO**: profile-guided optimization from the Tier-0 probes: branch frequencies and the concrete types seen at call and cast sites.
- **Escape**: a reference that flows somewhere the JIT cannot track, such as a return, a store to the heap or an unknown call. This forces heap allocation.
- **Promotion (scalar replacement)**: after stack allocation, the JIT splits the object's fields into independent locals or registers.
- **Shared vs non-shared generics**: reference-type instantiations share one code body (shared). Value-type instantiations get specialized code (non-shared).
- **Fat pointer**: a NativeAOT representation of a generic virtual target that holds a code address plus a generic context.

## Mental Models
- Think of devirtualization as the key and inlining as the door. Most of the gain comes from what inlining enables afterwards.
- Use `sealed` on classes that you do not derive from. It gives the JIT exact-type knowledge without depending on PGO.
- Think of GDV as "make the common case tiny, keep the rare case correct". Type-monomorphic call sites benefit the most.
- If a temporary object (box, enumerator, comparer argument, freshly allocated interface receiver) never leaves the method, assume the .NET 11 JIT can remove it. Check with `[MemoryDiagnoser]`.

## Anti-patterns
- **Hand-replacing `foreach` over an `IEnumerable<T>` instance field with array or `List<T>` special-casing just to avoid the enumerator allocation**: no longer needed for the read-only array wrapper case. .NET 11 matches the `static readonly` speed (2.67 ns, 0 B).
- **Avoiding `ArgumentNullException.ThrowIfNull(value)` in generic code for fear of boxing struct `T`**: the box is removed in both Tier 0 and Tier 1.
- **Avoiding `EqualityComparer<T>.Default.Equals(new X(...), other)` because of the temporary allocation**: the 24-byte allocation now disappears.
- **Leaving leaf classes unsealed "for flexibility"**: this blocks static devirtualization outside NativeAOT, and you then depend entirely on PGO guards.
- **Returning or storing a box and expecting it to be free**: escape analysis cannot remove an object that escapes. `BoxNullableValue` still allocates 24 B.
- **Trusting Tier-0 allocation profiles as steady-state truth**: startup-tier code was missing some optimizations. .NET 11 closes the `ThrowIfNull` gap, but profile steady state anyway.

## Code Examples
```csharp
[MemoryDiagnoser(false), HideColumns("Job", "Error", "StdDev", "Median", "RatioSD")]
public class Benchmarks
{
    private int? _nullableNull;
    private int? _nullableValue = 42;

    [Benchmark]
    public object? BoxNullableValue() => (object?)_nullableValue;

    [Benchmark]
    public string? FormatNullableInt() => Format(_nullableValue);

    private static string? Format<T>(T value)
    {
        if (value is IFormattable formattable)
            return formattable.ToString(null, null);

        return null;
    }
}
```
- **What it demonstrates**: a box that escapes (returned) stays on the heap. A box that does not escape (cast, then used locally) is now removed.

```csharp
[MemoryDiagnoser(false), HideColumns("Job", "Error", "StdDev", "Median", "RatioSD")]
public class Benchmarks
{
    [Benchmark]
    public int NonShared() => ((IProcessor)new Processor()).SizeOf(42);

    [Benchmark]
    public int Shared() => ((IProcessor)new Processor()).SizeOf("hello");

    private interface IProcessor
    {
        int SizeOf<T>(T value);
    }

    private sealed class Processor : IProcessor
    {
        public int SizeOf<T>(T value) => Unsafe.SizeOf<T>();
    }
}
```
- **What it demonstrates**: interface generic virtual calls (shared and non-shared) are devirtualized and inlined. `Unsafe.SizeOf<T>()` folds to a constant and the `Processor` allocation disappears.

```csharp
private readonly IEnumerable<int> _readOnlyInstance = [1, 2, 3, 4, 5];

[Benchmark]
public int ReadOnlyInstance()
{
    int sum = 0;
    foreach (int item in _readOnlyInstance) sum += item;
    return sum;
}
```
- **What it demonstrates**: CEA handles chained `GetEnumerator()`. The instance-field case drops its enumerator allocation.

## Reference Tables
| Method | Runtime | Mean | Ratio | Allocated |
| --- | --- | --- | --- | --- |
| BoxNullableValue | .NET 10.0 | 9.213 ns | 1.00 | 24 B |
| BoxNullableValue | .NET 11.0 | 4.126 ns | 0.45 | 24 B |
| FormatNullableInt | .NET 10.0 | 9.583 ns | 1.00 | 24 B |
| FormatNullableInt | .NET 11.0 | 1.987 ns | 0.21 | – |
| ReadOnlyInstance (foreach IEnumerable field) | .NET 10.0 | 13.874 ns | 1.00 | 32 B |
| ReadOnlyInstance | .NET 11.0 | 2.674 ns | 0.19 | – |
| Equals (`EqualityComparer<T>.Default`, new arg) | .NET 10.0 | 3.874 ns | 1.00 | 24 B |
| Equals | .NET 11.0 | 1.786 ns | 0.46 | – |
| NonShared GVM | .NET 10.0 | 6.678 ns | 1.00 | 24 B |
| NonShared GVM | .NET 11.0 | 1.764 ns | 0.26 | – |
| Shared GVM | .NET 10.0 | 7.166 ns | 1.00 | 24 B |
| Shared GVM | .NET 11.0 | 1.764 ns | 0.25 | – |
| ClosedInstance (create delegate) | .NET 10.0 | 7.395 ns | 1.00 | 64 B |
| ClosedInstance | .NET 11.0 | 6.844 ns | 0.93 | 56 B |
| DelegateEquals | .NET 11.0 vs 10.0 | 2.215 vs 3.254 ns | 0.68 | – |
| DelegateGetHashCode | .NET 11.0 vs 10.0 | 3.741 vs 5.623 ns | 0.67 | – |

| How the JIT learns the exact type | Mechanism | Fallback kept? |
| --- | --- | --- |
| `new T()` visible (incl. inlined factory) | static devirtualization | no |
| Static type is `sealed` | static devirtualization | no |
| NativeAOT: single derived type in app | whole-program devirtualization | no |
| Profile says one type dominates | GDV (Tier 1 + PGO) | yes, virtual call |

## Worked Example
`Format<T>(T value)` with `T = int?` runs `value is IFormattable formattable` and then calls `formattable.ToString(null, null)`.
- **.NET 10**: the cast boxes the `int?` through a runtime helper. The JIT cannot see inside the helper, so it treats the box as escaping, and every call heap-allocates 24 B. Result: 9.583 ns, 24 B.
- **.NET 11** (`dotnet/runtime#122167`): the JIT expands the nullable box inline. The box is now an ordinary allocation that escape analysis can inspect. The box is only used for a local interface call that can be resolved, never stored or returned, so the JIT keeps it off the GC heap. Result: 1.987 ns (ratio 0.21), 0 B.
- **Takeaway**: generic code that type-tests `T` against an interface is fine for nullable value types now. Do not write separate `Nullable<T>` overloads just to avoid the box.

## Key Takeaways
1. Write the abstraction (interfaces, generics, `IEnumerable<T>`, comparers, `ThrowIfNull`) first, then measure. .NET 11 removes many of the allocations that used to justify hand-specialization.
2. Seal classes that are not designed for inheritance. Exact-type knowledge is the cheapest route to devirtualization and inlining.
3. Keep tiered compilation and dynamic PGO on (the default). GDV depends on them for interface-heavy hot paths.
4. Escaping objects still allocate. Restructure so temporaries stay local (do not return or store boxes) if you want the JIT to remove them.
5. Use `[DisassemblyDiagnoser]` to confirm devirtualization (a direct `call`, no `call [rax+..]`) and `[MemoryDiagnoser]` to confirm stack allocation.
6. Delegates got cheaper everywhere: 8 bytes smaller on 64-bit CoreCLR, and faster `Equals` and `GetHashCode`. No code change is needed.

## Connects To
- **Ch 1**: benchmark harness and diagnosers used to verify these wins.
- **Ch 4**: bounds-check elimination, one of the optimizations that inlining exposes.
- **Ch 5**: assertion propagation and simplification, which reuses type facts that deabstraction establishes.
- **Ch 6**: `[Intrinsic]` inliner-budget relief, which feeds vectorization of `Span`/`Vector` code.
- **Ch 7**: regalloc, GC and JIT throughput. Inlining-driven code-size growth and Arm64 paired loads.
- **Ch 8**: startup. Tier-0 allocation removal, ReadyToRun and NativeAOT GVM devirtualization.
- **Ch 13**: collections and LINQ. Enumerator stack allocation via CEA.
- **Dynamic PGO / tiered compilation**: https://learn.microsoft.com/dotnet/core/runtime-config/compilation

## Key PRs
- `dotnet/runtime#122167`: JIT expands `Nullable<T>` boxing so escape analysis can remove the temporary box.
- `dotnet/runtime#122946`: CEA handles chained `GetEnumerator()` (read-only collection-expression wrappers).
- `dotnet/runtime#121918`: `constrained.` receiver as a direct value load, so the local is no longer exposed and stack allocation works.
- `dotnet/runtime#129392`: Tier-0 removal of boxing for `ThrowIfNull` in generic code.
- `dotnet/runtime#120866`, `#122023`, `#128702`: generic virtual method dispatch improvements and devirtualization (non-shared, shared, DIM with instantiating stub).
- `dotnet/runtime#123183`, `#130202`: GVM devirtualization in ReadyToRun and NativeAOT (deferred fat-pointer transform).
- `dotnet/runtime#128485`: keeps the exact class handle on spilled temporaries, so the box and interface call disappear.
- `dotnet/runtime#127433`: relaxed inliner budget for callees on `[Intrinsic]` types (`Span`, `Vector`).
- `dotnet/runtime#99200`, `#129410`: CoreCLR delegate is one field smaller, with target and method pointer adjacent.
- `dotnet/runtime#129304`: NativeAOT delegate field reorder.
