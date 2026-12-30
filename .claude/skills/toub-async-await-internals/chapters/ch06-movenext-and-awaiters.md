# Chapter 6: MoveNext, Awaiters and the Suspension Path
*How Async/Await Really Works in C#, lines 1344–1687*

## Core Idea
`MoveNext` holds the method body; at each `await` it calls `GetAwaiter()`, checks `IsCompleted`, and either continues synchronously or stores state and awaiter and calls `builder.AwaitUnsafeOnCompleted(ref awaiter, ref this)`. On .NET Core the first suspension allocates one `AsyncStateMachineBox<TStateMachine>` that *is* the task and holds the state machine, context and cached `Action`; with only CoreLib awaiters that is the method's single overhead allocation, and `PoolingAsyncValueTaskMethodBuilder` amortizes even that to zero.

## Frameworks and Mechanisms

### MoveNext scaffolding
```csharp
private void MoveNext()
{
    try { /* transformed body */ }
    catch (Exception exception)
    {
        <>1__state = -2; <buffer>5__2 = null;
        <>t__builder.SetException(exception); return;
    }
    <>1__state = -2; <buffer>5__2 = null;
    <>t__builder.SetResult();
}
```
- Every unhandled exception, before or after the first `await`, lands in this `catch` and is stored in the returned task. There is no difference between exceptions thrown before and after the first await.
- Completion goes through the builder. After suspension, it can complete the existing task. A successful synchronous `Task` return can reuse `Task.CompletedTask`. A synchronous `Task<TResult>` return can reuse a cached result task or allocate one for an uncached result.
- `AsyncTaskMethodBuilder.SetException` special-cases `OperationCanceledException` (or derived): the task ends `TaskStatus.Canceled`, otherwise `TaskStatus.Faulted`. `await` rethrows the original exception either way; only direct consumers (for example `ContinueWith` with status filters) see the difference.

### The await expansion
```csharp
awaiter = source.ReadAsync(<buffer>5__2, 0, <buffer>5__2.Length).GetAwaiter();
if (!awaiter.IsCompleted)
{
    num = (<>1__state = 1);
    <>u__2 = awaiter;
    <>t__builder.AwaitUnsafeOnCompleted(ref awaiter, ref this);
    return;
}
IL_00f0:
int result = awaiter.GetResult();
```
On resumption, the jump table loads `<>u__2`, resets the field to `default`, sets state back to -1 and jumps to `GetResult()`. `IsCompleted == true` is the async form of APM's `CompletedSynchronously == true`: keep running here, no queueing.

### The awaiter pattern
- Awaitable: exposes `GetAwaiter()`.
- Awaiter: `IsCompleted`, `GetResult()` (returns the result or throws), and implements `INotifyCompletion.OnCompleted(Action)`; optionally `ICriticalNotifyCompletion.UnsafeOnCompleted(Action)`.
- `OnCompleted` should flow `ExecutionContext`; `UnsafeOnCompleted` need not. The split is historical (Code Access Security, `[SecurityCritical]`, partial trust). CAS does not exist in .NET Core and is off by default in .NET Framework.
- The compiler prefers `UnsafeOnCompleted`, calling the builder's `AwaitUnsafeOnCompleted`, because the builder always flows `ExecutionContext` across awaits; an awaiter flowing it too is duplicate work.
- If the operation completes after `IsCompleted` returned false but before the continuation is hooked up, the continuation must still run asynchronously (queued) to avoid stack dives.

### Why suspension needs the builder
The struct lives on the stack, which will be reused, so on first suspension it must be copied to the heap, and the continuation must call `MoveNext` on that heap copy under the captured `ExecutionContext`. A plain delegate to `MoveNext` would box the struct and allocate a delegate on every suspension. Keeping this logic in the builder keeps emitted code small, allows customization (pooling), and lets existing binaries improve; it was completely overhauled in .NET Core 2.1.

### .NET Framework `AwaitUnsafeOnCompleted`
1. `ExecutionContext.Capture()`.
2. Allocate a `MoveNextRunner` holding the context and the boxed state machine (`null` placeholder on first suspension).
3. Create an `Action` to `MoveNextRunner.Run`.
4. On first suspension, box the struct by storing it into an `IAsyncStateMachine` local; store the box in the runner.
5. Call the box's `SetStateMachine(box)`, which calls `<>t__builder.SetStateMachine`, storing the box in the boxed builder's `m_stateMachine` so later suspensions reuse it.
6. Pass the `Action` to `awaiter.UnsafeOnCompleted`; for `TaskAwaiter` it goes into the task's continuation list, and completion runs `MoveNextRunner.Run` -> `ExecutionContext.Run` -> `MoveNext`.

### .NET Core `AwaitUnsafeOnCompleted`
1. `ExecutionContext.Capture()`.
2. The builder has one field, `private Task<VoidTaskResult>? m_task;`. If it already holds an `AsyncStateMachineBox<TStateMachine>`, store the new context in it. Otherwise:
   ```csharp
   var box = new AsyncStateMachineBox<TStateMachine>();
   taskField = box; // important: this must be done before storing stateMachine into box.StateMachine!
   box.StateMachine = stateMachine;
   box.Context = currentContext;
   ```
   `taskField` is a `ref` to `m_task`; assigning it first means the copied struct's builder already points at the box. `SetStateMachine` is not used on .NET Core.
3. The box (`Task<TResult>, IAsyncStateMachineBox`, fields `_moveNextAction`, `StateMachine`, `Context`) creates an `Action` that restores the context and calls `StateMachine.MoveNext`, caches it in `_moveNextAction`, and passes it to `UnsafeOnCompleted`.

### Known-awaiter fast path
For CoreLib awaiters the infrastructure skips the `Action`: the awaiters know `IAsyncStateMachineBox` and treat the box as the continuation. `YieldAwaitable` queues the box directly to the `ThreadPool` as a work item; `TaskAwaiter` stores the box directly in the task's continuation list. No `Action`, no `QueueUserWorkItemCallback`.

Result: an async method that awaits only `Task`, `Task<TResult>`, `ValueTask`, `ValueTask<TResult>`, `YieldAwaitable` and their `ConfigureAwait` variants allocates at most once for its whole lifetime (the box, on first suspension) and nothing if it never suspends.

### Builders for ValueTask and pooling
- Default builders: `AsyncTaskMethodBuilder`, `AsyncTaskMethodBuilder<TResult>`, `AsyncValueTaskMethodBuilder`, `AsyncValueTaskMethodBuilder<TResult>`. The `ValueTask` builders handle only synchronous successful completion themselves (return `ValueTask.Completed` or a wrapped result) and otherwise delegate to the `Task` builders.
- .NET 6 and C# 10 allow overriding the builder per method with `[AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]` on the method. Generated code is identical except the builder type. Instead of `new AsyncStateMachineBox<TStateMachine>()` it calls `StateMachineBox<TStateMachine>.RentFromCache()`, and returns the box to the cache when the method completes and the `await` on the returned `ValueTask` completes: amortized zero allocation.
- The pool holds, per state-machine type, up to one box per thread and one per core: rent/return with minimal overhead and contention. It only stores objects between uses, so it is effective even with a million methods in flight.

### When pooling pays
Pools and the GC are both allocators. Pool when construction is expensive (large arrays: zeroing, GC pressure) or the object does real constructor work. For tiny objects with cheap construction, pooling bets your pool beats the GC, often a bad bet, and pooled objects can create gen2-to-gen0 references the GC assumes are rare. Async boxes are not tiny and can be on hot paths, so pooling can be reasonable.

## Key Concepts
- **`AwaitUnsafeOnCompleted`**: builder method that boxes once, captures context and registers the continuation.
- **`MoveNextRunner`**: .NET Framework per-suspension wrapper of context and box.
- **`AsyncStateMachineBox<TStateMachine>`**: .NET Core object that is the task, holds the state machine, context and cached `MoveNextAction`.
- **`IAsyncStateMachineBox`**: interface CoreLib awaiters accept as a continuation directly.
- **`PoolingAsyncValueTaskMethodBuilder`**: per-method builder that rents boxes from a per-thread/per-core cache.
- **`TaskStatus.Canceled` vs `TaskStatus.Faulted`**: chosen by `SetException` from the exception type.

## Thresholds and Numbers
| Item | Value | Line |
|---|---|---|
| Completed state | `<>1__state = -2;` | 1357 |
| Buffer allocated in `MoveNext` | new byte[4096] | 1399 |
| Builder library overhauled | .NET Core 2.1 | 1487 |
| Profiled loop: outer and inner iterations | 1000 | 1530 |
| .NET Framework allocations per type (`ExecutionContext`) | over a million | 1549 |
| `Task<VoidResult>` and state machine boxes on .NET Framework | There’s a thousand of these | 1554 |
| Per-method builder override | .NET 6 and C# 10 | 1625 |
| Pool size per state-machine type | a single state machine box per *thread* | 1687 |
| Pool size per state-machine type | a single state machine box per *core* | 1687 |

## Diagnostics and Procedures
**Allocation profile of awaits**: run `Main` setting an `AsyncLocal<int>` to 42, then 1000 calls of `SomeMethodAsync`, each awaiting `Task.Yield()` 1000 times, under the Visual Studio .NET Object Allocation Tracking profiler.
- .NET Framework: about a million each of `ExecutionContext` (mutable, so copied on every fork), `Action`, `MoveNextRunner`, `LogicalCallContext` (`AsyncLocal<T>` storage), `QueueUserWorkItemCallback`; a thousand `Task<VoidResult>` and `<SomeMethodAsync>d__1` boxes; several thousand `QueueSegment`/`IThreadPoolWorkItem[]` (non-circular, non-reused pool queue segments).
- .NET Core: `ExecutionContext` is immutable, so capture is a field read and allocation happens only when the context changes; `LogicalCallContext` is gone (impersonation flows via `AsyncLocal<SafeAccessTokenHandle>` with a `valueChangedHandler`); the pool's global queue is a `ConcurrentQueue<T>` of circular segments that stop growing at steady state; `Action`, `MoveNextRunner` and the separate state-machine box disappear.
- Change `SomeMethodAsync` to `async ValueTask` with `PoolingAsyncValueTaskMethodBuilder` to see amortized zero allocation.

## Anti-patterns
- **Expecting different exception behaviour before the first await**: all exceptions go to the returned task.
- **Distinguishing canceled from faulted via `await`**: only direct task inspection sees `Canceled`.
- **Custom awaiters on hot paths**: unknown awaiters need an `Action` continuation; only CoreLib awaiters get the box-as-continuation path.
- **Pooling tiny, cheap objects**: often loses to the GC and disturbs its generational assumptions.

## Key Takeaways
1. Count the returned task and continuation machinery separately. A synchronous path may allocate an uncached result task. The CoreLib direct continuation path normally allocates one box on first suspension. Other awaiters or scheduling modes can add work.
2. Use `[AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]` on hot `ValueTask` methods that suspend often; measure, since pooling can lose.
3. Await CoreLib types where possible to stay on the fast path.
4. Setting an `AsyncLocal<T>` allocates a new `ExecutionContext` on .NET Core; flowing it does not.

## Connects To
- **Ch 3**: `IValueTaskSource` pooling and `Task.FromResult` caching.
- **Ch 5**: entry point, `Start` and `ExecutionContext`.
- **Ch 7**: how `TaskAwaiter` wraps the box with a `SynchronizationContext` or `TaskScheduler`.
- **Ch 8**: awaiter fields `<>u__N` and state numbers.
