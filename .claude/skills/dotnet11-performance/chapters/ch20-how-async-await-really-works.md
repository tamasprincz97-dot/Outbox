# Chapter 20: Background: How async/await Really Works
<!-- source: related/how-async-await-really-works.md lines 1-1994 (Stephen Toub, 2023) -->

## Core Idea
`async`/`await` rests on three parts: a universal promise type (`Task`) with built-in continuations; a compiler that rewrites a method into a resumable state machine (the iterator transform reused); and pattern-based builders and awaiters that the core library can keep optimizing without recompiling your code. Each `await` on an incomplete operation costs something: the state machine moves to the heap, a task is created, `ExecutionContext` is captured, and a continuation is queued. Knowing where each cost comes from tells you what .NET Core already removed and what runtime async (Ch 3) removes next.

## Frameworks Introduced
- **APM (Begin/End, `IAsyncResult`)**: `BeginX(args, AsyncCallback, state)` returns an `IAsyncResult`, and `EndX(iar)` returns the result or throws.
  - Stack-dive problem: Begin may invoke the callback synchronously when the operation completes synchronously (common with buffered streams and kernel-buffered sockets). Recursion can then overflow the stack.
  - Fix: the immutable `CompletedSynchronously` flag. If true, the *caller* does the continuation work and the callback does nothing. `IsCompleted` is a separate flag that moves from false to true.
  - Limits: no shared `IAsyncResult` implementation, the continuation must be known *before* the operation starts, and no generic combinators exist. Loops become "callback soup".
- **EAP (`XAsync` method + `XCompleted` event)**: completion events are posted to the `SynchronizationContext` captured at start (`AsyncOperationManager`/`AsyncOperation`). Calls `OperationStarted`/`OperationCompleted`. Short-lived; its lasting legacy is `SynchronizationContext`.
- **`Task` (promise/future)**: a data structure for eventual completion (result or exception) with a built-in continuation list, guarded so that a continuation runs whether it is attached before, after or during completion. Because continuations attach *after* start, combinators such as `WhenAll`, `Run` and `Delay` become simple. The producer side is split out into `TaskCompletionSource`, the same split as `CancellationToken` and `CancellationTokenSource`.
- **`ValueTask<TResult>` / `IValueTaskSource<TResult>`**: a struct that holds either a `TResult` (synchronous completion, no allocation) or an `object` (`Task<TResult>` or a poolable `IValueTaskSource<TResult>`). Sources can move back and forth between complete and incomplete, so a `ValueTask` must be consumed exactly once (CA2012). `Socket` caches one source for receive and one for send. Non-generic `ValueTask` pays off only with `IValueTaskSource` pooling, since `Task.CompletedTask` already covers synchronous completion.
- **Iterators as coroutines**: `yield return` compiles into a class whose `MoveNext` is a `switch` over a `<>1__state` field, with locals lifted into fields. If you yield `Task`s and let a driver call `MoveNext` from each task's continuation (`IterateAsync`), you have async/await. About 95% of the compiler logic for iterators and async is shared.
- **Compiler async transform**: a stub entry method plus a `struct <M>d__0 : IAsyncStateMachine`.
  - Entry: `builder = AsyncTaskMethodBuilder.Create()`, store the parameters, `state = -1`, `builder.Start(ref sm)`, `return builder.Task`.
  - `Start` runs `MoveNext` inside an `ExecutionContext` save/restore, so ambient changes (for example impersonation) never leak *out* to the synchronous caller.
  - `MoveNext` wraps the whole body in try/catch. Any unhandled exception, before or after the first await, goes to `builder.SetException`. `OperationCanceledException` produces `TaskStatus.Canceled` instead of `Faulted`.
  - At each await: `awaiter = x.GetAwaiter()`. If `IsCompleted`, continue synchronously and call `GetResult()`. Otherwise store the state and the awaiter, call `builder.AwaitUnsafeOnCompleted(ref awaiter, ref this)`, and return.
- **Builder (`AsyncTaskMethodBuilder` and related)**: owns the task's lifecycle. `Task` property, `SetResult`/`SetException`, suspension through `AwaitOnCompleted`/`AwaitUnsafeOnCompleted`. If the method never suspended, it returns `Task.CompletedTask` or `Task.FromResult` (a cached singleton for `bool`, small ints and `default`) with no allocation. Per-method override: `[AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]` (.NET 6 / C# 10).
- **`AsyncStateMachineBox<TStateMachine>` (.NET Core)**: on the first suspension the builder allocates *one* object that derives from `Task<TResult>`. It holds the state machine struct as a typed field, the `ExecutionContext` and a cached `MoveNext` `Action`. Later suspensions reuse it. CoreLib awaiters (`Task`, `ValueTask`, `YieldAwaitable`, the `ConfigureAwait` variants) accept the box directly as the continuation or thread-pool work item, so no `Action` or `QueueUserWorkItemCallback` is needed.
- **`SynchronizationContext` / `TaskScheduler` capture**: the *awaiter* (not the state machine) checks `SynchronizationContext.Current` (non-base type) and then `TaskScheduler.Current` (non-default). If one is found, it wraps the box in `SynchronizationContextAwaitTaskContinuation` or `TaskSchedulerAwaitTaskContinuation`, which allocates and queues to that scheduler.
- **`ConfigureAwait(false)`**: *only* passes `continueOnCapturedContext = false`, which skips both checks so the task can run the continuation wherever it fits. It produces a distinct awaiter type.

## Key Concepts
- **`ExecutionContext`**: the container for ambient data that flows across async points. In .NET Core it exists only to back `AsyncLocal<T>`. It is immutable, so capturing it is just reading a field, while every `AsyncLocal` write allocates a new context.
- **`Unsafe*` methods** (`UnsafeStart`, `UnsafeOnCompleted`, `UnsafeQueueUserWorkItem`): identical to the safe versions but do *not* capture `ExecutionContext`. The builder flows `ExecutionContext` itself, so awaiters use `UnsafeOnCompleted`.
- **Awaiter pattern**: `GetAwaiter()` returning a type with `IsCompleted`, `GetResult()` and `INotifyCompletion.OnCompleted` (plus the optional `ICriticalNotifyCompletion.UnsafeOnCompleted`). The safe and unsafe split is a leftover from Code Access Security.
- **State values**: `-1` means not yet started or currently running on some thread. `-2` means completed. `>= 0` means suspended at await number N (0-based in source order, usually).
- **Lifted local (`<buffer>5__2`)**: a local promoted to a field because its value must survive an await. Locals that do not live across an await stay real locals.
- **Awaiter field (`<>u__N`)**: one field per *distinct awaiter type*, shared by awaits of the same type.
- **Spill field (`<>7__wrapN`)**: a temporary for a partial expression evaluated before an `await` (for example `DateTime.Now.Second + await t`).
- **`async void` / `AsyncVoidMethodBuilder`**: no task to observe. `Create` calls `SynchronizationContext.OperationStarted`, and completion calls `OperationCompleted`. That is the only way to track it.

## Mental Models
- Think of `await` as `if (!awaiter.IsCompleted) { save state; register MoveNext; return; } result = awaiter.GetResult();`. The fast path (already completed) is cheap and synchronous. The slow path is where the costs are.
- Think of the struct state machine as living on the stack until the first real suspension. Synchronous completion never allocates it. The first suspension boxes it into the Task-derived `AsyncStateMachineBox`, which is the single allocation.
- Use `ExecutionContext` for "data that flows with logical work" (`AsyncLocal`). Use `SynchronizationContext` for "where the continuation runs" (UI thread, serialized request, max-concurrency pool). They are independent.
- Think of runtime async (Ch 3) as removing the *per-frame* box and task. Classic lowering pays one `AsyncStateMachineBox` plus one `Task` per suspended frame, plus a catch/store/rethrow per frame for exceptions.

## Anti-patterns
- **`async void` outside event handlers**: the caller cannot await it or observe exceptions, and async lambdas passed as `Action` silently become `async void` (the timing example returns after about 3 ms instead of 10 s).
- **Consuming a `ValueTask` twice or after completion**: the backing `IValueTaskSource` may be reused. CA2012 flags this.
- **Pooling tiny, cheap objects**: pools are allocators too, and the GC is very good with small short-lived objects. Pooling can also break the gen2-to-gen0 reference assumptions. `PoolingAsyncValueTaskMethodBuilder` pays off only for hot paths, and its pool is deliberately small (one box per thread plus one per core, per state-machine type).
- **Writing `AsyncLocal<T>` in hot loops**: each write allocates a new immutable `ExecutionContext`. Flowing it is free; changing it is not.
- **Mixing `ConfigureAwait(false)` and plain awaits on the same task types in hot async methods**: each combination adds a distinct awaiter field and makes the state machine bigger.
- **Wrapping `Task` in custom APM or EAP code**: Task-returning APIs replace both patterns.

## Code Examples
```csharp
// Compiler output (release) for: async Task CopyStreamToStreamAsync(Stream source, Stream destination)
[AsyncStateMachine(typeof(<CopyStreamToStreamAsync>d__0))]
public Task CopyStreamToStreamAsync(Stream source, Stream destination)
{
    <CopyStreamToStreamAsync>d__0 stateMachine = default;
    stateMachine.<>t__builder = AsyncTaskMethodBuilder.Create();
    stateMachine.source = source;
    stateMachine.destination = destination;
    stateMachine.<>1__state = -1;
    stateMachine.<>t__builder.Start(ref stateMachine);
    return stateMachine.<>t__builder.Task;
}

private struct <CopyStreamToStreamAsync>d__0 : IAsyncStateMachine
{
    public int <>1__state;
    public AsyncTaskMethodBuilder <>t__builder;
    public Stream source;
    public Stream destination;
    private byte[] <buffer>5__2;
    private TaskAwaiter <>u__1;
    private TaskAwaiter<int> <>u__2;
    ...
}
```
- **What it demonstrates**: the stub plus struct state machine. Parameters, the lifted `buffer` (not `numRead`, which never lives across an await) and one awaiter field per awaiter type. This per-method type and its fields are what runtime async no longer emits.

```csharp
if (!awaiter.IsCompleted) // we need to suspend when IsCompleted is false
{
    <>1__state = 1;
    <>u__2 = awaiter;
    <>t__builder.AwaitUnsafeOnCompleted(ref awaiter, ref this);
    return;
}
```
- **What it demonstrates**: the suspension point. The IL is identical on .NET Framework and .NET Core; only the library implementation of `AwaitUnsafeOnCompleted` changed. That is why old binaries got faster.

```csharp
[AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
static async ValueTask SomeMethodAsync()
{
    for (int i = 0; i < 1000; i++)
    {
        await Task.Yield();
    }
}
```
- **What it demonstrates**: a per-method builder override. The box is rented with `StateMachineBox<T>.RentFromCache()` instead of `new`, which gives amortized zero allocation.

## Reference Tables
Allocations per suspension, sample with 1000 calls × 1000 `await Task.Yield()` and an active `AsyncLocal`:

| Allocation | .NET Framework | .NET Core | Why it went away |
| --- | --- | --- | --- |
| `ExecutionContext` | ~1M | 0 | immutable; capture is a field read |
| `LogicalCallContext` | ~1M | 0 | removed; everything is `AsyncLocal` |
| `MoveNextRunner` | ~1M | 0 | EC + Action live on the box |
| `Action` | ~1M | 0 | cached `_moveNextAction`; CoreLib awaiters take the box directly |
| `QueueUserWorkItemCallback` | ~1M | 0 | `Task.Yield` queues the box itself |
| State machine box | 1000 | — | merged into the task |
| `Task<VoidResult>` | 1000 | 1000 (`AsyncStateMachineBox`) | one object = task + state machine + EC + Action |
| `QueueSegment` / `IThreadPoolWorkItem[]` | thousands | few | circular `ConcurrentQueue` segments are reused once large enough |
| **Total** | >5M allocs, ~145 MB | ~1000 allocs, ~109 KB | |

| State machine field | Present when |
| --- | --- |
| `<>1__state`, `<>t__builder` | always |
| parameter (`source`) | the body uses the parameter |
| `<local>5__N` | the local is live across an await |
| `<>u__N` | one per distinct awaiter type (`TaskAwaiter<int>` ≠ `ConfiguredTaskAwaiter<int>`) |
| `<>7__wrapN` | an expression value is computed before an await in the same expression |

## Worked Example
Allocation walk for `await stream.ReadAsync(...)` in a classic `async Task<int>` method on .NET Core:
1. Entry: the struct state machine and the struct builder sit on the stack. No allocation.
2. `ReadAsync` returns an already-completed `Task<int>` (buffered data). `IsCompleted` is true, so `GetResult()` runs inline. The method finishes synchronously and the builder returns `Task.FromResult(n)`, which may be a cached singleton. Cost: zero or one `Task`.
3. The read is still pending. `AwaitUnsafeOnCompleted` captures the `ExecutionContext` (a field read) and allocates one `AsyncStateMachineBox<TSM>`, which *is* the returned `Task<int>`. It copies the struct into the box, then stores the box in the `Task` continuation list directly (known awaiter, so no `Action`). If a non-default `SynchronizationContext` is present and `ConfigureAwait(false)` was not used, it also allocates a `SynchronizationContextAwaitTaskContinuation`.
4. Completion: the task calls `box.MoveNext` under the saved `ExecutionContext`. The state machine jumps to state 0 and calls `GetResult()`.
5. In a chain of N such methods that all suspend, every frame repeats step 3: N boxes/tasks, and an exception is caught and stored N times. Runtime async (Ch 3) passes values and continuations directly between fused frames instead (two layers: 254 ns / 248 B became 117 ns / 168 B).

## Key Takeaways
1. Synchronous completion is the fast path. It allocates no state machine, and the builder may return a cached task. Design hot APIs so that common cases complete synchronously.
2. On .NET Core a suspending `async` method costs about one allocation (the Task-derived state-machine box) when it awaits only CoreLib awaitables. Custom awaiters bring back the `Action` and wrapper costs.
3. Use `ConfigureAwait(false)` in library code to skip the `SynchronizationContext`/`TaskScheduler` lookup and the extra continuation wrapper. It does nothing else.
4. Use `ValueTask<T>` for frequent synchronous completion or pooled `IValueTaskSource` backends. Consume it once. Consider `PoolingAsyncValueTaskMethodBuilder` only on measured hot paths.
5. To shrink a state machine: avoid keeping locals alive across awaits, use fewer distinct awaiter types, and avoid evaluating expression parts before an `await` (spill fields).
6. Avoid `async void` except for event handlers. Watch for async lambdas converting to `Action`.
7. Exceptions anywhere in an async method end up in its task, and every classic frame catches and rethrows them again. This per-frame cost is what runtime async removes.

## Connects To
- **Ch 3**: runtime async moves this transform into the JIT. It removes per-method state-machine types, per-frame tasks and boxes, and per-frame exception rethrows.
- **Ch 2**: escape analysis and deabstraction, the same "remove unobservable cost" idea applied to synchronous code.
- **Ch 8**: threading and thread-pool queue internals behind `Task.Yield` and continuation dispatch.
- **Ch 15**: networking. `Socket`'s cached `IValueTaskSource` instances for allocation-free send and receive.
- **ConfigureAwait FAQ**: https://devblogs.microsoft.com/dotnet/configureawait-faq/
- **Understanding ValueTask**: https://devblogs.microsoft.com/dotnet/understanding-the-whys-whats-and-whens-of-valuetask/
- **CA2012**: https://learn.microsoft.com/dotnet/fundamentals/code-analysis/quality-rules/ca2012
