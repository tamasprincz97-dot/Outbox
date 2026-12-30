# Patterns: How Async/Await Really Works in C#

## Caller-continues on synchronous completion
**When to use**: any callback-based async API where operations may complete synchronously.
**How**: in the callback, return immediately if `CompletedSynchronously` is `true`; after `Begin` returns, if `CompletedSynchronously` is `true`, call `End` and continue in the caller's frame. `CompletedSynchronously` must never change.
**Trade-offs**: avoids stack dives without queueing; doubles the code paths and makes loops very hard to write. (Ch 1)

## Capture and Post to SynchronizationContext
**When to use**: a reusable helper that offloads work and must run a follow-up in the caller's environment (UI thread, serialized request, test scheduler).
**How**: read `SynchronizationContext.Current` before offloading; on completion `sc.Post(...)` if it is non-null, else run inline.
**Trade-offs**: framework-agnostic; costs a queued work item per completion. (Ch 2)

## Counting SynchronizationContext for void operations
**When to use**: waiting for `async void` or EAP operations that return nothing.
**How**: derive from `SynchronizationContext`; start a counter at 1; `OperationStarted` increments, `OperationCompleted` decrements and sets a `ManualResetEventSlim` at 0; `SignalAndWait` calls `OperationCompleted()` then waits. Install with `SetSynchronizationContext`, restore in `finally`.
**Trade-offs**: works because `AsyncVoidMethodBuilder.Create` calls `OperationStarted` and completion calls `OperationCompleted`; this is how xunit supports `async void` tests. (Ch 2, Ch 7)

## Task as producer/consumer split
**When to use**: exposing an operation whose completion only the implementation may signal.
**How**: hold a `TaskCompletionSource`, hand out its `Task`, call `SetResult`/`SetException` from the implementation.
**Trade-offs**: consumers cannot complete the task; one extra object. (Ch 3)

## Combinators over a shared task type
**When to use**: composing arbitrary operations (`WhenAll`, `Run`, `Delay`).
**How**: `WhenAll`: counter set to the number of tasks, one shared continuation that records an error and completes the result when `Interlocked.Decrement` hits 0. `Run`: queue to the pool, set result or exception. `Delay`: `Timer` callback sets the result.
**Trade-offs**: possible only because continuations can be attached after the operation starts. (Ch 3)

## Cached completed tasks
**When to use**: frequently returning already-known results from `Task`-returning methods.
**How**: return `Task.CompletedTask` for void; `Task.FromResult` (caches `bool`, small ints, `default`); or cache the last returned `Task<int>` and reuse it when the next synchronous result is equal (as `MemoryStream` does).
**Trade-offs**: covers only common values; otherwise allocates. (Ch 3)

## ValueTask over a pooled IValueTaskSource
**When to use**: hot leaf operations where both synchronous and asynchronous completions must not allocate, with a known bound on concurrent operations.
**How**: implement `IValueTaskSource<TResult>` (`GetStatus`, `OnCompleted`, `GetResult`, all taking a `short token`), reuse instances across calls, return `ValueTask<TResult>` wrapping the source.
**Trade-offs**: relies on each `ValueTask` being consumed once; `Socket` keeps two (receive, send). (Ch 3)

## Iterator-driven async (IterateAsync)
**When to use**: understanding async/await, or sequential async code without compiler support.
**How**: an iterator `yield return`s each `Task`; a driver calls `MoveNext`, attaches `ContinueWith(_ => Process())` to `Current`, completes a `TaskCompletionSource` on end, `SetException` if `MoveNext` throws.
**Trade-offs**: allocations per continuation; superseded by async/await, which shares about 95% of the transform. (Ch 4)

## Custom task-like type with a builder
**When to use**: returning your own type from `async` methods.
**How**: annotate the type with `[AsyncMethodBuilder(typeof(MyTaskMethodBuilder))]`; the builder exposes `static Create()`, `Start`, `SetStateMachine`, `SetResult`, `SetException`, `AwaitOnCompleted`, `AwaitUnsafeOnCompleted`, `Task`. Give the type a `GetAwaiter()` returning an `ICriticalNotifyCompletion` with `IsCompleted` and `GetResult`.
**Trade-offs**: full control over allocation; non-CoreLib awaiters require an `Action` continuation. (Ch 5, Ch 6)

## Flowing ExecutionContext in a custom scheduler
**When to use**: a custom thread pool or work queue that must preserve `AsyncLocal<T>` values.
**How**: store `ExecutionContext.Capture()` with each work item; run with `ExecutionContext.Run(ec, callback, state)` when non-null, directly otherwise. Start worker threads with `UnsafeStart` so they do not inherit the creator's context.
**Trade-offs**: on .NET Core capture is a field read. (Ch 5)

## Per-method pooling builder
**When to use**: a `ValueTask`-returning async method that suspends frequently on a hot path.
**How**: `[AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]` on the method (.NET 6, C# 10). Boxes are rented with `StateMachineBox<TStateMachine>.RentFromCache()` and returned after the method completes and its `ValueTask` is awaited.
**Trade-offs**: cache is one box per thread and one per core per state-machine type; pooling can lose to the GC for cheap objects, so measure. (Ch 6)

## Reading an allocation profile of awaits
**When to use**: deciding where per-await cost comes from.
**How**: run a loop of 1000 calls each doing 1000 `await Task.Yield()` with an `AsyncLocal<int>` set, under the .NET Object Allocation Tracking profiler. On .NET Core expect only the `Task`-derived box per suspended call; extra `Action`, `QueueUserWorkItemCallback` or `ExecutionContext` instances point to non-CoreLib awaiters or `AsyncLocal<T>` writes.
**Trade-offs**: shows counts per type, not timing. (Ch 6)

## Locating a suspended async method
**When to use**: diagnosing hangs.
**How**: inspect the state machine's `<>1__state`: -1 means some thread is executing it now; N >= 0 means suspended, generally at the 0-based Nth `await` in source order; -2 means completed.
**Trade-offs**: numbering is not a hard rule; some code patterns confuse it. (Ch 8)

## Shrinking the state machine
**When to use**: reducing the size of the heap box on hot async methods.
**How**: decompile the release build and inspect fields. Consolidate awaited types (each distinct awaiter struct, including `ConfiguredTaskAwaiter` variants, adds a `<>u__N`); keep locals from living across awaits; move `await` ahead of other operands in an expression to avoid `<>7__wrapN` spills. Unused parameters are already not stored.
**Trade-offs**: small gains; only for hyper-optimized paths. (Ch 8)
