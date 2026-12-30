# Chapter 7: SynchronizationContext and ConfigureAwait
*How Async/Await Really Works in C#, lines 1689–1877*

## Core Idea
The state machine knows nothing about `SynchronizationContext`; the awaiters for `Task`, `Task<TResult>`, `ValueTask`, `ValueTask<TResult>` and `Task.Yield()` capture a non-default `SynchronizationContext` (or, failing that, a non-default `TaskScheduler`) and queue the continuation to it, and `ConfigureAwait(false)` does exactly one thing: pass `continueOnCapturedContext = false` so those checks are skipped. `async void` exists only for event handlers and is tracked through `OperationStarted`/`OperationCompleted`.

## Frameworks and Mechanisms

### Where context capture happens
`button1.Text = await Task.Run(() => ComputeMessage());` runs `ComputeMessage` on the pool and resumes on the UI thread. That integration is the awaiter's job. A custom awaiter need not respect `SynchronizationContext.Current`; the CoreLib ones do by default.

`Task.UnsafeSetContinuationForAwait(IAsyncStateMachineBox stateMachineBox, bool continueOnCapturedContext)`:
```csharp
if (continueOnCapturedContext)
{
    SynchronizationContext? syncCtx = SynchronizationContext.Current;
    if (syncCtx != null && syncCtx.GetType() != typeof(SynchronizationContext))
    {
        var tc = new SynchronizationContextAwaitTaskContinuation(syncCtx, stateMachineBox.MoveNextAction, flowExecutionContext: false);
        if (!AddTaskContinuation(tc, addBeforeOthers: false)) tc.Run(this, canInlineContinuationTask: false);
        return;
    }
    else
    {
        TaskScheduler? scheduler = TaskScheduler.InternalCurrent;
        if (scheduler != null && scheduler != TaskScheduler.Default)
        {
            var tc = new TaskSchedulerAwaitTaskContinuation(scheduler, stateMachineBox.MoveNextAction, flowExecutionContext: false);
            if (!AddTaskContinuation(tc, addBeforeOthers: false)) tc.Run(this, canInlineContinuationTask: false);
            return;
        }
    }
}
// ... otherwise the box itself is stored as the continuation
```
Decision order:
1. `continueOnCapturedContext == false` -> treat both as default; the box goes into the continuation list and the task may run it wherever it sees fit.
2. A `SynchronizationContext` whose type is not the base type -> wrap in `SynchronizationContextAwaitTaskContinuation`, which runs `MoveNext` in a work item posted to that context.
3. Otherwise a `TaskScheduler` other than `TaskScheduler.Default` -> wrap in `TaskSchedulerAwaitTaskContinuation`.
4. Otherwise -> store the `IAsyncStateMachineBox` directly (no wrapper allocation).

Note `flowExecutionContext: false` in both wrappers: the builder already flows `ExecutionContext`.

### `ConfigureAwait(false)`
The only thing it does as part of an `await` is feed `false` into `continueOnCapturedContext` here and in similar functions. It returns a different awaitable whose awaiter is a different struct type (see Ch 8 for the field cost).

### `async void`
Added only for event handlers: `EventHandler` is `void`-returning, so `button1.Click += async (sender, e) => { ... };` needs it. Problems (articles and analyzers such as VSTHRD101 flag it), chief among them delegate inference: an `async` lambda passed to an `Action` parameter is `async void`. The method returns to its caller at the first suspension and returns nothing, so the caller cannot know it is still running.

`AsyncVoidMethodBuilder` hooks the `SynchronizationContext` like EAP did:
```csharp
public static AsyncVoidMethodBuilder Create()
{
    SynchronizationContext? sc = SynchronizationContext.Current;
    sc?.OperationStarted();
    return new AsyncVoidMethodBuilder() { _synchronizationContext = sc };
}
```
`SetResult`/`SetException` call the matching `OperationCompleted`. xunit's `AsyncTestSyncContext` uses this to support `async void` tests while bounding concurrency.

## Key Concepts
- **`continueOnCapturedContext`**: flag that decides whether awaiters look at `SynchronizationContext`/`TaskScheduler`.
- **Non-default `SynchronizationContext`**: one whose runtime type is not `SynchronizationContext` itself.
- **`SynchronizationContextAwaitTaskContinuation`**: wrapper that posts `MoveNext` to the captured context.
- **`TaskSchedulerAwaitTaskContinuation`**: wrapper that schedules `MoveNext` on a non-default `TaskScheduler`.
- **`AsyncVoidMethodBuilder`**: builder for `async void`; calls `OperationStarted` in `Create` and `OperationCompleted` on completion.
- **Delegate inference trap**: async lambda bound to `Action` becomes `async void`.

## Thresholds and Numbers
| Item | Value | Line |
|---|---|---|
| Delay in the timing sample | TimeSpan.FromSeconds(10) | 1775 |
| Measured time with plain `Action` | 00:00:00.0037550 | 1793 |
| Measured time with `CountdownContext` | 00:00:10.0149074 | 1874 |
| Initial pending count in `CountdownContext` | private int _remaining = 1; | 1848 |
| Analyzer flagging `async void` | VSTHRD101 | 1767 |

## Worked Example
`Time(Action action)` starts a `Stopwatch`, calls `action()`, prints the elapsed time. Passing an async lambda that awaits `Task.Delay(TimeSpan.FromSeconds(10))` prints `00:00:00.0037550`: the `async void` returned at its first await. Fix: install a `CountdownContext : SynchronizationContext` with `_remaining = 1`, `OperationStarted` incrementing, `OperationCompleted` decrementing and setting a `ManualResetEventSlim` at 0, and `SignalAndWait()` calling `OperationCompleted()` then waiting. Set it as current, call `action()`, `SignalAndWait()`, restore the old context in `finally`. Output: `00:00:10.0149074`.

## Anti-patterns
- **`async void` outside event handlers**: no task to await or observe; completion only visible through a `SynchronizationContext`.
- **Passing async lambdas to `Action` parameters**: silently produces `async void`.
- **Expecting `ConfigureAwait(false)` to change thread or `ExecutionContext` behaviour**: it only skips the scheduler checks.

## Key Takeaways
1. When the continuation need not return to the captured context, `ConfigureAwait(false)` avoids the context wrapper and lets the task run the box directly.
2. Without a non-default `SynchronizationContext` or `TaskScheduler`, `await` already stores the box directly; the checks are all `ConfigureAwait(false)` saves.
3. Use `async void` only to match `void` event-handler signatures.
4. To wait for `async void` work, use a `SynchronizationContext` that counts `OperationStarted`/`OperationCompleted`.

## Connects To
- **Ch 2**: `SynchronizationContext`, `Post`, `OperationStarted`/`OperationCompleted` introduced with EAP.
- **Ch 6**: the box-as-continuation fast path this code wraps.
- **Ch 8**: `ConfigureAwait` adds distinct awaiter fields.
