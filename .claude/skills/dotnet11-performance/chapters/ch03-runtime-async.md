# Chapter 3: JIT: Runtime Async
<!-- source: performance-improvements-in-net-11.md lines 439-843 -->

## Core Idea
"Runtime async" moves the `async`/`await` transformation from the C# compiler into the runtime and JIT. The JIT knows liveness, call targets and which tasks are actually observed. It can therefore skip the intermediate `Task` objects, state machines and exception rethrows between directly awaited async calls. The language semantics stay exactly the same. In .NET 11 you opt in with one compiler feature switch.

## Frameworks Introduced
- **Runtime async (JIT-owned async lowering)**: for each eligible `async` method, the C# compiler emits compact, suspension-aware IL and sets a new `async` MethodImpl bit. `await` becomes a call to `System.Runtime.CompilerServices.AsyncHelpers.Await<T>(Task<T>)`.
  - When it applies: `async` methods that return `Task`, `Task<T>`, `ValueTask` or `ValueTask<T>`, in a project with the feature switch on.
  - How: the runtime and JIT create the public `Task`, recognize direct async calls, compute which values are live at each suspension point, lay out continuation objects, and generate the suspend and resume control flow. The compiler no longer generates a `<M>d__0` type, `IAsyncStateMachine`, `MoveNext`, `AsyncTaskMethodBuilder<T>` or `[AsyncStateMachine]`.
  - Limits: `async void`, async iterators and custom task-like types with custom builders still use the classic compiler transform. Some paths are not fully optimized yet and still produce less efficient code.
- **Dual MethodDescs (Task entry + AsyncCall variant)**: the VM gives a Task-returning method two identities with the same metadata token. One is the normal `Task<int> M()` signature. The other is the AsyncCall variant, which returns `int` directly and has an implicit continuation channel.
  - How: ordinary callers go through a VM-generated thunk that returns `Task<int>`. Runtime-async callers that directly await the method call the AsyncCall variant: the value comes back directly on synchronous completion, or a continuation comes back on suspension.
  - This works in both directions. A runtime-async method owns its IL in the AsyncCall variant behind a Task thunk. A classically compiled method gets an AsyncCall adapter from the VM. Mixed call chains (old libraries, old compilers) therefore keep working.
- **Await fusion across call chains**: the importer recognizes "call a Task-returning method, then await it" and calls the callee's AsyncCall variant.
  - Synchronous completion: the `T` flows back as a plain value through every fused frame. Only the outermost boundary creates the `Task<T>` the external caller expects.
  - Suspension: the runtime links continuation state for the chain and resumes it later. No intermediate `Task<T>` is created at fused edges.
  - Limits: if code *observes* the task as an object (stores it in a collection, attaches a continuation manually, `WhenAll`, and so on), the task still exists. Only boundaries that cannot be observed are removed.
- **Single-pass exception propagation**: in classic lowering, every frame wraps `MoveNext` in a try/catch, stores the exception in its task, and the awaiter rethrows it in the next frame. Ten pass-through frames mean ten throw/catch/store cycles.
  - How: on the synchronous path the exception unwinds normally through the fused calls. After a real suspension, one dispatch-loop catch walks past continuation records that have no handler and faults the observable root task once.
- **Binary-size reduction**: there is no generated state-machine type, field set or `MoveNext` per method. A 10-method chain shrinks from 10,752 to 5,632 bytes (0.52).
- **Lightweight async profiler event stream**: the runtime writes compact records to per-thread buffers. Timestamps and instruction pointers are delta-encoded and flushed in batches. A small, identifiable wrapper frame is placed on the physical stack when a continuation runs, and profilers use it to join CPU samples to the logical async stack. This adds less than 1% overhead in some measurements and makes traces about 10x smaller. The same approach was extended to classic compiler-generated state machines, so tooling sees one consistent model.

## Key Concepts
- **`runtime-async=on`**: the compiler feature flag (`<Features>$(Features);runtime-async=on</Features>`). It needs no new syntax, no `LangVersion=preview` and no `EnablePreviewFeatures`.
- **`async` MethodImpl bit**: a metadata flag (the `cil managed async` modifier in IL) that tells the runtime to transform the method.
- **`AsyncHelpers.Await<T>`**: the runtime helper the compiler emits in place of the awaiter and state-machine plumbing.
- **AsyncCall variant**: the second MethodDesc of a Task-returning method. It returns `T` directly plus an implicit continuation, and runtime-async callers use it when they await the method directly.
- **Thunk / adapter**: VM-generated glue between the public Task contract and the AsyncCall convention, in both directions.
- **Continuation record**: runtime-laid-out state for a suspended frame, holding only the values that are live at that suspension point.
- **`[RuntimeAsyncMethodGeneration(false)]`**: an experimental, non-public per-method escape hatch. The compiler recognizes it by name and signature, and you define it yourself as an internal attribute in `System.Runtime.CompilerServices`. It forces classic lowering, which is useful for A/B benchmarks in one process.
- **Behavioral compatibility**: an explicit goal is 100% compatibility. `ConfigureAwait`, synchronous completion, exceptions and cancellation behave the same, and any observable difference is a bug.

## Mental Models
- Think of runtime async as "the `Task` contract moved to where a `Task` is actually needed". Inner awaited edges become plain calls plus continuations, and only the outer edge produces a `Task`.
- Deep chains of small async helpers (validate, then helper, then transport, then OS call; or auth, retry, logging, serialization, I/O) benefit the most. Splitting code into async helpers becomes cheap.
- Exception-heavy async paths across many frames benefit hugely: cost grows with handlers, not with frames.
- `Task` vs `ValueTask` is still an API design decision (completion pattern, allocation sensitivity, call frequency, consumption rules). Runtime async covers some cases where `ValueTask<T>` was used only to avoid allocations on synchronous completion.

## Anti-patterns
- **Flattening clean async helpers into one giant method to avoid "implementation detail" Task and state-machine costs**: runtime async makes that decomposition cheap. Do not contort the source.
- **Removing a clean `await` (returning the task directly) only to save an intermediate `Task`**: the fused edge already avoids it under runtime async.
- **Switching every API to `ValueTask` because "Task allocates"**: decide by API semantics. Runtime async already removes many intermediate task allocations.
- **Turning it on everywhere without measuring**: .NET 11 aims for parity with .NET 10, and some known cases are still slower. In the benchmark below, depth 1 with a real yield and a throw is 1.30x slower.
- **Expecting allocation-free async**: real suspensions still allocate continuation state (168 B vs 248 B in the yielding benchmark), and observed tasks still exist.

## Code Examples
```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <Features>$(Features);runtime-async=on</Features>
  </PropertyGroup>
</Project>
```
- **What it demonstrates**: the whole opt-in. Most of the .NET 11 shared framework is already built this way.

```asm
; MSIL
.method private hidebysig static
    class System.Threading.Tasks.Task`1<int32> CallerAsync() cil managed async
{
    call class System.Threading.Tasks.Task`1<int32> CalleeAsync()
    call int32 System.Runtime.CompilerServices.AsyncHelpers::Await<int32>(
        class System.Threading.Tasks.Task`1<int32>)
    ret
}
```
- **What it demonstrates**: `static async Task<int> CallerAsync() => await CalleeAsync();` under runtime async compiles to three IL instructions. `ret` returns an `int` even though the signature says `Task<int>`; this is the AsyncCall convention.

```csharp
// dotnet run -c Release -f net11.0 --filter "*"   (project has runtime-async=on)
[MemoryDiagnoser(false)]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[HideColumns("Job", "Error", "StdDev", "Median", "RatioSD")]
public class Benchmarks
{
    private static readonly Task<int> s_completed = Task.FromResult(42);

    [Benchmark(Baseline = true), BenchmarkCategory("Completed")]
    public Task<int> ClassicCompleted() => ClassicCompletedOuter();

    [Benchmark, BenchmarkCategory("Completed")]
    public Task<int> RuntimeCompleted() => RuntimeCompletedOuter();

    [RuntimeAsyncMethodGeneration(false)]
    private static async Task<int> ClassicCompletedOuter() => await ClassicCompletedInner();

    [RuntimeAsyncMethodGeneration(false)]
    private static async Task<int> ClassicCompletedInner() => await s_completed;

    private static async Task<int> RuntimeCompletedOuter() => await RuntimeCompletedInner();

    private static async Task<int> RuntimeCompletedInner() => await s_completed;
}

namespace System.Runtime.CompilerServices
{
    [AttributeUsage(AttributeTargets.Method)]
    internal sealed class RuntimeAsyncMethodGenerationAttribute(bool runtimeAsync) : Attribute
    {
        public bool RuntimeAsync => runtimeAsync;
    }
}
```
- **What it demonstrates**: an A/B test of classic vs runtime lowering in the same process and on the same runtime. Use the self-defined escape-hatch attribute to pin the baseline to classic lowering.

## Reference Tables
Two-layer chain (`Outer` awaits `Inner`), .NET 11:

| Method | Mean | Ratio | Allocated | Alloc Ratio |
| --- | --- | --- | --- | --- |
| ClassicCompleted | 21.221 ns | 1.00 | 144 B | 1.00 |
| RuntimeCompleted | 6.151 ns | 0.29 | 0 B | 0.00 |
| ClassicYielding | 254.139 ns | 1.00 | 248 B | 1.00 |
| RuntimeYielding | 116.927 ns | 0.46 | 168 B | 0.68 |

Exception thrown at the bottom of an N-deep recursive async chain, then caught at the top:

| Depth | Yield | Classic | Runtime | Ratio | Alloc (C to R) |
| --- | --- | --- | --- | --- | --- |
| 1 | False | 4.727 μs | 3.558 μs | 0.75 | 1.6 KB to 1.16 KB |
| 1 | True | 6.308 μs | 8.211 μs | **1.30** | 1.68 KB to 1.42 KB |
| 10 | False | 19.469 μs | 5.885 μs | 0.30 | 15.13 KB to 2.13 KB |
| 10 | True | 24.923 μs | 6.122 μs | 0.25 | 15.63 KB to 2.88 KB |
| 30 | False | 51.302 μs | 10.721 μs | 0.21 | 84.2 KB to 5.71 KB |
| 30 | True | 65.974 μs | 11.254 μs | 0.17 | 85.53 KB to 7.72 KB |

| Lowering | SizeProbe.dll (10 chained async methods) | Ratio |
| --- | --- | --- |
| Compiler | 10,752 bytes | 1.00 |
| Runtime async | 5,632 bytes | 0.52 |

| Return type / form | Runtime async? |
| --- | --- |
| `Task`, `Task<T>`, `ValueTask`, `ValueTask<T>` | yes |
| `async void` | no (classic) |
| async iterators (`IAsyncEnumerable<T>`) | no (classic) |
| custom task-like with custom builder | no (classic) |

## Worked Example
```csharp
static async Task<int> A(bool yield) => await B(yield);
static async Task<int> B(bool yield) => await C(yield);
static async Task<int> C(bool yield)
{
    if (yield)
        await Task.Yield();

    return 42;
}
```
- **Classic lowering**: each of A, B and C gets its own struct state machine, builder and `Task<int>`. When C suspends, its task's completion wakes B's state machine, B completes its task, which wakes A, and A completes the root task. Every edge is a real task and a continuation hop. If C throws, the exception is caught, stored and rethrown three times.
- **Runtime async, `yield == false`**: A calls B's AsyncCall variant, and B calls C's. `42` returns as a plain `int` through B and A. Only the thunk at A's public boundary wraps it in a `Task<int>`. For the two-layer version this measures 21.2 ns / 144 B vs 6.2 ns / 0 B.
- **Runtime async, `yield == true`**: C suspends. The runtime links continuation records for C, B and A without an intermediate `Task<int>` per fused edge, and later resumes the chain. Two layers measure 254 ns / 248 B vs 117 ns / 168 B.
- **With a throw at depth 30**: 51.3 μs / 84.2 KB becomes 10.7 μs / 5.71 KB, because frames without handlers are no longer re-entered.

## Key Takeaways
1. Try `<Features>$(Features);runtime-async=on</Features>` on .NET 11 services and measure. The expected range is parity to large wins, with some known regressions. The default is expected to switch on in .NET 12.
2. The biggest wins are in deep chains of small `async` helpers and in exceptions that cross many async frames. The gain grows as more of the call chain is compiled with runtime async.
3. Keep writing idiomatic async code. Decompose into helpers freely, keep `await`s and `ConfigureAwait`. Semantics do not change.
4. Use `Task` by default. Use `ValueTask`/`ValueTask<T>` only when its API trade-offs fit (frequent synchronous completion, `IValueTaskSource` pooling).
5. Tasks that you store, combine or attach continuations to are still allocated. Runtime async removes only edges that cannot be observed.
6. `async void`, async iterators and custom builders stay on classic lowering. Expect no change there.
7. For A/B benchmarks in one process, define `[RuntimeAsyncMethodGeneration(false)]` yourself (it is experimental, not a shipped API) and keep it out of production code.

## Connects To
- **Ch 20**: classic compiler state machines, `AsyncTaskMethodBuilder`, `AsyncStateMachineBox`, `ExecutionContext` and `SynchronizationContext`, which are the machinery runtime async replaces or bypasses.
- **Ch 1**: the single-runtime benchmark mode and the extra feature switch these benchmarks need.
- **Ch 2**: deabstraction. Runtime async is another case of the JIT removing abstraction cost when it has more information.
- **Ch 8**: startup and deployment. Smaller IL and assemblies; the shared framework is already compiled with runtime async.
- **Ch 17**: diagnostics. The new async profiler event stream and logical async stacks.
- **runtime-async PR label**: https://github.com/dotnet/runtime/issues?q=label%3Aruntime-async%20is%3Apr (235 PRs as of 2026-09-14)

## Key PRs
- `runtime-async` label (235 PRs): the runtime/JIT reimplementation of async/await lowering, too many to list individually.
- `dotnet/runtime#127238`: lightweight async-profiler event stream (per-thread buffers, delta encoding, continuation wrapper frame).
- `dotnet/runtime#129043` (and follow-ups): the same profiler representation for classic compiler-generated state machines.
