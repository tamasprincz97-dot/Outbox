# Chapter 4: C# Iterators to the Rescue
*How Async/Await Really Works in C#, lines 898–1100*

## Core Idea
C# 2.0 iterators are compiler-generated coroutines: a method rewritten into a state machine whose `MoveNext` resumes where it left off with lifted locals; yielding `Task`s and calling `MoveNext` from each task's continuation already gives sequential-looking async code, and about 95% of the compiler logic for iterators and async/await is shared.

## Frameworks and Mechanisms

### The iterator transform
`IEnumerable<int> Fib()` with `yield return` becomes:
```csharp
public static IEnumerable<int> Fib() => new <Fib>d__0(-2);

[CompilerGenerated]
private sealed class <Fib>d__0 : IEnumerable<int>, IEnumerable, IEnumerator<int>, IEnumerator, IDisposable
{
    private int <>1__state;
    private int <>2__current;
    private int <>l__initialThreadId;
    private int <prev>5__2, <next>5__3, <sum>5__4;   // lifted locals
    private bool MoveNext()
    {
        switch (<>1__state)
        {
            default: return false;
            case 0: <>1__state = -1; /* init */ <>2__current = <prev>5__2; <>1__state = 1; return true;
            case 1: <>1__state = -1; <>2__current = <next>5__3; <>1__state = 2; return true;
            case 2: <>1__state = -1; break;
            case 3: <>1__state = -1; <prev>5__2 = <next>5__3; <next>5__3 = <sum>5__4; break;
        }
        <sum>5__4 = <prev>5__2 + <next>5__3; <>2__current = <sum>5__4; <>1__state = 3; return true;
    }
}
```
- All method logic moves into `MoveNext`, behind a jump table on the state field.
- Locals that must survive between `MoveNext` calls are lifted to fields.
- `GetEnumerator` returns `this` (setting state 0) when state is -2 and the caller is on the creating thread (`<>l__initialThreadId == Environment.CurrentManagedThreadId`); otherwise it allocates a new instance with state 0.
- `Reset` throws `NotSupportedException`.
- Names like `<Fib>d__0` and `<>1__state` are "unspeakable": valid IL, invalid C#, so they never collide with user names. The decompiled code does not compile as-is.

### Iterators as async coroutines (`IterateAsync`)
Have the consumer, not a `foreach`, decide when to re-enter: `MoveNext`, take `Current` (a `Task`), and `ContinueWith(t => Process())` on it; when the iterator ends, complete a `TaskCompletionSource`; if `MoveNext` throws, `SetException`.
```csharp
static IEnumerable<Task> Impl(Stream source, Stream destination)
{
    var buffer = new byte[0x1000];
    while (true)
    {
        Task<int> read = source.ReadAsync(buffer, 0, buffer.Length);
        yield return read;
        int numRead = read.Result;
        if (numRead <= 0) break;
        Task write = destination.WriteAsync(buffer, 0, numRead);
        yield return write;
        write.Wait();
    }
}
```
Each `yield return` is where an `await` will be. The iterator resumes only from the yielded task's continuation, so `read.Result` and `write.Wait()` observe a completed task.

### Lineage
Developers used iterators like this before async/await (the "AsyncEnumerator" approach). The experimental Axum language had an `async` method keyword, heuristically mapped synchronous calls like `stream.Read` to their `BeginRead`/`EndRead` counterparts, generated a composable APM implementation for the async method, and integrated with `SynchronizationContext`. Axum was shelved but inspired C#'s async support.

## Key Concepts
- **Iterator**: a method with `yield return` that the compiler turns into an `IEnumerable<T>`/`IEnumerator<T>` state machine.
- **Coroutine**: a method that can be entered and exited multiple times, keeping its state.
- **Lifted local**: a local turned into a state-machine field so it persists across resumptions (`<prev>5__2`).
- **Unspeakable name**: compiler-synthesized identifier valid in IL but not in C#.
- **`<>1__state`**: the jump-table state; -2 until `GetEnumerator` sets 0, set to -1 on entry to each case, then to the next resume point before `return true`.

## Thresholds and Numbers
| Item | Value | Line |
|---|---|---|
| Iterators introduced | C# 2.0 | 900 |
| Initial iterator state from `Fib()` | new <Fib>d__0(-2) | 961 |
| Fibonacci output up to the break | 0 1 1 2 3 5 8 13 21 34 55 89 | 955 |
| Compiler logic shared by iterators and async/await | Something around 95% | 1098 |

## Worked Example
`CopyStreamToStreamAsync` as `IterateAsync(Impl(source, destination))`: `Process` calls `MoveNext`; `Impl` runs to `yield return read`; `Process` attaches `ContinueWith(t => Process())` to the read task and returns. When the read completes, `Process` runs again, `MoveNext` resumes after the `yield`, reads `read.Result`, starts the write and yields it. The loop ends with `break` on 0 bytes, `MoveNext` returns `false` and `tcs.SetResult()` completes the returned task. The control flow is ordinary C#; the iterator compiler keeps the state.

## Anti-patterns
- **Compiling decompiled state machines verbatim**: rename the unspeakable identifiers first.

## Key Takeaways
1. Read async state machines as iterator state machines: state field, jump table, lifted locals.
2. Re-entry into the coroutine is the continuation; whoever calls `MoveNext` decides where it runs.
3. Squint at `yield return` and you see `await`.

## Connects To
- **Ch 5**: the async transform generates the same kind of state machine, as a struct.
- **Ch 6**: `MoveNext` and its state numbering for awaits.
