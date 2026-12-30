# Chapter 1: In the beginning... the Asynchronous Programming Model
*How Async/Await Really Works in C#, lines 76–489*

## Core Idea
The APM (Begin/End, `IAsyncResult`) pattern is callback-based asynchrony with no runtime, library or compiler support; synchronous completion is common, so every consumer must handle it explicitly or risk stack dives, and composing operations (loops, combinators) becomes expert-only work.

## Frameworks and Mechanisms

### The APM shape (.NET Framework 1.0)
For a synchronous `int DoStuff(string arg)`:
```csharp
public IAsyncResult BeginDoStuff(string arg, AsyncCallback? callback, object? state);
public int EndDoStuff(IAsyncResult asyncResult);
```
- `Begin` takes the same parameters plus an `AsyncCallback` (the "continuation") and an opaque `state`, either may be `null`. It starts the operation, constructs an `IAsyncResult` (state goes into `AsyncState`), returns it, and passes the same instance to the callback on completion.
- `End` ensures the operation completed (blocking if it has not), returns the result and propagates exceptions.
- `IAsyncResult` members: `AsyncState`, `AsyncWaitHandle`, `IsCompleted`, `CompletedSynchronously`.
- The continuation must be known *before* `Begin` is called. There is no shared implementation of `IAsyncResult` and no common way to talk about operations, so combinators (think `Task.WhenAll`) are hard.

### Stack dives
A stack dive is repeated calls going deeper on the stack until it overflows. Begin is allowed to invoke the callback synchronously when the operation completes synchronously, and "asynchronous" operations are only *permitted* to complete asynchronously, not guaranteed to. Buffered reads are the classic case: one real read fills the buffer, the following reads are served from memory and complete synchronously. If the callback calls Begin again, each synchronous completion adds frames: caller, Begin, callback, Begin, ...

On .NET Core, socket operations complete synchronously when the OS can satisfy them (the kernel has its own receive buffer), so a recursive `BeginRead`/`EndRead` loop reading 1 byte at a time from 100,000 sent bytes overflows the stack.

### Two compensations
1. Never invoke the callback synchronously. Removes stack dives but costs performance: synchronous completions are very common, and queueing each callback adds measurable overhead.
2. Let the *caller* of Begin do the continuation work when the operation completed synchronously. APM chose this.

### `IsCompleted` vs `CompletedSynchronously`
- `IsCompleted` can be polled; it moves from `false` to `true` once and stays.
- `CompletedSynchronously` never changes. It tells the caller of Begin and the callback which one owns the continuation: `true` means the caller continues (no extra depth), `false` means the callback continues. It must not change because both sides must see the same value so the continuation runs once and only once, regardless of races.

Consumer shape that avoids stack dives:
```csharp
IAsyncResult ar = handler.BeginDoStuff(arg, iar =>
{
    if (!iar.CompletedSynchronously) { /* EndDoStuff + Use, in try/catch */ }
}, handler);
if (ar.CompletedSynchronously) { int i = handler.EndDoStuff(ar); Use(i); }
```

### Implementing a composition (`BeginCopyStreamToStream`)
Composing a read/write loop needs: a custom `MyAsyncResult : IAsyncResult` (completed flag, `CompletedSynchronously` tri-state, lazily created `ManualResetEvent`, stored error), a self-referencing `Action<IAsyncResult?>` loop delegate that alternates read and write, early `return` whenever `!iar.CompletedSynchronously`, and error routing to `ar.Complete(e)` plus `callback?.Invoke(ar)` from three places. `End` validates the `IAsyncResult` type and calls `Wait()`.

Known weaknesses even of that implementation: it locks on every operation instead of being lock-free where possible; it stores the raw `Exception` instead of an `ExceptionDispatchInfo` (which would let the call stack be augmented on propagation); it allocates per operation (a delegate per `BeginWrite` call).

## Key Concepts
- **APM / Begin/End / `IAsyncResult` pattern**: the .NET Framework 1.0 async pattern, a pattern only, with no runtime, library or compiler assistance.
- **Continuation**: the callback to run when the operation completes.
- **Stack dive**: unbounded stack growth from synchronous completions invoking callbacks that start the next operation.
- **`CompletedSynchronously`**: immutable flag that decides whether the caller or the callback runs the continuation.
- **Callback-based asynchrony**: the real problem; it does not compose with the language's control-flow constructs.

## Thresholds and Numbers
| Item | Value | Line |
|---|---|---|
| Pattern introduced | .NET Framework 1.0 | 130 |
| Buffer size in the copy examples | 0x1000 | 98 |
| Bytes sent in the stack-dive repro | 100_000 | 225 |
| Bytes read per call in the repro | `BeginRead(buffer, 0, 1` | 234 |

## Diagnostics and Procedures
- **Reproduce a stack dive**: connect two loopback sockets, send 100,000 bytes, read 1 byte at a time with `BeginRead`, and from the callback call `EndRead` then recursively issue the next `BeginRead`. On .NET Core it overflows because most reads complete synchronously.

## Anti-patterns
- **Continuing in the callback when `CompletedSynchronously` is `true`**: runs follow-on work deeper on the stack; repeated, it overflows.
- **Always queueing the callback**: safe but slow for the common synchronous-completion case.
- **A `CompletedSynchronously` that can change**: caller and callback may both, or neither, run the continuation.
- **Storing a raw `Exception` for later rethrow**: loses the ability to augment the stack; use `ExceptionDispatchInfo`.

## Key Takeaways
1. Treat synchronous completion of an "async" operation as the common case and design for it.
2. When an operation completes synchronously, let the initiating code continue in its own frame instead of the callback.
3. A continuation supplied up front, plus a per-operation result type, prevents generic composition; this is what `Task` fixes.
4. Count per-operation allocations (delegates, result objects) in any callback design.

## Connects To
- **Ch 3**: `Task` adds a built-in continuation that can be attached after the operation starts.
- **Ch 6**: the `IsCompleted` check in `MoveNext` is the async/await form of `CompletedSynchronously`; late completion is queued to avoid stack dives.
