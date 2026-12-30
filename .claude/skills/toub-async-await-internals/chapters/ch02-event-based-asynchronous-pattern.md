# Chapter 2: Event-Based Asynchronous Pattern
*How Async/Await Really Works in C#, lines 491–654*

## Core Idea
The EAP (.NET Framework 2.0) did not solve composition, but it introduced `SynchronizationContext`, the scheduler abstraction that async/await still uses to get back to the right environment, and its `OperationStarted`/`OperationCompleted` hooks for tracking `void`-returning operations.

## Frameworks and Mechanisms

### The EAP shape
A method to start the operation plus an event for completion:
```csharp
public void DoStuffAsync(string arg, object? userToken);
public event DoStuffEventHandler? DoStuffCompleted;
// DoStuffEventArgs : AsyncCompletedEventArgs (error, canceled, userToken) + Result
```
Register on the event, then call the method; the event is raised asynchronously from the caller. The handler checks `userToken` so several handlers can share the event. It was aimed at client applications, made some cases easier and others much harder, and effectively lasted one .NET Framework release. Leftover API: `Ping.SendAsync`/`Ping.PingCompleted`.

### `SynchronizationContext`
An abstraction for a general scheduler, also from .NET Framework 2.0. Its most used method is `Post`, which queues a work item to the scheduler the context represents.
- Base `SynchronizationContext` represents the `ThreadPool`; base `Post` delegates to `ThreadPool.QueueUserWorkItem`.
- Each application model publishes a derived type as `SynchronizationContext.Current`:
  - `WindowsFormsSynchronizationContext.Post` calls `Control.BeginInvoke`.
  - `DispatcherSynchronizationContext.Post` (WPF) calls `Dispatcher.BeginInvoke` with a priority.
  - `AspNetSynchronizationContext` (old ASP.NET) did not care about the thread; it serialized work per request so no two threads touched an `HttpContext` concurrently.
  - xunit's `MaxConcurrencySyncContext.Post` captures `ExecutionContext`, enqueues to its own queue and processes it on its own worker threads, limiting how many tests run concurrently.

### Writing framework-agnostic helpers
Capture `SynchronizationContext.Current` *before* offloading, then `Post` the follow-up to it, or run inline if it was `null`:
```csharp
SynchronizationContext? sc = SynchronizationContext.Current;
ThreadPool.QueueUserWorkItem(_ =>
{
    string message = ComputeMessage();
    if (sc is not null) sc.Post(_ => update(message), null);
    else update(message);
});
```
The helper needs no knowledge of WinForms, WPF or .NET MAUI.

### EAP and `SynchronizationContext`
EAP required completion events to be queued to the `SynchronizationContext` current when the operation started. Helpers in `System.ComponentModel`: `AsyncOperation` (a tuple of the user state and the captured context) and `AsyncOperationManager` (factory that captures and creates it). `Ping.SendAsync` calls `AsyncOperationManager.CreateOperation`; on completion `AsyncOperation.PostOperationCompleted` calls the stored context's `Post`.

### `OperationStarted` / `OperationCompleted`
Virtual methods on `SynchronizationContext`, empty in the base. A derived context can override them to track in-flight operations. EAP implementations call them at the start and end of each operation, because the initiating methods return `void` and give the caller nothing to track.

## Key Concepts
- **EAP**: method + completion event pair; `XxxAsync` / `XxxCompleted`.
- **`SynchronizationContext`**: scheduler abstraction; `Post` queues work to the environment it represents.
- **`SynchronizationContext.Current`**: the context an application model publishes for the current thread.
- **`AsyncOperation` / `AsyncOperationManager`**: EAP helpers that capture the context and post completion to it.
- **`OperationStarted` / `OperationCompleted`**: hooks that let a context count outstanding `void`-returning operations.

## Thresholds and Numbers
| Item | Value | Line |
|---|---|---|
| EAP and `SynchronizationContext` introduced | .NET Framework 2.0 | 493 |
| Lifetime of EAP | effectively in a single release of .NET Framework | 517 |

## Anti-patterns
- **Hardcoding a UI framework's marshalling API in a reusable helper**: capture and `Post` to `SynchronizationContext.Current` instead.
- **Returning `void` from an operation with no tracking**: the caller cannot know when it ends; EAP needed `OperationStarted`/`OperationCompleted` for exactly this.

## Key Takeaways
1. Capture `SynchronizationContext.Current` at initiation; post completion work back to it.
2. A base (`typeof(SynchronizationContext)`) context means the thread pool; only a derived one implies a special environment.
3. `OperationStarted`/`OperationCompleted` are the only way to track `void`-returning async work; `async void` reuses them.

## Connects To
- **Ch 5**: `ExecutionContext` is the other context; it flows ambient data, not scheduling.
- **Ch 7**: Task awaiters capture `SynchronizationContext`; `AsyncVoidMethodBuilder` calls `OperationStarted`/`OperationCompleted`.
