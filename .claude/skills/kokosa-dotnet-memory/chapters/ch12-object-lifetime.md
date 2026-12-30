# Chapter 12: Object Lifetime

## Core Idea
The GC owns object lifetime; you own resource lifetime. Prefer explicit cleanup (IDisposable/`using`) and SafeHandle, and treat finalizers as a costly, unreliable safety net. Finalizers don't reclaim memory, and in practice they *extend* object lifetime.

## Frameworks Introduced
- **Rule 25 – Avoid Finalizers**: Applies to general code and is important for high-performance code. Explicit cleanup is almost always possible. Correct finalizers are hard (reentrancy, multithreading, partial execution or none at all) and costly (slow allocation, forced promotion, queue upkeep).
  - When to use: whenever you're tempted to write `~T()`.
  - How: first pick an alternative: **SafeHandle**, the **Disposable pattern**, or **critical finalization** (when release is crucial). If a finalizer is unavoidable:
    - Wrap only unmanaged resources, with no managed references, to limit promotion.
    - Don't allocate inside it (OOM risk).
    - Verify you own the resource; a constructor that threw still gets finalized.
    - Assume no thread context, and never block or lock.
    - Wrap the body in try/catch so nothing escapes.
    - Don't call virtual members.

    Related: Scenario 12-1.
- **Rule 26 – Prefer Explicit Cleanup**: Applies to general code and is important for high-performance code. Deterministic cleanup is well defined and as early as possible. The cost is that developers must release what they initialize.
  - When to use: any type owning a resource, or needing an explicit scope (logging, tracing, profiling).
  - How: implement IDisposable (IAsyncDisposable since .NET Core 3.0) and do cleanup in Dispose. Consume with `using` / `await using`. Enforce it with ReSharper/VS analyzers and PR review.
- **Disposable pattern (authors' variant)**: rename the confusing `Dispose(bool disposing)` to `Cleanup(bool fromFinalizer)`.
  - When to use: a type that directly holds an unmanaged resource and needs a finalizer safety net.
  - How:
    - Guard with an `_isReleased` flag so cleanup runs once.
    - Always release unmanaged resources.
    - Dispose IDisposable fields only when *not* called from the finalizer.
    - `Dispose()` calls `Cleanup(false)` and then `GC.SuppressFinalize(this)`. The finalizer calls `Cleanup(true)`.
    - Public members throw `ObjectDisposedException` once released.

    Dispose must be idempotent, call the base Dispose, and not throw (except on OOM-class errors).
- **SafeHandle wrapper**:
  - When to use: always, instead of a bare `IntPtr`, a custom finalizer, or `HandleRef`/`HandleCollector`.
  - How:
    - Derive from `SafeHandle`, `SafeHandleZeroOrMinusOneIsInvalid` or `SafeHandleMinusOneIsInvalid`.
    - Override `IsInvalid` and `ReleaseHandle`, and set the value with `SetHandle`.
    - Use the SafeHandle type in P/Invoke signatures.
    - The owner then needs only Dispose.

    Prefer the built-ins (`SafeFileHandle`, `SafeWaitHandle`, `SafeProcessHandle`, `SafeRegistryHandle`, `SafePipeHandle`, `SafeMemoryMappedFile/ViewHandle`, `SafeNCrypt*Handle`). If you need `DangerousGetHandle`, bracket it with `DangerousAddRef`/`DangerousRelease`.
- **Hidden finalizer (nested holder, as in `Timer`'s `TimerHolder`)**:
  - When to use: outsiders must not be able to call `SuppressFinalize` or `ReRegisterForFinalize` on your type.
  - How: a `sealed`, non-finalizable public class owns a private, finalizable holder that cleans up the parent.
- **Weak eviction cache** (`StrongToWeakReference<T>`):
  - When to use: keep an item for a set time, and longer only while it is still in use.
  - How: entries start strong. A periodic `DoWeakEviction` makes expired entries weak and drops dead ones. A cache hit calls `MakeStrong`.
- **Weak event pattern**:
  - When to use: only when the source outlives, and is independent of, its listeners.
  - How: a proxy subscribes to the source, holds weak references to the listeners, and forwards events to live ones. In WPF: `WeakEventManager<TSource,TArgs>.AddHandler(source, "Event", handler)`. Otherwise unsubscribe with `-=`.
- **"Ultimate explicit GC" idiom**: `GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();`. The first GC finds fReachable objects, the wait runs their finalizers, and the second GC reclaims them. `GC.GetTotalMemory(true)` loops this until the result changes by less than 5%, up to 20 full blocking GCs.

## Key Concepts
- **Non-deterministic vs deterministic finalization**: GC-driven cleanup "at some point" (a finalizer, implicit) vs. cleanup you call (Dispose, explicit).
- **Finalization queue**: generational groups (gen0/1/2, LOH, POH) of *all live* finalizable objects, registered at allocation.
- **fReachable queue**: finalizable objects found dead at the end of the Mark phase. They act as roots until the single **finalizer thread** runs `Finalize`. The queue has critical and normal parts.
- **Finalization array**: one gapless array (100 entries initially, grows by 20%) that holds both queues, separated by fill pointers. Registration takes a lock and shifts entries. `GC.SuppressFinalize` only sets the `BIT_SBLK_FINALIZER_RUN` header bit, so it is cheap.
- **Critical finalizer**: a finalizer on a `CriticalFinalizerObject` subclass. It is pre-JITted, runs even on rude unload or abort, and runs after the normal finalizers of the same batch.
- **Resurrection**: a finalizer re-roots `this`. It runs again only after `GC.ReRegisterForFinalize(this)`.
- **Short vs long weak handle**: a short handle is zeroed before finalization; a long one tracks resurrection.
- **Handle-recycling attack**: a handle is closed while still in use, and the OS reuses its value for a new resource. SafeHandle's reference counting defers the close.

## Mental Models
- Think of a finalizer as a *side effect*, not memory reclamation. Neither `~T()` nor `Dispose()` frees managed memory.
- Think of a finalizer as a *promotion ticket*: the object survives at least one extra GC of its generation, so a gen1 object may need a gen2 GC to die.
- Ask two separate ownership questions: memory belongs to the GC; the resource belongs to you, through Dispose plus a SafeHandle safety net.
- Use weak references to *observe without owning*: listeners, caches, and reachability checks in tests (`WeakReference.IsAlive`).

## Anti-patterns
- **"Dispose frees memory"**: Dispose is language-level only.
- **Touching other finalizable objects in a finalizer** (owned streams, an injected `ILogger`): order is undefined, so they may already be finalized.
- **Finalizer racing with eager root collection**: the JIT treats `this` as dead after its last use, so the finalizer closes a stream that a local copy still uses, causing `ObjectDisposedException` (Listing 12-5). Use SafeHandle; `GC.KeepAlive(this)` works but clutters the code.
- **Exceptions escaping a finalizer**: by default they kill the process.
- **Slow or blocking finalizers**: there is one finalizer thread. If allocation outpaces finalization, the fReachable queue grows without bound.
- **Finalizers on high-allocation-rate types**: allocation becomes about 40× slower, plus extra gen1 GCs.
- **Resurrection-based pools ("EvilPool")**: objects reach gen2 and return only at rare gen2 GCs. Use `ArrayPool<T>`-style explicit pools.
- **HandleRef/HandleCollector, or finalizers on structs**: the former are legacy; the runtime ignores struct finalizers.
- **Unsubscribed events, especially static ones**: the delegate's `_target` roots the listener.
- **`if (wr.IsAlive) use(wr.Target)`**: a race. Use the atomic `WeakReference<T>.TryGetTarget`.

## Code Examples
```csharp
class FileWrapper : IDisposable
{
    private bool _isReleased;
    private IntPtr _handle;                       // raw unmanaged resource
    protected virtual void Cleanup(bool fromFinalizer)
    {
        if (_isReleased) return;                  // run once
        _isReleased = true;
        if (_handle != IntPtr.Zero) { Unmanaged.CloseHandle(_handle); _handle = IntPtr.Zero; }
        if (fromFinalizer) return;                // never touch managed objects from finalizer
        // dispose IDisposable fields here
    }
    ~FileWrapper() => Cleanup(true);
    public void Dispose() { Cleanup(false); GC.SuppressFinalize(this); }
    public int UseMe() { ObjectDisposedException.ThrowIf(_isReleased, this); /*...*/ return 0; }
}
```
- **What it demonstrates**: the authors' Disposable pattern: a `fromFinalizer` flag, a run-once guard, unmanaged resources always released, and SuppressFinalize after Dispose.

```csharp
class CustomFileSafeHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    private CustomFileSafeHandle() : base(ownsHandle: true) { }   // used by P/Invoke marshaller
    internal CustomFileSafeHandle(IntPtr existing, bool ownsHandle) : base(ownsHandle)
        => SetHandle(existing);
    protected override bool ReleaseHandle() => Unmanaged.CloseHandle(handle);
}
// P/Invoke takes the typed handle; marshaller calls DangerousAddRef/Release around the call
[DllImport("kernel32.dll", SetLastError = true)]
static extern bool ReadFile(CustomFileSafeHandle hFile, [Out] byte[] buffer,
    uint toRead, out uint read, IntPtr overlapped);
// Owning FileWrapper: no finalizer; Dispose() => _handle?.Dispose();
```
- **What it demonstrates**: you override only `IsInvalid`/`ReleaseHandle`, P/Invoke stays strongly typed, the handle stays alive across calls, and the owner needs no finalizer.

## Reference Tables

| Mechanism | Timing | Reliability / cost | Use for |
|---|---|---|---|
| Finalizer `~T()` | Finalizer thread, after a GC (or at shutdown) | Unordered, may not run, ~40× slower allocation, extra promotion | Last-resort safety net |
| Critical finalizer | Same, after the normal finalizers | Pre-JITted, survives rude unload or abort | Crucial releases (rarely derive directly) |
| `IDisposable`/`IAsyncDisposable` + `using` | Deterministic, at end of scope | No runtime cost; relies on discipline | Default (Rule 26) |
| Disposable pattern | Deterministic, plus a fallback | Finalizer cost unless suppressed | Raw unmanaged fields |
| `SafeHandle` | Dispose, or critical finalizer fallback | Reference-counted, kept alive in P/Invoke, defeats recycling | Any OS handle (preferred) |

| Weak kind | API | Zeroed | Resurrected target |
|---|---|---|---|
| Short | `GCHandleType.Weak`, `WeakReference(o, false)`, `WeakReference<T>` | Before finalizers run | Stays null |
| Long | `GCHandleType.WeakTrackResurrection`, `trackResurrection: true` | When the object is really reclaimed | Still valid |

Allocation benchmark (32 B object): 2.777 ns non-finalizable vs. 132.138 ns finalizable. Only the finalizable version triggers gen1 GCs.

| Diagnostic | Shows | Caveat |
|---|---|---|
| Counters `Finalization Survivors`, `Promoted Finalization-Memory from Gen 0` (`GCHeapStats_V1`) | Objects/bytes moved to fReachable in the last GC | Covers all generations despite the name; doesn't show the backlog |
| Events `FinalizersStart`/`FinalizeObject`/`FinalizersStop` (PerfView ".NET", `dotnet-trace --profile gc-verbose`) | Finalizer thread timing | No fReachable-size counter exists |
| `!finalizequeue [-allReady]`, SOSEX `!finq`/`!frq -stat` | Per-generation finalizable objects plus "Ready for finalization" (fReachable) | PerfView snapshots omit fReachable roots |

## Worked Example
**Scenario 12-1 – Finalization memory leak.** *Problem:* `# Bytes in all Heaps` and `Gen 2 heap size` grow steadily. *Repro:* every 100 ms the app allocates an `EvilFinalizableClass` whose finalizer sleeps 10 s, then calls `GC.Collect()`. *Analysis:*
1. The finalization counters are flat: one 24-byte object promoted per GC. They track promotions, not the backlog.
2. PerfView FinalizeObject events show 10 s gaps and no `FinalizersStop` after the first batch.
3. In a dump, `!finalizequeue` reports "Ready for finalization 5175 objects". `!finalizequeue -allReady` (or `!frq -stat`: 5,175 objects, 124,200 bytes) attributes them all to `EvilFinalizableClass`. A second dump shows the count growing.

*Conclusion:* the finalizable allocation rate exceeds the finalization rate. Remove the finalizer, or make it trivial.

- Other scenarios:
  - **Scenario 12-2 – Leak via events**: take two `dotnet gcdump collect -p <pid>` snapshots after warm-up. In PerfView, use Diff ➤ With baseline; the RefTree shows 300+ `ChildWindow` and `SettingsChangedEventHandler` instances. VS "Compare With Baseline" Paths to Root shows MainWindow's event holding them.

## Key Takeaways
1. Default to IDisposable + `using`. Dispose is about resources, never memory.
2. Wrap every OS handle in a (built-in) SafeHandle. Owners then need no finalizer and get keep-alive during P/Invoke.
3. A finalizer means slow allocation, an extra promotion, and queue upkeep on a single thread. Keep any finalizer tiny, non-blocking, and exception-proof.
4. Diagnose finalization backlogs with `!finalizequeue -allReady` and the Finalizers* events, not the counters.
5. Use `WeakReference<T>.TryGetTarget`. Pick short vs. long depending on whether resurrection matters.
6. Events root listeners. Unsubscribe explicitly, and reserve weak events for long-lived sources.

## Connects To
- **Ch 6**: finalizable types take the slow allocation path. `ArrayPool<T>` replaces resurrection pools.
- **Ch 7**: reference counting with `using` (Listing 7-3).
- **Ch 8**: eager root collection, handles, and the Mark phase (short weak handles nulled before the finalization scan, long ones after).
- **Ch 13**: dependent handles and `ConditionalWeakTable` act as long weak references and back WPF's WeakEventManager.
- **Ch 15**: `GC.WaitForPendingFinalizers`, `ReRegisterForFinalize`, `AddMemoryPressure`/`RemoveMemoryPressure`.
- **Java `Cleaner`/`PhantomReference`**: Java deprecated `finalize()` in Java 9, the same lesson.
- **RAII (C++)**: `using` is .NET's scope-bound ownership.
