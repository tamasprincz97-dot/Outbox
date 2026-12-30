# Chapter 3: Tasks and ValueTasks
*How Async/Await Really Works in C#, lines 656–896*

## Core Idea
`Task` is a data structure for the eventual completion of an operation with a built-in continuation, so any producer and any consumer can meet without custom glue; `ValueTask<TResult>` and `IValueTaskSource<TResult>` then remove the `Task` allocation, first for synchronous completion and then, with pooled sources, for asynchronous completion too.

## Frameworks and Mechanisms

### What a Task is (the `MyTask` model)
.NET Framework 4.0 introduced `System.Threading.Tasks.Task` ("promise"/"future" elsewhere). Minimal fields:
```csharp
class MyTask
{
    private bool _completed;
    private Exception? _error;
    private Action<MyTask>? _continuation;
    private ExecutionContext? _ec;
}
```
- `ContinueWith(action)`: under a lock, if completed, queue the action to the thread pool; otherwise store it and `ExecutionContext.Capture()`.
- `SetResult()` / `SetException(e)` -> `Complete`: under the lock, throw if already completed, store the error, mark completed, queue the stored continuation, running it under `ExecutionContext.Run(_ec, ...)` if a context was captured.
- `Wait()`: if not completed, register a continuation that sets a `ManualResetEventSlim` and block on it; then rethrow via `ExceptionDispatchInfo.Throw(_error)`.
- The task handles the race itself: the continuation runs whether the task completed before, after or concurrently with registration.

The real `Task` adds: any number of continuations (one `object` field holding either a single continuation or a `List<>`), options for queued vs synchronous continuation invocation, multiple exceptions, cancellation, and helpers like `Task.Run`.

### Producer / consumer split
`Task`'s `SetResult`/`SetException` exist but are internal; `TaskCompletionSource` is the separate producer, so a handed-out `Task` cannot be completed by its consumers. `CancellationToken` (a struct wrapping a `CancellationTokenSource`) follows the same split.

### Combinators fall out of the shared representation
- `WhenAll(t1, t2)`: shared `remaining = 2` counter, one continuation on each that records the first error and calls `SetResult`/`SetException` when `Interlocked.Decrement` reaches 0.
- `Run(action)`: queue to the pool, `SetResult` or `SetException`.
- `Delay(delay)`: a `Timer` whose callback calls `SetResult`.

### Avoiding the `Task<TResult>` allocation on synchronous completion
`Task` is a class, so each one allocates. For long-lived operations that is negligible; for frequent synchronous completions (for example `Stream.ReadAsync` over a `BufferedStream`) it is waste.
- Non-generic: return the singleton `Task.CompletedTask`.
- Cache some `Task<TResult>`s: `Task<bool>` for `true`/`false`, small `Int32` values (-1 through 8), and `default(TResult)`. `Task.FromResult` does this in recent .NET versions and allocates otherwise.
- Last-result cache: `Stream` types such as `MemoryStream` cache the last successful `Task<int>` and return it again when the next synchronous read returns the same count.

### `ValueTask<TResult>`
Started as a discriminated union of `TResult` and `Task<TResult>`:
```csharp
public readonly struct ValueTask<TResult> { private readonly Task<TResult>? _task; private readonly TResult _result; }
```
Cost: a larger return type and a little indirection; gain: no allocation when the result is known at return time.

### `IValueTaskSource<TResult>` (allocation-free asynchronous completion)
```csharp
public interface IValueTaskSource<out TResult>
{
    ValueTaskSourceStatus GetStatus(short token);
    void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags);
    TResult GetResult(short token);
}
```
`ValueTask<TResult>` replaced `_task` with `object? _obj`, which is `null`, a `Task<TResult>` or an `IValueTaskSource<TResult>`. A `Task` never goes back to incomplete; a source may cycle between complete and incomplete because a `ValueTask` may be consumed only once (hence rules like CA2012). This lets `Socket` pool sources: it caches up to two, one for receives and one for sends, since at most one of each is in flight in the 99.999% case.

Non-generic `ValueTask` and `IValueTaskSource` exist for the pooled asynchronous case; for synchronous completion alone `Task.CompletedTask` already suffices.

## Key Concepts
- **`Task`**: completion data structure with built-in, race-safe continuation registration after the fact.
- **`TaskCompletionSource`**: the producer side that owns completion.
- **`Task.CompletedTask`**: singleton for successful non-generic synchronous completion.
- **`Task.FromResult` cache**: reuses singletons for common results (`bool`, small ints, `default`).
- **`ValueTask<TResult>`**: struct holding either a result or an object (`Task<TResult>` or `IValueTaskSource<TResult>`).
- **`IValueTaskSource<TResult>`**: reusable backing object; `short token` identifies the current use.
- **Single-consumption contract**: a `ValueTask` may be awaited once; enables source reuse.

## Thresholds and Numbers
| Item | Value | Line |
|---|---|---|
| `Task` introduced | .NET Framework 4.0 | 658 |
| Cached small `Int32` range example | -1 through 8 | 845 |
| `Socket` cached sources | up to two such instances | 884 |
| In-flight receive/send assumption | 99.999% | 884 |
| Analyzer rule for ValueTask misuse | CA2012 | 884 |

## Anti-patterns
- **Consuming a `ValueTask` more than once**: the source may already be reused for another operation (CA2012).
- **Allocating a new `Task<TResult>` for every synchronously available result on a hot path**: use cached tasks, `ValueTask<TResult>`, or a pooled `IValueTaskSource<TResult>`.
- **Exposing completion methods on the consumer type**: keep them on a producer (`TaskCompletionSource`).
- **Stopping at continuations**: `ContinueWith` is still continuation-passing style and still hard to get right.

## Key Takeaways
1. Return `Task.CompletedTask` for synchronous void completion; no `ValueTask` needed for that alone.
2. Use `ValueTask<TResult>` when results are often available synchronously.
3. Use an `IValueTaskSource<TResult>` pool when even asynchronous completions must not allocate and at most a known number of operations is in flight.
4. Await each `ValueTask` exactly once.

## Connects To
- **Ch 1**: `Task` fixes APM's two problems (no shared `IAsyncResult`, continuation needed up front).
- **Ch 4**: iterators turn continuation chains back into sequential code.
- **Ch 6**: builders use `Task.CompletedTask`/`Task.FromResult` for synchronous completion and pooled boxes for `ValueTask`.
