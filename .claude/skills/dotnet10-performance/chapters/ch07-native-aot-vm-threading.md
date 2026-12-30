# Chapter 7: Native AOT, VM and Threading
<!-- source: performance-improvements-in-net-10.md lines 3123-3481 -->

## Core Idea
Beyond the JIT, .NET 10 makes the runtime itself cheaper and more robust. Native AOT binaries get smaller and pre-initialize more statics at build time. Runtime helpers move from native C to inlinable C#. The ThreadPool no longer deadlocks in a common sync-over-async starvation pattern. `Task.WhenAll` allocates less, and `Channel<T>` stops leaking working set when waits are canceled.

## Frameworks Introduced
- **Native AOT preinitialization**: the AOT toolchain interprets allow-listed static constructors at build time and bakes the resulting `static readonly` data into the binary. At run time the data is rehydrated, not recomputed, and the cctor may be trimmed.
  - New in .NET 10: spans sourced from arrays, such as `.AsSpan()`, no longer make preinitialization bail out (#107575). Access to static fields of other types, calls to methods on types with their own cctors, and pointer dereferences are now allowed (#114374).
  - Limits: only a filtered allow list of constructs is interpreted; arbitrary code still runs at startup.
- **Native AOT size reductions**:
  - Folding identical generic instantiation bodies (#117411) and better method-body deduplication (#117080).
  - Enumerators of every generic collection instantiation are no longer force-preserved by a reflection quirk (#117345).
  - "User-visible or not" metadata distinction extended from `MethodTable`s to generic methods (#112782), so more metadata is trimmed.
  - Boxed-enum support is no longer kept alive: `Thread`, `GC` and `CultureInfo` avoid boxing enums (#118718), and `RuntimeHelpers.CreateSpan` (used by collection expressions) no longer looks "reflected on" (#118832). A hello-world console app can now trim boxed-enum reflection support.
- **Runtime helpers rewritten in C#** (#108167, #109135): unboxing helpers such as `Unbox_Nullable` moved from native code into `System.Private.CoreLib`. This avoids native/managed transitions and lets the JIT inline and optimize them in the caller.
- **Funclet register contract** (#115284, x64): `catch`/`finally` funclets no longer save and restore non-volatile registers; the runtime does it. Funclet prologs and epilogs shrink, and entering and exiting EH handlers costs less.
- **Shared stub templates** (#114462): small executable stubs (jump points, call counters, patchable trampolines) share one read-only physical code page mapped many times, plus a per-stub writable data page. This cuts memory and startup work and improves I-cache locality.
- **ThreadPool local-queue flush before blocking** (opt-in #109841, on by default in .NET 10 via #112796): before a pool thread blocks waiting on a `Task`, it moves its entire local work queue to the global queue. Work the blocked thread depends on can then be picked up by other threads.
- **Other ThreadPool tweaks**: less spin-waiting on Arm (#115402); CPU-utilization checks run less often and the frequency is configurable (#112789); less lock contention when starting new pool threads (#108135).
- **`Volatile.ReadBarrier()` / `Volatile.WriteBarrier()`** (#107843): new half-fence APIs.
  - Read barrier = load-acquire, a "downward fence": later memory accesses cannot move before it.
  - Write barrier = store-release, an "upward fence": earlier memory accesses cannot move after it.
- **`Task.WhenAll` fast paths**: no temporary collection when buffering an `IEnumerable<Task>` (#110536); a single-task input returns that task itself (#117715).
- **Channels**: a new unbuffered channel implementation (#116097). Waiter queues are now linked lists instead of arrays (#116021), so canceled readers and writers are removed immediately instead of lingering until dequeued. The `AsyncOperation` waiter also got smaller: `ExecutionContext` and scheduler/context share one field, and the stored `CancellationToken` field was dropped.

## Key Concepts
- **Preinitialization**: build-time interpretation of static constructors in Native AOT, with results persisted in the binary's data.
- **Whole-program analysis**: Native AOT's reachability analysis; anything treated as "reflected on" forces metadata and code to be kept.
- **Funclet**: the small out-of-line code block implementing a `catch`/`finally` handler.
- **Stub**: a tiny runtime-generated machine-code thunk (trampoline, call counter, jump point).
- **ThreadPool local vs global queue**: pool threads push `Task`/`await` continuations to their own local queue (LIFO-priority). External threads push to the global queue. Idle threads check local, then global, then steal.
- **Sync over async**: blocking a thread (`.Wait()`, `.Result`) on an async operation; in the pool this can starve the very work it waits for.
- **Half fence**: a barrier that blocks reordering in one direction only. Acquire and release are the halves; `lock` enter is acquire and exit is release by spec.
- **`AsyncOperation`**: the pooled waiter object `Channel<T>` creates when a read or write must pend.

## Mental Models
- Think of the .NET 10 ThreadPool as "a thread about to block hands its private backlog to everyone". Sync-over-async still wastes a thread, but it no longer deadlocks behind a busy global queue.
- Think of Native AOT size as "what the whole-program analysis cannot prove unused". Generic methods that look reflected-on, and boxed enums, were hidden size anchors that .NET 10 removes.
- Use `Volatile.ReadBarrier`/`WriteBarrier` only when writing low-lock code and you can reason about acquire/release. Otherwise use `lock`, which in practice uses full fences on enter and exit.
- Use `Channel<T>` for producer/consumer hand-off. Canceling reads or writes on timeout is now safe for memory.

## Anti-patterns
- **Sync-over-async on pool threads (`task.Wait()`, `.Result`)**: still bad practice. .NET 10 mitigates the worst starvation deadlock, but the blocked thread is still lost and the pool must inject threads.
- **Custom "cancellable" queue wrappers around `Channel<T>` to avoid working-set growth**: no longer needed. .NET 10 removes canceled waiters immediately.
- **Special-casing `Task.WhenAll` for one task or materializing `IEnumerable<Task>` to an array first**: .NET 10 does both internally.
- **Avoiding `.AsSpan()` over static arrays in static constructors for AOT startup reasons**: preinitialization now handles array-backed spans.
- **Using full `Interlocked.MemoryBarrier()` where only acquire or release ordering is needed**: in expert low-lock code, the half fences say exactly what you mean.
- **Assuming `lock` contents can never be reordered across its boundaries in either direction**: by spec, `lock` only gives half fences. Code before or after the `lock` may legally move into it; today's implementation happens to use full fences.

## Code Examples
```csharp
// Sync-over-async starvation repro: .NET 9 hangs, .NET 10 completes in ~4 ms
int numThreads = Environment.ProcessorCount;
ThreadPool.SetMaxThreads(numThreads, 1);

// noise: keep the global queue flooded
new Thread(() =>
{
    while (true)
    {
        for (int i = 0; i < 10_000; i++)
        {
            ThreadPool.QueueUserWorkItem(_ => Thread.SpinWait(1));
        }

        Thread.Yield();
    }
}) { IsBackground = true }.Start();

for (int i = 0; i < numThreads; i++)
{
    ThreadPool.QueueUserWorkItem(_ =>
    {
        start.Wait();
        TaskCompletionSource tcs = new();
        const int LocalItemsPerThread = 4;
        var remaining = LocalItemsPerThread;
        for (int j = 0; j < LocalItemsPerThread; j++)
        {
            Task.Run(() =>                       // goes to THIS thread's local queue
            {
                Thread.SpinWait(100);
                if (Interlocked.Decrement(ref remaining) == 0)
                {
                    tcs.SetResult();
                }
            });
        }

        tcs.Task.Wait();                         // blocks on work in its own local queue
        allDone.Signal();
    });
}
```
- **What it demonstrates**: the starvation shape the .NET 10 local-queue flush fixes. The `start` and `allDone` events and the timing code are trimmed.

```csharp
// Canceled channel reads: unbounded working-set growth on .NET 9, flat on .NET 10
Channel<int> c = Channel.CreateUnbounded<int>();

for (int i = 0; ; i++)
{
    CancellationTokenSource cts = new();
    var vt = c.Reader.ReadAsync(cts.Token);
    cts.Cancel();
    await ((Task)vt.AsTask()).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    if (i % 100_000 == 0)
    {
        Console.WriteLine($"Working set: {Environment.WorkingSet:N0}b");
    }
}
```
- **What it demonstrates**: reader-heavy, timed-out waits with no writers. This is the unbalanced workload where array-backed waiter queues kept canceled operations alive.

## Reference Tables
| Method | Runtime | Mean | Ratio | Allocated | Alloc Ratio |
| --- | --- | --- | --- | --- | --- |
| `Task.WhenAll(IEnumerable<Task>)` (2 tasks via LINQ) | .NET 9.0 | 216.8 ns | 1.00 | 496 B | 1.00 |
| `Task.WhenAll(IEnumerable<Task>)` (2 tasks via LINQ) | .NET 10.0 | 181.9 ns | 0.84 | 408 B | 0.82 |
| `Task.WhenAll([t.Task])` (single task) | .NET 9.0 | 72.73 ns | 1.00 | 144 B | 1.00 |
| `Task.WhenAll([t.Task])` (single task) | .NET 10.0 | 33.06 ns | 0.45 | 72 B | 0.50 |

| Method | Runtime | Mean | Ratio | Code Size |
| --- | --- | --- | --- | --- |
| Unbox (`(T?)o` to nullable generic struct) | .NET 9.0 | 1.626 ns | 1.00 | 148 B |
| Unbox (`(T?)o` to nullable generic struct) | .NET 10.0 | 1.379 ns | 0.85 | 148 B |

The only codegen difference is `call CORINFO_HELP_UNBOX_NULLABLE`, which became `call CastHelpers.Unbox_Nullable(...)`, a managed helper.

| Scenario | .NET 9 | .NET 10 |
| --- | --- | --- |
| ThreadPool sync-over-async repro | `Timed out after 20002ms` | `Completed: 4ms` |
| Channel canceled-read loop, working set | 31.6 MB growing past 1.53 GB | 33 MB, flat at ~46 MB |

## Worked Example
**ThreadPool starvation from sync-over-async.**

1. Setup: the pool is capped at `ProcessorCount` threads. A noise thread floods the global queue with 10,000 tiny items per pass.
2. Each of `ProcessorCount` pool work items calls `Task.Run` 4 times. Because the caller is a pool thread, those 4 items go to its local queue. It then blocks on `tcs.Task.Wait()` until all 4 complete.
3. **.NET 9**: every pool thread is blocked. Each thread's 4 dependent items sit in a local queue that only that thread services first. Other threads would only steal them after the global queue drains, which never happens because the noise thread keeps refilling it. The highest-priority work has become the lowest-priority work. Result: `Timed out after 20002ms`.
4. **.NET 10**: when a pool thread is about to block waiting on a `Task`, it moves its whole local queue to the global queue first (#109841, default since #112796). The dependent items compete fairly with the noise and get processed. Result: `Completed: 4ms`.
5. **Lesson**: upgrading removes this deadlock class, but the fix is to remove sync-over-async. The mitigation only covers blocking on a `Task`, and it still costs a blocked thread.

## Key Takeaways
1. Upgrade services with residual sync-over-async (`.Result`, `.Wait()` on pool threads) to .NET 10 for the starvation mitigation. Keep removing the blocking calls anyway.
2. Use `Channel<T>` with per-operation cancellation and timeouts freely. In .NET 10, canceled waiters no longer accumulate, and waiter objects are smaller.
3. Pass `IEnumerable<Task>` or single-element collections to `Task.WhenAll` directly. .NET 10 avoids the extra buffer and short-circuits a single task.
4. For Native AOT, keep static initialization to simple data (arrays, spans over arrays, cross-type static reads) so the build-time preinitializer can bake it in. Measure binary size after upgrading; generic deduplication and boxed-enum trimming shrink it without code changes.
5. Reach for `Volatile.ReadBarrier`/`WriteBarrier` only in expert low-lock code needing acquire/release ordering. Otherwise use `lock` or `Interlocked`.
6. Expect cheaper exception-handler entry and exit on x64 (smaller funclets), and lower stub memory at startup, with no code changes.

## Connects To
- **Ch 5 / Ch 6**: Native AOT uses the same JIT at build time, so all inlining, folding and codegen improvements apply to AOT binaries.
- **Ch 8**: reflection and metadata, which drive what Native AOT must preserve.
- **Ch 9**: collection expressions build spans through `RuntimeHelpers.CreateSpan`, now AOT-trimming friendly.
- **Ch 11**: async I/O completions run on the ThreadPool, so starvation fixes help networking servers.
- **Ch 13**: diagnostics. Stack-trace generation for profiling large multi-threaded apps also improved (#117218, #116031).
- **Should I expose synchronous wrappers for asynchronous methods?**: https://devblogs.microsoft.com/dotnet/should-i-expose-synchronous-wrappers-for-asynchronous-methods/
- **An Introduction to System.Threading.Channels**: https://devblogs.microsoft.com/dotnet/an-introduction-to-system-threading-channels/

## Key PRs
- `dotnet/runtime#107575`, `#114374`: Native AOT preinitialization handles array-backed spans, cross-type statics, cctor-bearing types and pointer dereferences.
- `dotnet/runtime#117411`, `#117080`: fold and deduplicate identical generic method bodies in Native AOT.
- `dotnet/runtime#118832`: `RuntimeHelpers.CreateSpan` no longer forces boxed-enum reflection support.
- `dotnet/runtime#108167`, `#109135`: runtime helpers (unboxing) rewritten from C to C#.
- `dotnet/runtime#115284`: x64 funclets no longer save or restore non-volatile registers.
- `dotnet/runtime#114462`: shared read-only stub code page templates.
- `dotnet/runtime#109841`, `#112796`: ThreadPool flushes the local queue to the global queue before blocking on a `Task` (default on).
- `dotnet/runtime#107843`: `Volatile.ReadBarrier` / `Volatile.WriteBarrier`.
- `dotnet/runtime#110536`, `#117715`: `Task.WhenAll` enumerable buffering and single-task fast path.
- `dotnet/runtime#116021`, `#116097`: linked-list channel waiter queues; unbuffered channel.
