# Chapter 8: State Machine Fields and Wrap Up
*How Async/Await Really Works in C#, lines 1879–2070*

## Core Idea
Every field on the generated struct is size that moves to the heap when the method first suspends: the state, the builder, the parameters the body uses, locals live across an `await`, one field per distinct awaiter type, and spill temporaries (`<>7__wrapN`); small source changes can remove the last three kinds.

## Frameworks and Mechanisms

### Field catalogue (for `CopyStreamToStreamAsync`)
```csharp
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
- **`<>1__state`**: -2 completed; -1 about to run for the first time *or currently running on some thread*; 0 or greater suspended, at that await. Generally the state is the 0-based index of the `await` in top-to-bottom source order (not a hard rule; some code patterns confuse the numbering). With `await A(); await B(); await C(); await D();`, state 2 almost certainly means suspended on `C()`.
- **`<>t__builder`**: `AsyncTaskMethodBuilder` for `Task`, `AsyncValueTaskMethodBuilder<TResult>` for `ValueTask<TResult>`, `AsyncVoidMethodBuilder` for `async void`, or the builder named by `[AsyncMethodBuilder(...)]` on the return type or on the method. It owns the lifecycle: create the task, complete it, mediate suspension.
- **Parameters** (`source`, `destination`): not name-mangled. Stored only if the body uses them: `async Task M(int someArgument)` that only does `await Task.Yield()` has no `someArgument` field; add `Console.WriteLine(someArgument)` and `public int someArgument;` appears.
- **Lifted locals** (`<buffer>5__2`): only locals whose value must survive an `await`. `numRead` gets no field: it is produced by `ReadAsync` and consumed by `WriteAsync` with no await in between, like a JIT keeping a value in a register.
- **Awaiter fields** (`<>u__N`): needed because `IsCompleted`/`UnsafeOnCompleted` run before the await and `GetResult` after. One field per distinct awaiter struct type, reused across awaits of the same type (a single `object` field would require boxing, which allocates).
  - Five awaits over `Task<int>` and `Task<bool>` -> two fields: `TaskAwaiter<int>`, `TaskAwaiter<bool>`.
  - Add `.ConfigureAwait(false)` to two of them -> four fields: plus `ConfiguredTaskAwaitable<int>.ConfiguredTaskAwaiter` and `ConfiguredTaskAwaitable<bool>.ConfiguredTaskAwaiter`.
- **Spill fields** (`<>7__wrapN`): a temporary computed before an `await` and needed after it. `await Task.FromResult(42) + DateTime.Now.Second` has no spill; `DateTime.Now.Second + await Task.FromResult(42)` adds `private int <>7__wrap1;` because the left operand must be preserved across the await.

### Wrap up: the three pieces
1. A universal representation for any asynchronous operation (`Task` and friends).
2. A language and compiler that rewrite normal control flow into a state-machine coroutine.
3. Patterns (awaiter, builder) that bind them.
Everything else is optimization.

## Key Concepts
- **State -2 / -1 / N**: completed / starting or running / suspended at await N.
- **`<>u__N`**: stored awaiter, one per distinct awaiter type.
- **`<>7__wrapN`**: spilled temporary kept across an await.
- **`<name>5__N`**: lifted user local.
- **Unmangled field**: a method parameter used by the body.

## Thresholds and Numbers
| Item | Value | Line |
|---|---|---|
| Completed state | If the state is -2, the operation has completed | 1916 |
| Running or not yet started | If the state is -1 | 1916 |
| Suspended | If the state is 0 or greater | 1916 |
| State numbering example | found the state value was 2 | 1925 |
| Awaits vs awaiter fields | there are five `await`s, but only two different types of awaiters | 1984 |
| With two `ConfigureAwait(false)` | four distinct struct awaiter types | 2010 |

## Diagnostics and Procedures
- **Find where a hung async method is**: inspect `<>1__state` in the debugger. -1 means some thread is executing the method's code right now; N >= 0 means suspended at roughly the (N+1)th `await` in source order.
- **Shrink a state machine**: list its fields (decompile the release build) and look for: unused parameter fields (none should exist), locals lifted only because of an await that could move, extra `<>u__N` from mixing awaiter types (for example mixing `ConfigureAwait` and plain awaits on the same task type), and `<>7__wrapN` spills from evaluating operands before an `await` in the same expression.

## Worked Example
`public async Task<int> M() => DateTime.Now.Second + await Task.FromResult(42);` produces fields `<>1__state`, `<>t__builder` (`AsyncTaskMethodBuilder<int>`), `<>7__wrap1`, `<>u__1`. Reordering to `await Task.FromResult(42) + DateTime.Now.Second` removes `<>7__wrap1`, since nothing computed before the await has to survive it.

## Anti-patterns
- **Mixing awaiter kinds needlessly**: each distinct awaiter struct type adds a field to the state machine.
- **Computing an operand before an `await` in the same expression**: forces a spill field.

## Key Takeaways
1. Consolidate the kinds of things awaited to consolidate awaiter fields.
2. Put the `await` first in an expression when the other operand can be computed after it, to avoid `<>7__wrapN`.
3. Use the state value to locate a suspended method; -1 means it is running.

## Connects To
- **Ch 4**: the same lifting and state numbering as iterators.
- **Ch 5**: the struct the entry point creates on the stack.
- **Ch 6**: this field set is what is copied into the heap box on first suspension.
- **Ch 7**: `ConfigureAwait` returns a different awaiter type.
