# Cheatsheet: How Async/Await Really Works in C#

## Decision rules
| Symptom or situation | Action | Why | Ch |
|---|---|---|---|
| Async method usually completes synchronously | Expect zero overhead allocation (release build); return `Task`/`ValueTask` normally | Struct state machine and struct builder stay on the stack; builder returns `Task.CompletedTask`/`Task.FromResult` | 5, 6 |
| `Task<TResult>` results often available synchronously on a hot path | Return `ValueTask<TResult>` | Avoids the `Task<TResult>` allocation when the result is known at return | 3 |
| Async method suspends often on a hot path and returns `ValueTask` | Try `[AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]`, then measure | Rents the box from a per-thread/per-core cache: amortized zero allocation | 6 |
| Need allocation-free async completion of a leaf operation with bounded concurrency | Implement a pooled `IValueTaskSource<TResult>` | Sources can be reset and reused; `Socket` keeps one for receive, one for send | 3 |
| Profiler shows `Action` or `QueueUserWorkItemCallback` per await on .NET Core | Check for non-CoreLib awaiters | Only CoreLib awaiters take the box itself as the continuation | 6 |
| Profiler shows `ExecutionContext` allocations on .NET Core | Look for `AsyncLocal<T>` writes | Flowing is a field read; every change allocates a new immutable context | 6 |
| Continuation need not return to UI/custom context | `ConfigureAwait(false)` | Skips the `SynchronizationContext`/`TaskScheduler` checks and the wrapper continuation | 7 |
| Ambient value must survive an await | Use `AsyncLocal<T>`, not `[ThreadStatic]` | Continuation may run on another thread; `ExecutionContext` is captured and restored | 5 |
| Infrastructure thread must not inherit creator's context | `Thread.UnsafeStart` / `Unsafe*` APIs | Same work, no `ExecutionContext` capture | 5 |
| Debugging a stuck async method | Read `<>1__state` | -1 running now; N >= 0 suspended at about the Nth (0-based) await; -2 done | 8 |
| Large state machine | Consolidate awaiter types, avoid pre-await operands | One field per distinct awaiter type; spills add `<>7__wrapN` | 8 |
| Caller of an `Action`-typed delegate returns too early | The async lambda is `async void`; track it via a counting `SynchronizationContext` | `async void` returns at first suspension and returns nothing | 7 |
| Need to tell canceled from faulted | Inspect the `Task` directly (`Status`, `ContinueWith` filters) | `await` rethrows the original exception for both | 6 |

## Choices
| Choice | Pick the first when | Pick the second when | Ch |
|---|---|---|---|
| `Task` vs `ValueTask` (non-generic) | Only synchronous completion matters (`Task.CompletedTask` suffices) | You pool an `IValueTaskSource` for asynchronous completion | 3 |
| `Task<TResult>` vs `ValueTask<TResult>` | Result usually arrives asynchronously, or consumers await more than once | Result often synchronous; each instance awaited once | 3 |
| Default builder vs pooling builder | Few suspensions, or measurements show no gain | Many suspensions on a hot path, measured gain | 6 |
| Pool vs let the GC allocate | Object is expensive to create (large arrays, heavy constructor) | Object is tiny and cheap; GC handles short-lived objects efficiently | 6 |
| `OnCompleted` vs `UnsafeOnCompleted` (custom awaiter) | Awaiter must support partial trust / flow `ExecutionContext` itself | Called from the builder, which already flows `ExecutionContext` | 6 |
| Continue in caller vs in callback (APM) | `CompletedSynchronously == true` | `CompletedSynchronously == false` | 1 |

## Numbers
- State values: `-2` completed, `-1` initial or running, `0..N` suspended at an await. (Ch 8)
- `Task.FromResult` caches `true`/`false`, small ints (-1 through 8), `default(TResult)`. (Ch 3)
- `Socket`: up to two cached `IValueTaskSource` instances (one receive, one send); 99.999% case is at most one of each in flight. (Ch 3)
- Pool per state-machine type: one box per thread + one box per core. (Ch 6)
- Allocations with only CoreLib awaiters on .NET Core: 0 if never suspends, 1 (the box) if it does. (Ch 6)
- Profile 1000 x 1000 `await Task.Yield()`: .NET Framework allocates over a million each of `ExecutionContext`, `Action`, `MoveNextRunner`, `LogicalCallContext`, `QueueUserWorkItemCallback`, plus a thousand tasks and boxes. (Ch 6)
- Iterators and async share about 95% of compiler logic. (Ch 4)
- Builder library overhaul: .NET Core 2.1; per-method builders: .NET 6 and C# 10. (Ch 6)

## Never
- Never consume a `ValueTask` twice (CA2012). (Ch 3)
- Never use `async void` except to match a `void` event-handler signature. (Ch 7)
- Never rely on ambient changes inside an async method being visible to its caller; `Start` restores the context. (Ch 5)
- Never assume exceptions before the first await escape synchronously; they go into the task. (Ch 6)
- Never measure state-machine allocation on a debug build; it generates a class. (Ch 5)
- Never invoke a callback inline on synchronous completion in a loop; that is a stack dive. (Ch 1)
