# Chapter 13: Miscellaneous Topics

## Core Idea
Low-level tools for allocation-free, copy-free code and for controlling lifetime and layout:
- **Dependent handles** tie one object's lifetime to another's.
- **Thread-local storage (TLS)** removes synchronization but is not fast memory.
- **Managed pointers** (ref locals/returns, `in`, ref structs, ref fields) keep value types unboxed and uncopied.
- **StructLayout** and the **`unmanaged` constraint** decide how many bytes you pay for.

## Frameworks Introduced
(This chapter has no numbered rules. These are its named techniques.)
- **Runtime-attached fields (DependentHandle / ConditionalWeakTable)**:
  - When to use: attach data to objects you don't own, for as long as they live. Typical uses are caches and weak events (WPF's WeakEventManager).
  - How: on .NET 6+, use `new DependentHandle(target, dependent)` and `Dispose()` it. Otherwise use `ConditionalWeakTable<K,V>` with `Add`/`AddOrUpdate`/`TryGetValue`.
    - Keys compare by reference, and each table holds one value per key.
    - `Clear()` frees the handles; `Remove` does not.
    - Use sparingly: dependent handles are scanned in multiple passes and aren't aged, so every gen0 GC scans them all.
- **Lazy `[ThreadStatic]` property**:
  - When to use: you need raw thread-static speed plus a correct initial value on every thread.
  - How: declare `[ThreadStatic] static int? _x;` and a property that initializes it on first use. Never use a field initializer: it runs only on the thread that ran the static constructor.
- **Per-thread aggregation with `ThreadLocal<T>(trackAllValues: true)`**:
  - When to use: heavily contended counters.
  - How: each thread does `tl.Value++`, and the total is the sum over `tl.Values`. Always Dispose it. Avoid creating many instances: each has a finalizer and takes a global lock in its constructor and finalizer.
- **Ref-returning collections (`ItemRef` convention)**:
  - When to use: collections of large structs, or to skip a second lookup.
  - How: `public ref T this[int i] => ref items[i];` (use `ref readonly` to forbid writes).
    - Don't offer this when the storage reorganizes or needs versioning. That's why `List<T>` and `Dictionary` don't have it.
    - `CollectionsMarshal` is safe only if you don't add or remove items while holding the ref.
- **Readonly struct + `in` / `ref readonly`**:
  - When to use: immutable value types on hot paths.
  - How: declare a `readonly struct`, pass it with `in`, and return it with `ref readonly`. This removes the defensive copies.
- **Byref-like types (ref struct, C# 11 ref fields)**:
  - When to use: stack-only, single-thread wrappers that hold a managed pointer (the basis of `Span<T>`).
  - How: `ref struct S { ref T F; }`, using the readonly variants to control mutability. The compiler enforces escape rules (`scoped`, `[UnscopedRef]`).
- **Fixed-size buffers → inline arrays**:
  - When to use: embed an array inside a struct for density and locality (interop, `List<struct>`, stackalloc'd structs).
  - How: `fixed char Text[128]` needs `unsafe`, allows primitives only, and has no bounds checks; since C# 7.3 it can be indexed without `fixed`. Prefer C# 12 `[InlineArray(N)]`: safe, bounds-checked, works with any element type, and converts to a span.
- **Layout tuning**:
  - When to use: millions of structs, or interop.
  - How: use `LayoutKind.Auto` for non-interop structs. Use `Explicit` + `[FieldOffset]` for interop layouts or unions. `Pack = 1` gives the densest layout. Verify with ObjectLayoutInspector (`TypeLayout.PrintLayout<T>()`).
- **`unmanaged` generic constraint**:
  - When to use: generic serialization (`ToByteArray<T>`), logging, native-memory collections (`UnmanagedArray<T>`).
  - How: `where T : unmanaged` enables `T*`, `sizeof(T)` and `stackalloc T[n]`. Use `fixed` to pin `ref T` arguments or struct fields, since they may live on the heap.

## Key Concepts
- **Dependent handle**: weak from dependent to primary and strong from primary to dependent. It has long-weak semantics, so the link survives finalization and resurrection.
- **TLS internals**: the OS slot (64–1,088 on Windows) holds only a pointer to `ThreadLocalInfo`. Unmanaged values live in per-module static blobs; references live in `Object[]` arrays rooted by strong handles.
- **Managed pointer (byref, `T&`)**: a typed pointer to a local, a parameter, a field, or an array element. It can appear only in locals, parameters, return types, and ref struct fields, never on the heap.
- **Interior pointer**: a managed pointer into a heap object. It is always reported as an interior root and resolved to its containing object through the brick table and plug trees. During the Plan phase this means scanning a brick of up to 4 KB. It keeps the whole object alive.
- **Defensive copy**: a hidden struct copy made before a method call through `in`, `ref readonly`, or readonly fields, unless the struct is `readonly`.
- **Ref struct (byref-like)**: never on the heap. That rules out boxing, interfaces, arrays, class or static fields, lambda and iterator capture, async locals, and generic arguments (a planned fix). In exchange it is single-threaded by construction.
- **Alignment and padding**: a field aligns to min(its size, the type's alignment). The type aligns to min(its largest field, Pack). Padding fills the gaps.
- **Unmanaged vs blittable**: unmanaged means no references at any nesting level. Blittable additionally means the same representation in native code, so it excludes `decimal`, `bool`, `char`, `DateTime`, and `Guid`.

## Mental Models
- Think of a DependentHandle as a field added at runtime: the primary owns the dependent, but the dependent doesn't keep the primary alive.
- Think of TLS as extra indirection, not fast memory. Every thread-static access calls a helper to locate the current thread's `ThreadLocalModule`, which is orders of magnitude slower than a plain field. The only gain is that you don't need synchronization.
- Think of `readonly`/`in` as protecting "the value". For a struct, that is all of its fields. For a class, it is only the reference; the object itself stays mutable.
- Think of a managed pointer as a root to exactly the object that contains its address. A ref to `wrapper.Array[i]` keeps the array alive, not the wrapper.
- Use sequential layout only when a struct crosses interop. Otherwise auto layout usually saves memory.

## Anti-patterns
- **`[ThreadStatic]` field initializers**: other threads see `default` instead ("Worker 44" on one thread, "Worker 0" on another).
- **An undisposed `ThreadLocal<T>` whose values point back to its owner** (Listing 13-15): the thread-static value roots the owner and therefore the ThreadLocal, so its finalizer never runs and the memory leaks.
- **Thread statics across `await`**: the continuation may resume on another thread. Use `AsyncLocal<T>`.
- **Thread data slots** (`Thread.SetData`/`GetNamedDataSlot`): untyped and obsolete. On .NET Core they are just a wrapper over ThreadLocal<T>.
- **Mutating methods called through `in` / `ref readonly` on non-readonly structs**: the change lands on a defensive copy and is lost (Listing 13-58 prints 000, not 999), and you pay for the copy too.
- **Null refs in public APIs** (`Unsafe.NullRef<T>`): any use without `ref` throws, and only `Unsafe.IsNullRef` can detect one. If you must return one, put it in the name (`GetValueRefOrNullRef`).
- **Explicit layouts with misaligned or accidentally overlapping fields**: the compiler doesn't check offsets.
- **Assuming a struct stays sequential**: a single `object` or `DateTime` field silently switches it to auto layout, and the struct is then no longer blittable.

## Code Examples
```csharp
public static ref int GetArrayElementByRef(int[] array, int index) => ref array[index];

int[] array = { 1, 2, 3 };
ref int r = ref GetArrayElementByRef(array, 0);  // keep the managed pointer
r = 4;                                           // array is now 4,2,3
int copy = GetArrayElementByRef(array, 0);       // no 'ref' => value copied
copy = 5;                                        // array unchanged (423)
GetArrayElementByRef(array, 1) = 7;              // assign straight into storage

public static ref readonly Point3D Origin => ref origin;  // share static struct, no copy
static ref int Bad() { int local = 7; return ref local; } // CS8168: lifetime too short
```
- **What it demonstrates**: the three ways to consume a ref return, `ref readonly` for sharing without copying, and the rule that a returned ref must outlive the method.

```csharp
[InlineArray(10)]
public struct ObjectBuffer { public object _firstElement; }

// Span<object> s = stackalloc object[10];  // CS0208: managed type
var objects = new ObjectBuffer();           // 10 references, on the stack
objects[0] = "One string";                  // bounds-checked, no 'unsafe'
var span = MemoryMarshal.CreateSpan(ref objects._firstElement, 10);

ref struct EventWritten                     // C# 11 ref field in a byref-like type
{
    private ref EventMetadata Metadata;
    public EventWritten(EventSource src, int id) => Metadata = ref src.m_eventData![id];
}
```
- **What it demonstrates**: a stack-allocated array of references (`String.Format` uses the same trick with `TwoObjects`), and a ref field that caches a pointer into a data structure so several methods can share it.

```csharp
public struct AlignedDouble { public byte B; public double D; public int I; }    // 24 B, 11 B pad
[StructLayout(LayoutKind.Auto)]
public struct AlignedDoubleAuto { public byte B; public double D; public int I; } // 16 B, 3 B pad
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct Packed { public byte B; public double D; public int I; }           // 13 B, misaligned
[StructLayout(LayoutKind.Explicit)]
public struct DiscriminatedUnion
{
    [FieldOffset(0)] public bool Bool;
    [FieldOffset(0)] public byte Byte;
    [FieldOffset(0)] public int Integer;
}
```
- **What it demonstrates**: how layout kind and packing change size and padding, and how overlapping explicit offsets produce a union.

## Reference Tables

**Thread-local options**

| Option | Typing | Per-thread init | Access | Notes |
|---|---|---|---|---|
| `[ThreadStatic] static` | Strong | Initializer runs on one thread only; use a lazy property | ~0.2 ns (0.2334 primitive / 0.1951 ref) | Fastest; static fields only |
| `ThreadLocal<T>` | Strong | Lazy `valueFactory` | 5.37 / 8.01 ns | Works as an instance field; `trackAllValues`/`Values`; has a finalizer and a global lock; Dispose it |
| Thread data slots | `object`, string names | Manual | Slower | Obsolete; wraps ThreadLocal<T> |
| `AsyncLocal<T>` | Strong | Flows with ExecutionContext | n/a | For async/await |

**Thread-safe counter, 32 threads, .NET 8**

| Iterations/thread | Interlocked.Increment | lock | ThreadLocal<long> |
|---|---|---|---|
| 10,000 | 1.900 ms | 13.274 ms | 1.944 ms (44 KB alloc) |
| 100,000 | 92.672 ms | 139.899 ms | 3.614 ms |
| 1,000,000 | 715.166 ms | 1,323.899 ms | 23.600 ms |

This is an extreme-contention benchmark, so measure your real workload.

**Ref feature rules**

| Feature | Rule |
|---|---|
| `ref` local (C# 7; reassignable since 7.3) | `ref` on both sides of the assignment; may point to a null reference |
| `ref` return | The target must outlive the method |
| `ref readonly` return / `in` (C# 7.2) | Struct: no field writes. Class: the reference is fixed, but the object stays mutable. Defensive copy on method calls unless the struct is `readonly` |
| `readonly struct` | All fields readonly; no defensive copies |
| `ref struct` / `readonly ref struct` (C# 7.3) | Stack-only (see Key Concepts); the readonly variant combines both guarantees |
| ref field (C# 11) | `readonly ref`: pointer fixed, value writable. `ref readonly`: pointer reassignable, value read-only. `readonly ref readonly`: both fixed |

Struct passing cost: by value takes 1.560 / 5.229 / 7.457 ns for 32 / 112 / 192 B. By `ref` takes about 1.33 ns at every size. A class takes 1.098 ns.

**Layout kinds**

| Kind | Order | Default for | Notes |
|---|---|---|---|
| `Sequential` | Declaration order, aligned | Unmanaged structs | `ManyDoubles` = 64 B (28 B padding) |
| `Auto` | Reordered, references first (better cache lines for the Mark phase) | Classes; structs containing references or Auto-layout fields (e.g. `DateTime`) | `ManyDoubles` = 40 B (4 B padding); unusable in interop; asking for Sequential on these is ignored; nested-struct alignment fixed in .NET 7 |
| `Explicit` | `[FieldOffset]` | n/a | Interop and unions; alignment is your responsibility |

Unmanaged vs blittable: a struct containing `decimal`, `bool`, `char`, `DateTime`, or `Guid` satisfies `where T : unmanaged`. Yet `GCHandle.Alloc(obj, Pinned)` threw `ArgumentException` on older runtimes. `decimal` is an odd exception that could still be pinned, and recent .NET dropped the blittable requirement.

## Worked Example
**Observing interior pointers as roots** (Listings 13-49 to 13-53).

*Setup.* A method creates `ArrayWrapper { Array = new[]{1,2,3}, Field = 0 }`. It hands out a `WeakReference` to it via `out` and returns `ref wrapper.Field`. `Main` writes `byRef = 4`, then three times calls `GC.Collect()` and prints `byRef` and `wr.IsAlive`.

*Result.* It prints "4 True" three times. After the last use of `byRef`, a final GC prints "False".

*Tools.* `!dumpheap -type ArrayWrapper`, then `!gcroot <addr>`. The only root is `Main`'s frame entry `rbp-50 ... (interior) -> ArrayWrapper`. PerfView shows it only as `[local vars]`.

*Twist.* Return `ref wrapper.Array[index]` instead and every line prints "4 False". Only the `int[]` is rooted now, so the wrapper is collected.

*Conclusion.* An interior pointer roots exactly its containing object. No API converts a ref back into an object reference, and tools can hide the real root.

- Other examples:
  - **ThreadLocal leak (13-15)**: a `Repository` survives a triple GC because its `ThreadLocal` values point back to it. Dispose the ThreadLocal.
  - **ConditionalWeakTable (13-2, 13-4)**: the value dies with the key. With a finalizable key, it survives until the finalizers have run. Inspect with `!gchandles -type Dependent`; the CWT `Container` also appears in `!finalizequeue`.

## Key Takeaways
1. Pass large structs by `ref`/`in`: the cost stays at about 1.3 ns while by-value copies grow with size. Make them `readonly struct` to kill defensive copies.
2. For contended aggregation, use `ThreadLocal<T>` with `trackAllValues` (about 30× faster than Interlocked at 1M iterations), and always Dispose it. For raw speed, use `[ThreadStatic]` with lazy initialization, never with an initializer and never across `await`.
3. Dependent handles and ConditionalWeakTable are scanned on every gen0 GC, in multiple passes. Use them sparingly and call `Clear()` to free them.
4. A managed pointer roots the whole object containing its address. This is legal, but it can hide the real root.
5. Use `LayoutKind.Auto` for non-interop structs. Watch for `object` or `DateTime` fields flipping the layout, and verify sizes with ObjectLayoutInspector or sharplab.io.
6. Prefer `[InlineArray(N)]` over `fixed` buffers: it's safe, bounds-checked, and can hold references.
7. `unmanaged` unlocks `T*`, `sizeof(T)`, and `stackalloc` in generic code, but unmanaged does not mean blittable.

## Connects To
- **Ch 2**: alignment, and false sharing of thread-static instances.
- **Ch 4**: value vs reference types, passing by reference, `StringBuilderCache` (a thread-static cache).
- **Ch 6**: stackalloc, unmanaged types, closures.
- **Ch 8**: handles, `!u -gcinfo` interior slots, eager root collection.
- **Ch 9**: the brick table and plug trees that resolve interior pointers.
- **Ch 12**: long weak references and the weak event pattern.
- **Ch 14**: `Span<T>`, data-oriented design.
- **ObjectLayoutInspector / sharplab.io (`Inspect.Heap`/`Stack`) / SOS `!dumpvc`, `!gchandles`, `!gcroot`**: layout and root inspection.
