---
name: toub-async-await-internals
description: Explain C# async and await internals from Stephen Toub's article. Use for compiler state machines, Task and ValueTask allocations, awaiters, pooling, ExecutionContext, and ConfigureAwait. Check the target runtime for newer implementation details.
---

<!-- argument-hint: [topic, term, or chapter number] -->

# How Async/Await Really Works in C#
**Author**: Stephen Toub | **Source**: devblogs.microsoft.com/dotnet/how-async-await-really-works/ (March 16th, 2023) | **Chapters**: 8 | **Generated**: 2026-11-19

## How to Use This Skill
- **Without arguments**: the core frameworks below.
- **With a topic or term**: find it in the Topic Index, read that chapter file, then answer.
- **With a chapter** (`ch05`): read that chapter file.

Read the chapter file before answering anything not stated in the core section.

---

## Core Frameworks and Mental Models

### Synchronous completion is the common case
- "Asynchronous" operations are only permitted, not guaranteed, to complete asynchronously; buffered reads and most socket sends complete synchronously. (Ch 1, Ch 3)
- Invoking the continuation synchronously on synchronous completion causes stack dives; always queueing it costs measurable overhead. APM's answer: the caller continues when `CompletedSynchronously` is `true`. async/await's answer: `if (!awaiter.IsCompleted)` suspend, else keep running in the same frame. (Ch 1, Ch 6)
- If the operation completes after `IsCompleted` returned false but before the continuation is registered, the continuation is still queued, never run inline from the registering thread. (Ch 6)

### Task is a completion data structure with a built-in continuation
- Fields in essence: completed flag, error, continuation(s), captured `ExecutionContext`. Registration is race-safe whether the task completed before, during or after. (Ch 3)
- Producer and consumer are split: `TaskCompletionSource` completes, `Task` is consumed (same split as `CancellationTokenSource`/`CancellationToken`). (Ch 3)
- Avoid allocating on synchronous completion: `Task.CompletedTask`; `Task.FromResult` caches `bool`, small `Int32` (-1 through 8) and `default(TResult)` (on .NET 10 only for `null` and for value types without references of exactly 1, 2, 4, 8 or 16 bytes that are all zero; a default 12-byte struct allocates 80 bytes each time); streams like `MemoryStream` cache their last `Task<int>`. (Ch 3)
- `ValueTask<TResult>` = result or `object? _obj` (`Task<TResult>` or `IValueTaskSource<TResult>`). Sources may be reset and reused because a `ValueTask` may be consumed only once (CA2012). `Socket` caches up to two sources, one receive and one send. (Ch 3)

### The compiler transform
- The stub: `stateMachine = default`, `builder = XxxMethodBuilder.Create()`, copy used parameters, `<>1__state = -1`, `builder.Start(ref stateMachine)`, `return builder.Task`. (Ch 5)
- Release builds normally generate a **struct** state machine and standard struct builder. Synchronous completion avoids a suspension box. An uncached result can still allocate a completed `Task<TResult>`. Debug builds normally generate a class. (Ch 5, Ch 6)
- `MoveNext` wraps the body in `try/catch`; any unhandled exception, before or after the first await, goes to `builder.SetException`; normal end calls `SetResult`. State -2 = completed. (Ch 6)
- `SetException` with an `OperationCanceledException` (or derived) yields `TaskStatus.Canceled`, else `Faulted`; `await` rethrows the original in both cases. (Ch 6)
- A never-suspended method's `builder.Task` returns `Task.CompletedTask` or `Task.FromResult(result)`. (Ch 6)
- Iterators and async share about 95% of compiler logic; locals that live across a resume point are lifted to fields. (Ch 4)

### The await expansion and the awaiter pattern
- `awaiter = x.GetAwaiter(); if (!awaiter.IsCompleted) { state = N; <>u__K = awaiter; builder.AwaitUnsafeOnCompleted(ref awaiter, ref this); return; } awaiter.GetResult();` (Ch 6)
- Awaiter: `IsCompleted`, `GetResult()`, `INotifyCompletion.OnCompleted` (must flow `ExecutionContext`), optional `ICriticalNotifyCompletion.UnsafeOnCompleted` (need not). The compiler prefers the unsafe path because the builder always flows `ExecutionContext`; the split is a Code Access Security relic. (Ch 6)
- Any return type works with `[AsyncMethodBuilder(typeof(...))]` and a builder exposing `Create`, `Start`, `SetStateMachine`, `SetResult`, `SetException`, `AwaitOnCompleted`, `AwaitUnsafeOnCompleted`, `Task`. (Ch 5)

### What allocates per await
- **.NET Framework, per suspension**: copied `ExecutionContext` (mutable), `LogicalCallContext`, `MoveNextRunner`, `Action`, plus a work item for `Task.Yield`; per async call: a `Task` and a boxed state machine wired back through `SetStateMachine`. (Ch 6)
- **.NET Core** (overhauled in .NET Core 2.1): `ExecutionContext` is immutable, capture is a field read; changing an `AsyncLocal<T>` allocates a new context. First suspension allocates one `AsyncStateMachineBox<TStateMachine>` that *is* the `Task` and holds the struct, the context and the cached move-next delegate. (Ch 6) On .NET 10 the box adds only the struct as a field, because delegate and context use existing fields of `Task`: its size is 72 bytes (for a result of at most 8 bytes) plus the state machine.
- **Known-awaiter fast path**: CoreLib awaiters can use the `IAsyncStateMachineBox` directly for a continuation. On the direct path, first suspension normally allocates one box that also acts as the task. Scheduling wrappers, work performed by the method, and result-task allocation on a synchronous path are separate costs. (Ch 6)
- **Pooling**: `[AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]` on a `ValueTask` method (.NET 6, C# 10) rents boxes via `StateMachineBox<TStateMachine>.RentFromCache()` from a cache of one box per thread and one per core, returned when the method completes and its `ValueTask` is awaited: amortized zero. (Ch 6)
- Pool only objects that are expensive to create; for tiny cheap objects the GC usually wins, and pooled objects create gen2-to-gen0 references the GC assumes are rare. (Ch 6)

### ExecutionContext flow
- Lives in a `[ThreadStatic]`; captured at every async point, restored with `ExecutionContext.Run` around the continuation. In .NET Core it exists only for `AsyncLocal<T>`; impersonation flows through `AsyncLocal<SafeAccessTokenHandle>`. (Ch 5, Ch 6)
- `Start` saves the thread's context, runs `MoveNext`, restores it in `finally`: changes made inside the method never leak to the synchronous caller. (Ch 5)
- `Unsafe*` threading methods (`Thread.UnsafeStart`, `UnsafeOnCompleted`) do the same work without capturing `ExecutionContext`. (Ch 5)

### SynchronizationContext and ConfigureAwait
- The state machine ignores `SynchronizationContext`; awaiters handle it. With `continueOnCapturedContext == true`, a `SynchronizationContext.Current` whose type is not the base type wraps the box in `SynchronizationContextAwaitTaskContinuation`; else a non-default `TaskScheduler` wraps it in `TaskSchedulerAwaitTaskContinuation`; else the box is stored directly. (Ch 7)
- `ConfigureAwait(false)` only sets `continueOnCapturedContext = false`, skipping those checks; it also changes the awaiter type, adding a state-machine field. (Ch 7, Ch 8)
- `async void` exists for event handlers only; an async lambda bound to `Action` is `async void` and returns to the caller at the first suspension. `AsyncVoidMethodBuilder.Create` calls `OperationStarted`, completion calls `OperationCompleted`. (Ch 7)

### State machine size
- Fields: `<>1__state`, `<>t__builder`, used parameters, locals live across an await (`<x>5__N`), one `<>u__N` per distinct awaiter type, spills `<>7__wrapN`. Consolidate awaited kinds and avoid computing operands before an `await` in one expression. (Ch 8)
- State -1 = starting or running on some thread now; N >= 0 = suspended, usually at the 0-based Nth await in source order. (Ch 8)

---

## Chapter Index
| # | Title | Lines | Key frameworks |
|---|---|---|---|
| [ch01](chapters/ch01-apm-begin-end.md) | In the beginning: APM | 76–489 | Begin/End, `IAsyncResult`, stack dives, `CompletedSynchronously` |
| [ch02](chapters/ch02-event-based-asynchronous-pattern.md) | Event-Based Asynchronous Pattern | 491–654 | EAP, `SynchronizationContext.Post`, `AsyncOperationManager`, `OperationStarted`/`OperationCompleted` |
| [ch03](chapters/ch03-tasks-and-valuetasks.md) | Tasks and ValueTasks | 656–896 | `MyTask`, `TaskCompletionSource`, `Task.FromResult` cache, `ValueTask<TResult>`, `IValueTaskSource<TResult>` |
| [ch04](chapters/ch04-iterators-as-coroutines.md) | C# Iterators to the Rescue | 898–1100 | iterator state machine, lifted locals, `IterateAsync`, Axum |
| [ch05](chapters/ch05-compiler-transform.md) | Compiler Transform, ExecutionContext, Start | 1102–1342 | entry-point stub, builder pattern, `ExecutionContext`, `AsyncLocal<T>`, `Start` guard |
| [ch06](chapters/ch06-movenext-and-awaiters.md) | MoveNext | 1344–1687 | `MoveNext` try/catch, awaiter pattern, `AwaitUnsafeOnCompleted`, `AsyncStateMachineBox`, allocation profile, `PoolingAsyncValueTaskMethodBuilder` |
| [ch07](chapters/ch07-synchronizationcontext-and-configureawait.md) | SynchronizationContext and ConfigureAwait | 1689–1877 | `UnsafeSetContinuationForAwait`, `ConfigureAwait(false)`, `async void`, `AsyncVoidMethodBuilder` |
| [ch08](chapters/ch08-state-machine-fields.md) | State Machine Fields, Wrap Up | 1879–2070 | state values, awaiter fields, lifted locals, spill fields |

## Topic Index
- **AddTaskContinuation** → ch07
- **APM (Asynchronous Programming Model)** → ch01
- **async keyword (not part of signature)** → ch05
- **async void** → ch07
- **AsyncCallback** → ch01
- **AsyncLocal<T>** → ch05, ch06
- **AsyncMethodBuilder attribute** → ch05, ch06, ch08
- **AsyncOperation / AsyncOperationManager** → ch02
- **AsyncStateMachine attribute** → ch05
- **AsyncStateMachineBox<TStateMachine>** → ch06
- **AsyncTaskMethodBuilder** → ch05, ch06, ch08
- **AsyncTestSyncContext (xunit)** → ch07
- **AsyncValueTaskMethodBuilder** → ch06, ch08
- **AsyncVoidMethodBuilder** → ch07, ch08
- **Awaiter fields (<>u__N)** → ch08
- **Awaiter pattern (GetAwaiter, IsCompleted, GetResult)** → ch06
- **AwaitOnCompleted / AwaitUnsafeOnCompleted** → ch05, ch06
- **Axum** → ch04
- **BeginRead/EndRead** → ch01
- **Boxing the state machine** → ch06
- **Builder pattern** → ch05
- **Cancellation (TaskStatus.Canceled)** → ch06
- **CancellationToken / CancellationTokenSource** → ch03
- **CA2012** → ch03
- **Code Access Security (CAS)** → ch06
- **Combinators (WhenAll, Run, Delay)** → ch03
- **CompletedSynchronously** → ch01
- **ConcurrentQueue segments (thread pool)** → ch06
- **ConfigureAwait(false)** → ch07, ch08
- **ConfiguredTaskAwaiter** → ch08
- **Continuation** → ch01, ch03
- **continueOnCapturedContext** → ch07
- **ContinueWith** → ch03, ch06
- **CountdownContext** → ch07
- **Debug vs release state machines** → ch05
- **Delegate inference (async lambda to Action)** → ch07
- **DispatcherSynchronizationContext** → ch02
- **EAP (Event-based Asynchronous Pattern)** → ch02
- **Exceptions before/after first await** → ch06
- **ExceptionDispatchInfo** → ch01, ch03
- **ExecutionContext** → ch05, ch06
- **ExecutionContext.Run / Capture** → ch03, ch05
- **ExecutionContext immutability (.NET Core)** → ch06
- **Impersonation** → ch05, ch06
- **INotifyCompletion / ICriticalNotifyCompletion** → ch06
- **IAsyncResult** → ch01
- **IAsyncStateMachine** → ch05, ch06
- **IAsyncStateMachineBox** → ch06, ch07
- **IsCompleted** → ch01, ch06
- **Iterators** → ch04
- **IterateAsync** → ch04
- **IValueTaskSource<TResult>** → ch03
- **Known-awaiter fast path** → ch06
- **Lifted locals** → ch04, ch08
- **LogicalCallContext** → ch06
- **MaxConcurrencySyncContext (xunit)** → ch02
- **MoveNext** → ch04, ch06
- **MoveNextRunner** → ch06
- **MyTask** → ch03, ch06
- **MyThreadPool** → ch05
- **Object pooling trade-offs** → ch06
- **OnCompleted / UnsafeOnCompleted** → ch06
- **OperationCanceledException** → ch06
- **OperationStarted / OperationCompleted** → ch02, ch07
- **Parameters stored on the state machine** → ch05, ch08
- **PoolingAsyncValueTaskMethodBuilder** → ch06
- **Post (SynchronizationContext)** → ch02
- **QueueUserWorkItemCallback** → ch06
- **RentFromCache** → ch06
- **SetException / SetResult** → ch03, ch06
- **SetStateMachine** → ch05, ch06
- **Socket source caching** → ch03
- **Spill fields (<>7__wrapN)** → ch08
- **Stack dives** → ch01, ch06
- **Start (builder)** → ch05
- **State values (-2, -1, N)** → ch04, ch08
- **SynchronizationContext** → ch02, ch07
- **SynchronizationContextAwaitTaskContinuation** → ch07
- **Task** → ch03
- **Task.CompletedTask** → ch03, ch06
- **Task.FromResult cache** → ch03, ch06
- **Task.Yield / YieldAwaitable** → ch06, ch08
- **TaskAwaiter** → ch06, ch08
- **TaskCompletionSource** → ch03, ch04
- **Task-like types** → ch05
- **TaskScheduler** → ch07
- **TaskSchedulerAwaitTaskContinuation** → ch07
- **Thread.Start / UnsafeStart** → ch05
- **ThreadStatic / ThreadLocal** → ch05
- **Unspeakable names** → ch04
- **UnsafeSetContinuationForAwait** → ch07
- **ValueTask / ValueTask<TResult>** → ch03, ch06
- **VSTHRD101** → ch07
- **WindowsFormsSynchronizationContext** → ch02

## Supporting Files
- [glossary.md](glossary.md): key terms with definitions
- [patterns.md](patterns.md): techniques and procedures
- [cheatsheet.md](cheatsheet.md): decision rules, formulas and thresholds

---

## Scope & Limits
- Versions the article names: .NET Framework 1.0 (APM), 2.0 (EAP, `SynchronizationContext`), 4.0 (`Task`); C# 2.0 (iterators); .NET Core and its 2.1 overhaul of the async builders; .NET 6 and C# 10 (per-method builder override, pooling builders). It describes the implementation as of March 16th, 2023; later runtime changes are not covered, except in the statements marked "on .NET 10", which were measured on that version and do not come from the article.
- It explains the mechanism (generated code, builders, awaiters, contexts, allocations), not general async guidance; the code shown is simplified or decompiled and is not always compilable.
- One article, so the files are shorter than a book skill's.
