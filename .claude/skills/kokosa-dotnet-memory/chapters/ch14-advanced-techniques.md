# Chapter 14: Advanced Techniques

## Core Idea
Span<T>, Memory<T>, Unsafe/MemoryMarshal, data-oriented design and System.IO.Pipelines enable zero-copy, allocation-free, cache-friendly code. They belong in infrastructure code (libraries, parsers, serializers, networking), never in business logic. The chapter's only implicit rule: do not over-engineer.

## Frameworks Introduced
- **Span<T> and Memory<T> Guidelines** (the authors' four rules)
  - When to use: designing any API over contiguous memory.
  - How:
    1. Use Span<T>/Memory<T> in high-performance, general-purpose code, not throughout the domain layer.
    2. Prefer Span<T> over Memory<T> as a parameter, because it is faster and covers more memory kinds. Use Memory<T> only where spans are forbidden: async code, fields, the heap.
    3. Prefer the read-only variants: a `ReadOnlySpan<T>` parameter accepts both Span<T> and ReadOnlySpan<T>.
    4. IMemoryOwner<T>/MemoryManager<T> is about ownership. Exactly one holder calls Dispose, and a type that stores an owner must itself be IDisposable.
- **IMemoryOwner<T> ownership semantics**
  - When to use: Memory<T> wraps pooled or native memory that needs an explicit release.
  - How: rent through `MemoryPool<T>.Shared.Rent(n)`. Either scope it with `using` inside one method, or pass it to a method or constructor, which becomes the *new owner* and must dispose it or pass it on. Arrays and strings need no owner, because the GC is the implicit owner.
- **Stack-or-pool local buffer**
  - How: if `size < StackAllocSafeThreshold` (128), use `stackalloc`; otherwise use `ArrayPool<T>.Shared.Rent`. Keep the rented array in its own variable so it can be returned. Since C# 11, an `unsafe` method may assign `stackalloc` to a span declared earlier (warning CS9080 instead of an error).
- **ValueStringBuilder pattern** (internal to CoreLib)
  - How: a ref struct over a `Span<char>` that starts as a stackalloc buffer. It grows by renting from `ArrayPool<char>`. There is no IDisposable, so call `Dispose()` explicitly to return the pooled array.
- **Data-oriented design: tactical vs strategic**
  - When to use: high-volume hot paths where every millisecond counts (trading, big data and search, games, ML) and memory access, not the CPU, is the bottleneck.
  - **Tactical** (local, and fits into existing OOP code):
    - *Design types to fit as much relevant data as possible in the first cache line*.
    - *Design data to fit into lower cache levels*.
    - *Design data that allows easy parallelization* (watch for false sharing).
    - *Avoid nonsequential memory access, especially random*. Prefer `T[]` of structs.
    - These apply Ch 2's Rule 2 (Random Access Should Be Avoided) and Rule 3 (Improve Spatial and Temporal Data Locality).
  - **Strategic** (an architecture-level change of mindset):
    - Move from AoS (array-of-structures) to SoA (structure-of-arrays).
    - Flatten trees into a `ValueNode{Value, Parent}[]` processed in one linear loop. Use pre-order DFS if a node depends on its parent, post-order if it depends on its children.
    - Entity Component System.
- **Entity Component System (ECS)**: composition over inheritance, laid out SoA-style.
  - *Entity*: a readonly struct holding only an Id.
  - *Component*: a data-only struct, stored densely in one array per component type (for example, `ComponentManager<T>` with ref-returning lookup).
  - *System*: holds the logic and iterates over the entities that have the required components (MoveSystem needs Position plus Movable).
  - The main loop runs each system in turn. Production implementations: Entitas, Unity ECS.
- **Pipelines zero-copy protocol**
  - Writer: `GetSpan`/`GetMemory(sizeHint)` → write → `Advance(exactBytesWritten)` → `FlushAsync`.
  - Reader: `ReadAsync` → walk the `ReadOnlySequence<byte>` segments → `AdvanceTo(consumed, examined)`.
  - Call `Complete()` on each side when it is done.
- **Accept external buffers**: library classes such as serializers should accept caller-supplied buffers, pools or owners.

## Key Concepts
- **Span<T>**: a ref struct (.NET Core 2.1+) holding a managed (possibly interior) reference plus a length. It works over arrays, stackalloc memory, native memory and strings, and slicing it allocates nothing.
- **ReadOnlySpan<T>**: the immutable view. `string.AsSpan().Slice()` is a non-allocating `Substring`.
- **Memory<T>**: a non-ref struct (`object _object, int _index, int _length`). It can live on the heap and in async state machines, but cannot wrap stackalloc memory and has no indexer. Use it through `.Span`, `Slice`, or the allocating `ToArray`/`ToString`. Think of it as a span factory.
- **IMemoryOwner<T>**: an `IDisposable` exposing `Memory<T> Memory`.
- **MemoryManager<T>**: an abstract owner for native or custom memory. It provides `GetSpan()` and the IPinnable `Pin`/`Unpin` behind `Memory<T>.Pin()` → `MemoryHandle`.
- **"Slow" vs "fast" span**: slow span (.NET Framework, System.Memory) uses `Pinnable<T>` plus a byte offset. Fast span uses a runtime byref field (the internal `ByReference<T>`, now C# 11 ref fields).
- **Unsafe / MemoryMarshal**: `Unsafe` wraps IL that C# cannot express and is callable from code not marked unsafe. `MemoryMarshal` adds helpers such as `AsBytes`, `Cast`, `TryGetArray` and `GetReference`.
- **Consumed vs examined**: *consumed* bytes are finished and released. Bytes between consumed and examined have been seen but were insufficient, so they come back with new data on the next `ReadAsync`.

## Mental Models
- Think of **Span<T> as an interior pointer plus a length that may never reach the heap**. All its limits follow from that: no boxing, no class fields, no async locals.
- Use **SoA when an algorithm touches a few fields of millions of records**. The "customer" becomes an index into dense, prefetchable arrays.
- Think of the **pipeline reader as a cursor with two markers**: consumed means "done with this", examined means "looked this far, need more".

## Anti-patterns
- **`span = size < N ? stackalloc T[size] : ArrayPool<T>.Shared.Rent(size)`**: you can never return the array, because a span cannot give back its original array.
- **Span<T> in async methods** (CS4012): use (ReadOnly)Memory<T> at the async boundary and spans in synchronous helpers or static local functions.
- **Returning a span over stackalloc memory** (CS8352), or over `AllocHGlobal` memory that is never freed.
- **Exposing rented buffers from public methods**: callers then have to know to `Return` them.
- **Pipelines with `ToArray()` or sync-over-async**: the first allocates and copies, defeating the zero-copy design. The second (`.GetAwaiter().GetResult()`) kills scalability.
- **`Advance()` past what you wrote**: pooled blocks are reused and not zeroed, so the reader sees garbage (`1,2,0,0,3,4,0,0`).
- **`Unsafe.As` to dodge the type system**: reinterpreting a `long` as a string reference leads to an AccessViolationException or a runtime crash.
- **Span/Memory in the business layer**: it destroys domain expressiveness.
- **Sharing one IMemoryOwner<T> across holders**: leads to double disposal or use-after-return.

## Code Examples
```csharp
public unsafe void UseSpanWiselyAndConcisely(int size)
{
    Span<int> span;
    int[] array = null;
    if (size < StackAllocSafeThreshold)   // 128
        span = stackalloc int[size];      // C# 11: warning CS9080, not an error
    else
        span = array = ArrayPool<int>.Shared.Rent(size);
    for (int i = 0; i < size; ++i) Console.WriteLine(span[i]);
    if (array != null) ArrayPool<int>.Shared.Return(array);
}
```
- **What it demonstrates**: one code path over two kinds of storage, with the rented array tracked so it can be returned.

```csharp
using (IMemoryOwner<int> owner = MemoryPool<int>.Shared.Rent(128))
{
    Memory<int> memory = owner.Memory;   // storable, async-friendly
    await ConsumeMemoryAsync(memory);
    ConsumeSpan(memory.Span);            // fast local access
}   // Dispose returns the array to ArrayPool<int>.Shared
// a class that stores an IMemoryOwner<T> becomes its owner, so it must be IDisposable too
```
- **What it demonstrates**: method-scoped ownership of pooled memory exposed as Memory<T>.

```csharp
static async Task Process(PipeReader reader)
{
    ReadResult result = await reader.ReadAsync();
    ReadOnlySequence<byte> buf = result.Buffer;
    SequencePosition consumed = buf.Start, examined = buf.End;
    if (buf.IsSingleSegment) Consume(buf.First.Span);
    else foreach (ReadOnlyMemory<byte> seg in buf) Consume(seg.Span);
    // a parser moves `consumed` past the last full message (e.g., after '\n')
    reader.AdvanceTo(consumed, examined);
}
static void Write(PipeWriter w) { var s = w.GetSpan(2); s[0] = 1; s[1] = 2; w.Advance(2); }
```
- **What it demonstrates**: zero-copy reads over pooled segments, and an exact-count write into pooled memory (followed by `FlushAsync`).

## Reference Tables
| Type | Kind | Heap / async / class field | Wraps stackalloc | Ownership |
|---|---|---|---|---|
| Span<T> / ReadOnlySpan<T> | ref struct | No | Yes | None (borrowed view) |
| Memory<T> / ReadOnlyMemory<T> | struct | Yes | No | GC (array, string) or an owner |
| IMemoryOwner<T> | interface, IDisposable | Yes | No | Single explicit owner calls Dispose |
| MemoryManager<T> | abstract class | Yes | No | Owns native/custom memory; GetSpan, Pin/Unpin |

| Unsafe group | Methods |
|---|---|
| Casting | `AsPointer`, `AsRef`, `As<TFrom,TTo>`, `Unbox`, `BitCast` |
| Pointer arithmetic | `Add`, `Subtract`, `AddByteOffset`, `SubtractByteOffset` |
| Informative | `SizeOf`, `ByteOffset`, `IsAddressGreaterThan/LessThan`, `AreSame`, `IsNullRef` |
| Memory access | `Read`, `Write`, `Copy`, `CopyBlock`, `InitBlock` |

**Slow vs fast span**, benchmarked on a 128-byte indexer loop:
- Fast span on .NET 8: 50.66 ns, against 63.23 ns for a plain array.
- Slow span on .NET Framework 4.8: 96.56 ns, against 66.49 ns for an array (about 50% slower).
- Fast span wins because of a smaller struct, simple ref arithmetic, and JIT bounds-check elimination.

Pipelines are available on .NET Framework 4.6.2+ and .NET 6+. Create one with `new Pipe(new PipeOptions(MemoryPool<byte>.Shared))`. `GetMemory(2)` returned a 4096-byte block.

## Worked Example
**Customer scoring, called millions of times per second.** The OOP `Customer` class scatters `earnings`, `dateOfBirth`, `isSmoking` and `scoring` among other fields. Automatic layout puts the rarely used `HealthData`/`AuxiliaryData` references first, so the hot fields miss the first cache line. A `List<Customer>` also points to objects scattered across the GC heap.
1. *Tactical*: convert it to `[StructLayout(LayoutKind.Sequential)] struct CustomerValue`:
   - replace the references with int ids, which also cuts GC marking work;
   - replace `DateTime` with `long DateOfBirthInTicks`, because DateTime forces Auto layout;
   - put the four hot fields first.
2. Store the structs in an array. Data becomes contiguous and prefetchable, but cold fields still pollute the cache lines.
3. *Strategic*: switch to SoA, with `double[] Scoring, Earnings; DateTime[] DateOfBirth; bool[] IsSmoking`. One loop computes `Scoring[i] = Earnings[i] * (IsSmoking[i] ? 0.8 : 1.0) * ProcessAge(DateOfBirth[i])`.

Result: every cache line carries only relevant data, the prefetcher streams each array, and future algorithms over other fields benefit too. The cost: there is no longer a "Customer" object.

## Key Takeaways
1. Accept `ReadOnlySpan<T>` in synchronous APIs. One overload replaces the string, substring and char* variants, with no copies.
2. Cross async boundaries with `ReadOnlyMemory<T>`, and drop to `.Span` inside synchronous helpers.
3. Give every pooled buffer exactly one owner that returns it: an IMemoryOwner<T> or a separate array variable, never a bare span.
4. Use Unsafe and MemoryMarshal only in tightly controlled low-level code. Prefer the MemoryMarshal helpers over raw `Unsafe.As`.
5. Fix data layout before algorithms: hot fields first, structs over classes, SoA for batch work, flattened trees.
6. With pipelines, use GetSpan/GetMemory, Advance with exact counts, and AdvanceTo(consumed, examined). Never ToArray.

## Connects To
- **Ch 2**: cache lines, prefetching and false sharing, plus Rules 2 and 3, which drive tactical design.
- **Ch 4**: locality of arrays of structs, and string immutability (the reason for `ReadOnlySpan<char>`).
- **Ch 8/9**: fast span is an interior pointer (plug traversal, negligible cost). `Memory<T>.Pin` connects to the pinning costs covered there.
- **Ch 13**: ref structs and ref fields, stackalloc, ArrayPool, and layout rules.
- **Ch 15**: `GetAllocatedBytesForCurrentThread` lets a test assert that slicing allocates nothing.
- **Kestrel HttpParser**: zero-copy line parsing using consumed/examined positions.
