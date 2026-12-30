# Chapter 5: async/await Under the Covers: Compiler Transform, ExecutionContext, Start
*How Async/Await Really Works in C#, lines 1102–1342*

## Core Idea
The compiler rewrites an `async` method into a stub that zero-initializes a struct state machine on the stack, creates a struct builder, stores the arguments, sets state -1 and calls `builder.Start(ref stateMachine)`, which runs the first `MoveNext` inside an `ExecutionContext` guard; nothing is allocated unless the method actually suspends.

## Frameworks and Mechanisms

### The generated entry point (release build)
```csharp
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
}
```
- `async` is not part of the signature (like `unsafe`); it is an implementation detail.
- The state machine is normally a **struct** in Release and a **class** in Debug. Synchronous completion avoids allocating a suspension box for the Release state machine. The returned `Task<TResult>` can still allocate if the result has no cached task.
- `AsyncTaskMethodBuilder` is also a struct: no allocation.
- Arguments used by the body are copied into fields; state `-1` means "start at the beginning".

### The builder pattern ("task-like" types)
Any return type can be used by an `async` method if it names a builder via `[AsyncMethodBuilder(typeof(...))]`. Required builder surface:
- `static Create()`
- `Start<TStateMachine>(ref TStateMachine)` and `SetStateMachine(IAsyncStateMachine)`
- `SetResult()` / `SetException(Exception)`
- `AwaitOnCompleted<TAwaiter, TStateMachine>` (awaiter: `INotifyCompletion`) and `AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>` (awaiter: `ICriticalNotifyCompletion`)
- `Task` property returning the task-like instance.

The builder creates the result object, completes it, and mediates suspension. `Task` is known specially to the compiler and is not attributed; its builder is `AsyncTaskMethodBuilder`.

### `ExecutionContext`
Ambient data can be passed through statics (one caller at a time) or `[ThreadStatic]`/`ThreadLocal<T>` (lost when a continuation runs on another thread, and possibly overwritten). Async needs ambient data that follows the logical flow.
- `ExecutionContext` lives in a `[ThreadStatic]`. At an async point it is **captured** (a copy is read from the thread static) and stored; before the continuation runs it is **restored** on that thread.
- It implements `AsyncLocal<T>`; in .NET Core `ExecutionContext` is entirely about `AsyncLocal<T>`.
- `ExecutionContext.Run(ec, callback, state)` restores `ec`, runs the callback, then resets the context.
- `ThreadPool.QueueUserWorkItem` captures it, so an `AsyncLocal<int>` set to 42 before queueing prints 42 even if reset to 0 right after.
- `Thread.Start` captures and uses it; methods prefixed `Unsafe` (for example `Thread.UnsafeStart`) do identical work but do not capture `ExecutionContext`.

### What `Start` really does
```csharp
public void Start<TStateMachine>(ref TStateMachine stateMachine) where TStateMachine : IAsyncStateMachine
{
    ExecutionContext previous = Thread.CurrentThread._executionContext; // [ThreadStatic] field
    try { stateMachine.MoveNext(); }
    finally { ExecutionContext.Restore(previous); } // internal helper
}
```
It prevents ambient-data changes made inside the async method from leaking to its synchronous caller when the method returns at its first incomplete `await`. Example: `ElevateAsAdminAndRunAsync` impersonates (impersonation flows in `ExecutionContext`) and awaits `DoSensitiveWorkAsync()`; without the guard, the caller's `PrintUser()` after the call would still run impersonated. Changes flow *with* the method's later work, never *out* of the synchronous call.

## Key Concepts
- **Entry-point stub**: same signature minus `async`; builds and starts the state machine, returns `builder.Task`.
- **`IAsyncStateMachine`**: interface the generated struct implements (`MoveNext`, `SetStateMachine`).
- **`AsyncStateMachineAttribute`**: marks the stub with its state-machine type.
- **Builder**: struct that creates, completes and suspends on behalf of the async method.
- **Task-like type**: a return type with an `[AsyncMethodBuilder]`.
- **`ExecutionContext`**: the vehicle for ambient data across async points; captured and restored.
- **`AsyncLocal<T>`**: ambient value stored in `ExecutionContext`.
- **`Unsafe*` methods**: variants that do not capture `ExecutionContext`.

## Thresholds and Numbers
| Item | Value | Line |
|---|---|---|
| Initial state set by the stub | `stateMachine.<>1__state = -1;` | 1146 |
| `AsyncLocal` value captured by `QueueUserWorkItem` | 42 | 1238 |
| Threads in `MyThreadPool` | Environment.ProcessorCount | 1262 |

## Worked Example
`MyThreadPool`: a `BlockingCollection<(Action, ExecutionContext?)>`; `QueueUserWorkItem` adds `(workItem, ExecutionContext.Capture())`. `Environment.ProcessorCount` background threads (started with `UnsafeStart` so they do not capture the static constructor's context) loop on `Take()`; with a null context they invoke the delegate directly, otherwise `ExecutionContext.Run(ec, s => ((Action)s!)(), action)`. Setting `AsyncLocal<int>` to 42, queueing, then setting 0 still prints 42: the pool flows the context captured at queue time.

## Anti-patterns
- **Using `[ThreadStatic]` for state that must survive an await**: the continuation may run on another thread, or the slot may be overwritten.
- **Assuming changes to ambient context inside an async method are visible to its caller after the first suspension**: `Start` restores the caller's context.
- **Using `Thread.Start` in infrastructure that must not inherit the creator's context**: use `UnsafeStart`.

## Key Takeaways
1. A synchronously completing async method allocates nothing for the state machine or builder (release builds).
2. Measure allocation in release builds; debug builds generate class state machines.
3. Treat `ExecutionContext` as captured at every async point and restored at resumption; `AsyncLocal<T>` rides on it.
4. A custom return type only needs a builder with the pattern methods.

## Connects To
- **Ch 6**: `MoveNext` body, awaiters and what `AwaitUnsafeOnCompleted` allocates.
- **Ch 7**: the other context, `SynchronizationContext`, is handled by awaiters, not the state machine.
- **Ch 8**: each field of the state machine struct.
