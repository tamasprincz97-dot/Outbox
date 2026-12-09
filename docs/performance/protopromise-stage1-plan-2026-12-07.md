# Stage 1 plan: a shared-pool `ValueTask<T>` builder for three publishers (2026-12-07)

This page turns section 4 of the [internal-copy plan](protopromise-vendoring-plan-2026-12-06.md#4-stage-1-a-bounded-pooled-valuetask-builder)
into work for the three methods that [Step 0](protopromise-step0-results-2026-12-07.md) found allocating a state-machine
box about once per message. Where the two differ (namespace, counters, micro arms, P03, the suppressed-flow test), this
page replaces sections 4 and 5 of the internal-copy plan for Stage 1. It was revised after
[its first review](protopromise-stage1-plan-review-2026-12-07.md) and after Goldfish review rounds
[1](protopromise-stage1-plan-goldfish-round1-2026-12-07.md), [2](protopromise-stage1-plan-goldfish-round2-2026-12-07.md),
[3](protopromise-stage1-plan-goldfish-round3-2026-12-08.md), [4](protopromise-stage1-plan-goldfish-round4-2026-12-08.md)
and [5](protopromise-stage1-plan-goldfish-round5-2026-12-08.md);
section 7 maps each finding to its change.

| Publisher | File | Method | Box B/message |
| --- | --- | --- | --- |
| RabbitMQ AMQP 1.0 | `Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/RabbitMqAmqp10OutboxPublisher.cs` | `PublishCoreAsync` | 399.7 |
| Dekaf | `Princz.Outbox.Transport.KafkaDekaf/Outbox/BackgroundService/KafkaDekafOutboxPublisher.cs` | `PublishAsync` | 335.2 |
| NATS JetStream | `Princz.Outbox.Transport.Nats/Outbox/BackgroundService/NatsOutboxPublisher.cs` | `SendAsync` | 154.8 |

All three return `ValueTask<OutboxPublishResult>` and use `PoolingAsyncValueTaskMethodBuilder<>`.

**Result (2026-12-08, NATS revised 2026-12-09):** all three publishers adopt the shared-pool builder. The runs and
their decisions are in the gates file and its revisions
[b](protopromise-stage1-gates-2026-12-08b.md) (four producers in the time runs),
[c](protopromise-stage1-gates-2026-12-08c.md) (rule 2 counts a box for at least 99% of admitted messages, because a
send that completes synchronously rents none) and [d](protopromise-stage1-gates-2026-12-09.md) (the NATS rerun under
revision c).

| Publisher | Rule 1: median saving | Time rate | Verdict |
| --- | --- | --- | --- |
| RabbitMQ AMQP 1.0 | 291 B/message (noise 6.6) | 3,000/s | Adopt: rules 2 and 3 pass, no screen failures |
| Dekaf | 169 B/message (noise 8.5) | 1,500/s | Adopt: rules 2 and 3 pass, no screen failures; no waiter |
| NATS JetStream | 131 B/message (noise 76.6) | 3,000/s | Adopt (revision d): rules 2 and 3 pass, no screen failures |

At least one candidate run had a gen1 collection for every transport, so the gen2 limit was exercised. Under revision
b, NATS failed the screen in 2 of 5 candidate runs and fell back; the revision d rerun, same builds and command, had
no failures, and the fall-back commit is reverted on `perf/protopromise-stage1`. Multi-second stalls in
60,000-message runs remain unexplained and may explain revision b's NATS screen failures.

## 1. Why the BCL pool misses

Checked against dotnet/runtime tag v10.0.15 (`a3788b7`). `PoolingAsyncValueTaskMethodBuilderT.cs`,
`ManualResetValueTaskSourceCore.cs` and `AsyncMethodBuilderCore.cs` are byte-identical at v10.0.0 (`60629d1`), v10.0.15
and `release/10.0` on 2026-12-07.

- A box is rented only when the method first yields. It comes from the renting thread's thread-static slot, then the
  current core's slot, else it is allocated. There is no setting for the cache size.
- It is returned when its result is read (`GetResult`), to the reading thread's thread-static slot, else that core's
  slot, else it is dropped.
- On the common successful path all three methods yield: each waits for the broker's answer. Cancellation or an
  already completed result can end a call without yielding.

The dispatcher's window (`OutboxDispatcher.PublishInWindowAsync`) starts up to 16 publishes, registers a callback on
each, and reads each result once in `Observe`: from `Reap` after that callback has run, or from `Add` when the publish
completed before registration. Two effects can each exhaust a one-slot-per-thread, one-slot-per-core cache:

- **Bursts.** Up to 16 boxes are outstanding at once. Even if every result came back on the renting thread, two slots
  cannot hold 16 boxes, so the next burst allocates most of its boxes.
- **Locality.** The client's completion thread, the publisher's resumption thread, and the thread that reads the result
  in `Reap` can all differ from the renting thread. A box returned elsewhere is not found by the next rent.

Step 0 sampled allocations by type and did not record thread identities, so it does not say which effect dominates.
Both are covered by a pool that all threads share and that holds more than one window's worth of boxes. That is the idea
Stage 1 takes from ProtoPromise (`PoolInternal.cs`).

**Dekaf.** Its `ProduceAsync` result is already pooled by Dekaf (thomhurst/Dekaf c03199d, `KafkaProducer.RentCompletion`)
and, with `acks=all`, completes on the broker's response with continuations run asynchronously. The box is the
library's. When a hand-written waiter with no state machine is measured instead is stated once, in section 3, "Fall
back"; its requirements are in [the earlier review's finding 6](protopromise-stage1-plan-review-2026-12-07.md) and are
not Stage 1 work.

## 2. The builder

**Scope:** `ValueTask<TResult>` only. A non-generic `ValueTask` builder waits for a measured call site that needs it.

**Source to adapt:** the local copies in `C:\Users\tamas\source\repos\Outbox-wt\stage1-context\` (fetched from v10.0.0,
identical to v10.0.15 for the files above). File headers name `dotnet/runtime v10.0.15 (a3788b7)` and the upstream path.

### Types

All in namespace `Princz.Outbox.Threading`, assembly `Princz.Outbox`:

| Type | File | Shape |
| --- | --- | --- |
| `SharedPoolValueTaskMethodBuilder<TResult>` | `Princz.Outbox/Threading/SharedPoolValueTaskMethodBuilder.cs` | mutable `struct`; fields `SharedPoolBox<TResult>? _box`, `TResult _result`, `bool _syncDone` |
| `SharedPoolBox<TResult>` | `Princz.Outbox/Threading/SharedPoolBox.cs` | `abstract class : IValueTaskSource<TResult>`; field `protected ManualResetValueTaskSourceCore<TResult> _core`; `Version`, `SetResult`, `SetException`, `GetStatus`, `OnCompleted` forward to `_core`; `GetResult` is abstract |
| `SharedPoolBox<TResult, TStateMachine>` | same file | `sealed`; fields `TStateMachine? StateMachine`, `ExecutionContext? Context`, `readonly Action _moveNext` (created in the constructor) exposed as the `MoveNextAction` property, `static readonly ContextCallback s_callback`, `static readonly BoxPool<…> Pool = new(typeof(TStateMachine).FullName ?? typeof(TStateMachine).Name)` |
| `SyncFaultBox<TResult>` | same file | `sealed : SharedPoolBox<TResult>`; never pooled, never counted; its `GetResult` does not recycle |
| `BoxPool<TBox>` | `Princz.Outbox/Threading/BoxPool.cs` | `sealed class`, constructor `(string name)` registers it; `TBox? TryRent()` returns null on a miss and the caller allocates; `Return(TBox)` |
| `BoxPoolCounters` | same file | `readonly record struct (Name, Rented, Missed, Returned, Dropped, Retained, PeakRetained, PeakOutstanding, Contended)`: one pool at one moment |
| `BoxPoolSnapshot` | same file | `sealed record (Pools, Total)`: every pool's counters, ordered by name, and their sum named `total` |
| `BoxPoolDiagnostics` | same file | non-generic `static class`; `Register(Func<BoxPoolCounters>)`, called by the pool's constructor, and `Snapshot()` |

`SharedPoolValueTaskMethodBuilder.cs` and `SharedPoolBox.cs` keep the upstream two-line .NET Foundation MIT header and
add the adapted-from line. `BoxPool.cs` is the library's own and has no header. The library runs every
analyzer; a targeted `#pragma warning disable <id> // <reason>` is allowed where adapted code needs it, as in
`OutboxDispatcher.cs`.

The builder is `internal`. The first implementation step compiles one transport method against it. If the compiler
rejects an internal builder used through `InternalsVisibleTo`, make the builder `public` with
`[EditorBrowsable(EditorBrowsableState.Never)]` and keep every other type internal. Its members are `public` either way.

### Builder members

The C# pattern for `[AsyncMethodBuilder(typeof(SharedPoolValueTaskMethodBuilder<>))]` needs exactly these:

- `public static SharedPoolValueTaskMethodBuilder<TResult> Create() => default;`
- `public void Start<TSM>(ref TSM sm) where TSM : IAsyncStateMachine => default(AsyncValueTaskMethodBuilder<TResult>).Start(ref sm);`
  The public BCL `Start` saves and restores the execution and synchronization contexts around the first `MoveNext`.
- `public void SetStateMachine(IAsyncStateMachine sm)`: throws `ArgumentNullException` on null, else does nothing.
- `public void SetResult(TResult r)`: with no box, stores `_result` and sets `_syncDone`; else `_box.SetResult(r)`.
- `public void SetException(Exception e)`: with no box, creates a `SyncFaultBox<TResult>`; then `_box.SetException(e)`.
  The core reports an `OperationCanceledException` as canceled whatever its token, as the BCL does. `ValueTask.FromCanceled`
  is not a substitute: it needs an already canceled token and replaces the exception.
- `public ValueTask<TResult> Task`: `_syncDone ? new(_result) : new(_box, _box.Version)`. With neither (not reachable
  from compiler-generated code) it throws `InvalidOperationException`.
- `public void AwaitOnCompleted<TAwaiter, TSM>(ref TAwaiter a, ref TSM sm)` and `AwaitUnsafeOnCompleted<…>`: get the box
  (below), then call `a.OnCompleted(box.MoveNextAction)` or `a.UnsafeOnCompleted(box.MoveNextAction)` inside `try`. On an
  exception, rethrow it on the thread pool, as the BCL's `Task.ThrowAsync` does:
  `ThreadPool.UnsafeQueueUserWorkItem(static s => s.Throw(), ExceptionDispatchInfo.Capture(e), preferLocal: false)`. It
  never returns into the state machine, because a callback that registered before the throw could otherwise run
  `MoveNext` while the method's own `catch` runs. The box is left rented and is not recycled. Both methods stay generic
  over `TAwaiter` with `ref` parameters, so struct awaiters are not boxed.

**Getting the box**, in the BCL's order: capture `ExecutionContext.Capture()` (null when flow is suppressed, `Default`
when nothing flows). If `_box` is already a `SharedPoolBox<TResult, TSM>`, store the context only if it changed and
return it. Otherwise rent from the pool, assign `_box` first, then copy the state machine into the box, then set the
context.

Async debugging views lose the BCL's `m_task`/`ObjectIdForDebugger` tracking for these three methods. Accepted.

### Await and context behavior

- **Suspension.** One `Action` per box, created in its constructor, is passed to the awaiter's own `UnsafeOnCompleted`
  (for `ICriticalNotifyCompletion`) or `OnCompleted`. The awaiter keeps its configuration: `ConfigureAwait(false)`, a
  captured `SynchronizationContext` or a non-default `TaskScheduler` behave as with the BCL builder. There is no
  thread-pool hop of the builder's own.
- **Resumption.** `MoveNext` is called on the box's `StateMachine` field in place, never on a local copy: a struct
  state machine copied to a local loses its state. The action reads `Context`; if null it calls `StateMachine!.MoveNext()` directly, so the method resumes
  with the completing thread's ambient state, as the BCL does. Otherwise it calls
  `ExecutionContext.Run(Context, s_callback, this)` with a static callback; `Run` maps `Default` to a fast path, as the
  BCL's internal `RunInternal` does.
- **No box field is read or written after `StateMachine.MoveNext()` returns,** neither by the action nor by the
  callback. The method's last action is `SetResult`/`SetException`, and an inline continuation may recycle the box and
  another thread rent it before `MoveNext` unwinds.
- **The returned `ValueTask`.** `OnCompleted` on the box forwards its arguments and flags to the core unchanged. The
  core's `RunContinuationsAsynchronously` stays false, as in the BCL builder.

**What public APIs cost.** Registration stores the cached `Action` and allocates nothing. The BCL passes its box itself
to `Task` and `ValueTask` awaiters through internal interfaces (`IStateMachineBoxAwareAwaiter`,
`TaskAwaiter.UnsafeOnCompletedInternal`), so the thread pool can queue the box with no wrapper. The copy cannot. When
the awaited operation schedules its continuation instead of running it inline, the runtime wraps the `Action`:

- an `IValueTaskSource` with `RunContinuationsAsynchronously`, or one completed before registration:
  `QueueUserWorkItemCallbackDefaultContext<object>`, about 32 B per resume;
- a `Task` created with `RunContinuationsAsynchronously`, a completion racing registration, or a resume where inlining
  is not allowed: `AwaitTaskContinuation`, about 40 B per resume.

Dekaf schedules on every message, so expect about 32 B/message to remain there instead of 335 B. AMQP 1.0 (a client
`Task`, through `WaitAsync`) and NATS (`RequestAsync`'s `ValueTask`) pay it only if their clients schedule; the micro
benchmark and the totals measure it. ProtoPromise's builder pays the same cost for non-ProtoPromise awaiters.

### Box ownership and return

- **Consumer contract.** One read per operation, made before any continuation is registered or from or after the
  registered continuation. A read after the core reports completion but before the completer has invoked the
  continuation is outside the contract: `Reset` would clear fields the completer still reads. Two concurrent reads with
  the same token are also outside it. Every consumer in the repository keeps to it: the dispatcher reads each result
  once, in `Observe`, which `Add` calls for a publish that completed before registration and `Reap` calls after the
  registered callback has run; `PublishAtAsync`, NATS's batch loop and public callers of `PublishAsync` use `await`.
- **`GetResult(token)`**, unlike the BCL, which recycles even on a bad read:

  ```csharp
  if (_core.GetStatus(token) == ValueTaskSourceStatus.Pending) throw new InvalidOperationException(); // also validates the token
  try { return _core.GetResult(token); }
  finally { StateMachine = default; Context = null; _core.Reset(); Pool.Return(this); }
  ```

  A stale or premature read throws without recycling a live box. A valid read returns the result or lets the stored
  exception or cancellation propagate, and recycles in either case. `Reset` advances the version, so a later read with
  the old token throws from `GetStatus`.
- Every read of the box's fields happens before `Pool.Return`, because another thread may rent it at once.
- The cached `Action` stays on the box; it targets only the box.

### Pool

- `BoxPool<TBox>`: a `TBox?[256]` array and an `int` count under a `System.Threading.Lock`; one push or one pop per lock
  hold. A pop clears its slot. A return to a full pool drops the box. The cap applies to idle boxes per generated method,
  process-wide, shared by every pipeline in the process.
- **Why not `Microsoft.Extensions.ObjectPool`.** Its `DefaultObjectPool<T>` is already referenced, bounded and
  lock-free, but it does not report drops, retained depth or outstanding count, which the gates read, and it allows a
  pool-wide hidden fast slot. `BoxPool.cs`, with the counters and the registry, is about 160 lines.
- **Sizing.** The default deployment has one window of 16 publishes; the harness operating point below has 4 batches of
  16, so 64. The stress setting is 16 batches of 64, so 1,024 outstanding, which can overflow 256 and miss on the next
  wave. Neither the library (`PublishParallelism` has no upper bound) nor the harness (256 per batch) caps it. The
  counters and the on-demand wide-concurrency run (section 6) measure this; the cap or the lock change only on
  measurement, in a step after Stage 1.
- ponytail: one lock per box type, taken twice per message. If `Contended` shows up, the upgrade is a lock-free bounded
  array with an `Interlocked` index, still shared by all threads. Per-core stripes without sharing would bring back the
  locality problem.

### Diagnostics

Always on, updated inside the lock each push or pop already takes, so they cost a few instructions and need no switch:

| Counter | Meaning |
| --- | --- |
| `Rented` | pops attempted, hits and misses |
| `Missed` | pops on an empty pool, so a new box was allocated |
| `Returned` | pushes attempted |
| `Dropped` | pushes on a full pool |
| `Retained`, `PeakRetained` | current and highest count |
| `PeakOutstanding` | highest `Rented - Returned` |
| `Contended` | `Lock.TryEnter()` failed before the blocking `Enter()` |

`BoxPoolDiagnostics.Snapshot()` returns one record per pool, keyed by `typeof(TStateMachine).FullName` (for example
`…RabbitMqAmqp10OutboxPublisher+<PublishCoreAsync>d__37`), plus totals. A pool registers when its box type's static
field is first initialized, so a method that never yielded has no record yet. Tests find their method's record by the key
containing `+<MethodName>d__` and treat a missing record as all zeros; each test uses its own async methods, so pools do
not leak between tests. Tests tell whether an operation reused a box by reflecting on `ValueTask<int>._obj`.

`Princz.Outbox/Global.cs` gains `InternalsVisibleTo("Outbox.EndToEnd")`. The harness records two snapshots: right after
the warm-up's database check (`Program.cs`, after warm-up) and right after the measured run's database check. At both
points it also reads `GC.CollectionCount(0)`, `(1)`, `(2)` and `GC.GetTotalPauseDuration()`. With `--warmup 0` the first
snapshot is taken before the measured run. `BenchmarkReport.cs` writes:

- `boxPools: { afterWarmup, afterFinal, delta }`, each a snapshot `{ pools: [...], total }`.
- In `delta`, `rented`, `missed`, `returned`, `dropped`, `retained` and `contended` are differences, `afterFinal` minus
  `afterWarmup`; a pool first used in the measured run counts from zero. `retained` can be negative. `peakRetained` and
  `peakOutstanding` are copied from `afterFinal`: they are lifetime values from process start, warm-up included.
- `gc: { gen0, gen1, gen2, pauseMs }`, the measured window's differences between the same two points.

The JSON is camelCase. In the `--output` file the report sits under `report`, so the paths are
`report.boxPools.delta.pools[]`, `report.boxPools.afterFinal.pools[]` and `report.gc`. A transport's record is the
entry of `pools[]` whose `name` contains `+<MethodName>d__`, for example `+<PublishCoreAsync>d__`.

### Call sites

The three methods change their attribute from `PoolingAsyncValueTaskMethodBuilder<>` to
`SharedPoolValueTaskMethodBuilder<>`, plus a `using Princz.Outbox.Threading;`. Nothing else in them changes.

### Notices

`Princz.Outbox/THIRD-PARTY-NOTICES.md`, packed into the `.nupkg` by
`<None Update="THIRD-PARTY-NOTICES.md" Pack="true" PackagePath="\" />` in `Princz.Outbox/Princz.Outbox.csproj` (the
file is already a default `None` item). `Princz.Outbox.Benchmark/THIRD-PARTY-NOTICES.md` is the format to follow:

- The .NET Foundation copyright and full MIT grant, with the upstream revision and the path of the adapted file,
  `PoolingAsyncValueTaskMethodBuilderT.cs`.
- A credit to ProtoPromise for the shared-pool design. The pool is written for the library, not copied; if any
  ProtoPromise code is copied or adapted, its copyright, MIT grant and revision (a9ecd30) are added as well.

## 3. Gates

This section replaces the guide's
[Stage 1 section](protopromise-benchmarks-guide.md#stage-1-measure-the-shipped-path-pairs); the guide supplies only the
commands linked from here.

Before any measured run the owner writes the gates file, `docs/performance/protopromise-stage1-gates-<date>.md` on the
docs branch, with the 50 B/message threshold of rule 1, the p99 budget, the rate step, the rate floor, the SHAs of the
baseline and candidate builds, and "NATS batch publishing in scope: yes/no". It is not committed to
`perf/protopromise-stage1`: that would move the candidate head after the baseline is cut and make the recorded SHA
stale. The values below are defaults the owner may change then, not after. Verdicts are per transport.

Every run sets `OUTBOX_BENCHMARK_SOURCE_COMMIT` to the SHA of the build it measures. `Outbox.EndToEnd` writes it to
`report.sourceCommit`; `Outbox.Comparisons` does not read it, so the owner records the SHA next to each totals output
directory.

**Builds compared.** *Candidate* is the head of `perf/protopromise-stage1`. *Baseline* is branch
`perf/protopromise-stage1-baseline`: one commit on the candidate that reverts only the three attributes to
`PoolingAsyncValueTaskMethodBuilder<>`, so library, harness and report code are identical. Check it out in a sibling
worktree outside the repository folder; a nested worktree breaks BenchmarkDotNet
([guide, Step 1](protopromise-benchmarks-guide.md#step-1-get-the-code-and-build-it)). *A/A* is baseline against
baseline. Every comparison below is one A/A pair, then five baseline/candidate pairs, alternating order.

**Correctness tests** in `Princz.Outbox.Test/TestCases/SharedPoolBuilderTests.cs`, deterministic. Helpers in
`Princz.Outbox.Test/TestUtils/ControlledValueTaskSource.cs`: an `IValueTaskSource<int>` over
`ManualResetValueTaskSourceCore<int>` whose `RunContinuationsAsynchronously` is set per test and which the test completes
on a thread it chooses; a recording `SynchronizationContext`; and a `TaskScheduler` that runs on one named thread.

*Differential*: each case has a twin method per builder attribute and asserts the same observations from both.

- Ambient state (`Activity.Current`, an `AsyncLocal<int>`, a scope of a `LoggerExternalScopeProvider`) set before the
  first await and changed between two suspensions is seen after each resumption, with and without
  `ConfigureAwait(false)`.
- Suppressed flow (`ExecutionContext.SuppressFlow`): completed inline on a thread with its own `AsyncLocal` value, the
  method resumes seeing the completing thread's value with both builders.
- Under the recording `SynchronizationContext` and under the one-thread `TaskScheduler`, a plain await posts or runs
  there and `ConfigureAwait(false)` does not, with both builders. Each case awaits inside the method and also consumes
  the returned `ValueTask` with `await`.
- A synchronous exception and an `OperationCanceledException` with a default token surface from the returned
  `ValueTask` as faulted and canceled, with the same exception object.

*Shared-pool only* (the BCL builder has no counters and recycles on any read):

- Synchronous success, a synchronous exception and a synchronous cancellation rent no box (`Rented` unchanged).
- Delayed consumption after success, fault and cancellation: the result, exception or cancellation token survives;
  `Returned` rises by one; the next operation reuses the box (`Missed` unchanged, `Retained` back to its prior value).
- A read with the old token after the box is reused throws `InvalidOperationException` and leaves the new operation
  intact. A read before completion throws and does not change `Returned`.
- A read made inside the registered continuation recycles the box and the method completes normally.
- Concurrent operations on many threads with distinct `AsyncLocal` values stay isolated across box reuse.
- Burst: from a cold pool, 300 operations pending at once, then all completed and read. Expect `Rented` 300, `Missed`
  300, `Returned` 300, `Dropped` 44, `Retained` 256, `PeakOutstanding` 300. A second burst of 256 then gives `Missed` 0.

A registration exception is rethrown on the thread pool and ends the test host, so it is a code-review item, not a test.

**Transport tests:** the existing AMQP 1.0, Dekaf and NATS publisher tests pass unchanged.

**Micro benchmarks on WSL2.** Diagnostic, on demand for the Stage 2 decision; they do not decide adoption. The
`SharedPoolGeneric` arms of P01 and P04 and `P07_ResumeCost` (`ProtoPromiseBenchmarks.cs`) are informational in
`micro.py`. Run and report with the guide's [Step 4](protopromise-benchmarks-guide.md#step-4-measure) and
[Step 5](protopromise-benchmarks-guide.md#step-5-report) commands; `micro.py report` exits 2 on a P-only run, as expected.

**Allocation on the shipped path:**

- **Totals.** `Outbox.Comparisons` publisher lane, one row per invocation, each into a fresh directory:

  ```bash
  OUTBOX_COMPARISON_PAYLOADS=8192 OUTBOX_COMPARISON_PUBLISHERS=<row> dotnet run -c Release \
    --project benchmarks/Outbox.Comparisons -- --publishers --samples 5 --iterations 20 --output <fresh dir>
  ```

  `<row>` is `RabbitMQ.AMQP.Client-confirmed-raw-p16`, `Dekaf-confirmed-raw-p16` or `NATS.JetStream-confirmed-raw-p16`.
  The rows land in `<fresh dir>/samples.json`. The deciding cell is `PayloadBytes` 8192 and `BatchSize` 100. A run's
  value is the median over its five samples of `AllocatedBytesPerOperation / 100`, in B/message. `BatchSize` 1 is
  diagnostic, because one publish in flight mostly hits the BCL's thread slot. This catches cost that moves from boxes
  into work items, delegates or awaiters. A totals run is complete when the process exits 0 and `samples.json` has five
  rows for the deciding cell.
- The box profile and the wide-concurrency run do not decide Stage 1; they are in section 6.

**Time on the shipped path:**

- `Outbox.EndToEnd` at the 3,000 messages/s operating point of `benchmarks/Outbox.EndToEnd/README.md`, clean Release
  builds, once per transport with `<broker>` set to `rabbitmq-amqp10`, `kafka-dekaf` and `jetstream`:

  ```bash
  dotnet run -c Release --project benchmarks/Outbox.EndToEnd -- --broker <broker> --codec json --bytes 8192 \
    --messages 20000 --warmup 500 --consumers 8 --inbox-batch 16 --concurrent-batches 4 --producer-batch 10 \
    --offered-rate 3000 --p99-budget-ms 100 --publish-parallelism 16 --batch-publish 0 --run-timeout-seconds 1800 \
    --drain-timeout-seconds 1800 --output <fresh file>
  ```

  The default `--broker rabbitmq` is AMQP 0.9.1, which Stage 1 does not change. Dekaf defaults to
  `--codec messagepack`; `--codec json` on all three matches the totals lane. The 100 ms budget is the one
  `run-quiet-session.ps1` uses; the owner may change it in the gates file before any run. The harness computes
  `sustainableScreen` only with a positive budget, so a null `report.sustainableScreen` marks a misconfigured run:
  discard and rerun it. `--run-timeout-seconds` (default 180, range 1 to 86,400) bounds the whole run, drain included,
  so it is raised to match the drain timeout.
- **Incomplete runs.** A time run that crashes or times out exits non-zero or leaves only `<output>.incomplete.json`.
  - A step is one run of one pair at one rate, totals or time. A misconfigured run of either build, or an incomplete
    baseline or A/A run, is rerun, at most three attempts per step. After the third failed attempt the transport's verdict is inconclusive and
    it keeps the BCL builder.
  - An incomplete candidate totals run fails rule 1.
  - A candidate time run that exits non-zero or writes no report, while its paired baseline completed, is its own
    outcome, not a pool failure. It stops adoption for all three transports, which share the builder, until the cause
    is found. Rule 3 is computed only over a complete set of five pairs.
- Read `report.firstBusinessHandlerMessagesPerSecond`, `report.producerCommitToFirstHandlerMs.p99`,
  `report.sustainableScreen` and `report.gc` (`gen0`, `gen1`, `pauseMs`). Retained boxes that reach gen2 are written on
  every rent, so a card-marking cost could show up in p99, gen0 count or pause time and not in throughput.
- **The gen2 limit.** The gen2 and card-marking risk counts as exercised when at least one candidate run at the chosen
  rate has `report.gc.gen1` ≥ 1 in the measured window, because a box reaches gen2 by surviving a gen1 collection; otherwise the risk row in section
  4 records it as unmeasured.
- **The rate.** Chosen per transport, from baseline runs only; the A/A pair's runs count as baseline runs. A rate is
  sustained when every baseline run at it reports `sustainableScreen` true. Start at 3,000 messages/s. When any
  baseline run fails the screen at a rate, discard every run at that rate, of both builds, and restart the A/A pair
  and the five pairs 500 messages/s lower. The floor is 1,500 messages/s: if 1,500 is not sustained, the transport's
  time verdict is inconclusive and it falls back. The step-down starts new steps; it does not use up attempts. The
  noise and the verdicts use only runs at the chosen rate.
- **The screen.** A transport's time gate regresses on the screen when at least 2 of the 5 candidate runs fail
  `sustainableScreen` where their paired baselines pass.
- At a sustained paced rate both builds deliver the offered rate, so throughput is a sanity check only; p99, the screen
  and GC decide. Expect no measurable throughput gain: 335 B/message at 3,000 messages/s is about 1 MB/s.
- What 50 B/message buys: 1 MB less allocation per 20,000 messages. That is below one gen0 budget, which is several MB
  or more, so expect at most about one gen0 collection fewer per window; the runs give the real figure.
- NATS batch mode also calls `SendAsync`. If the gates file says NATS batch publishing is in scope, run a NATS `--batch-publish 1`
  comparison as well: a full one, with its own A/A pair, five pairs and chosen rate, and rules 2 and 3 must hold for it
  too. Dekaf's batch path uses `TryFire` and is not changed.

**Noise and verdicts.** For each metric, a pair's effect is candidate minus baseline. The noise is the larger of the
A/A pair's absolute difference and half the range of the five baseline runs. Rule 1 below is the only improvement test.
Rules 2 and 3 are regression tests only: a metric in rule 3 regresses when the median effect is worse than the noise
and at least four of the five effects are adverse. A better p99, gen0 count or GC pause is recorded, not judged.

**Adopt** a transport when all hold:

1. In the totals' deciding cell, the median saving (baseline minus candidate) is at least 50 B/message and above the
   noise, and all five savings are positive.
2. In every candidate time run, the transport's record in `report.boxPools.delta.pools[]` exists with `rented` at
   least `report.admittedMessages` (a paced run can drop messages before commit; drops are judged by the screen
   alone), `missed` at most 1% of `rented`, and `dropped` 0.
3. At the chosen rate, p99, gen0 count and GC pause do not regress, and the screen does not regress as defined in
   "The screen" above.

**Fall back** per transport: a transport that fails keeps the BCL builder. A transport that fails only rule 2 also
falls back in Stage 1; retuning the pool's cap or lock is a later step. A transport whose verdict is inconclusive (no
sustained rate at the floor, or three failed attempts at one step) falls back. A crashed candidate time run
("Incomplete runs" above) stops adoption for all three until its cause is found. If Dekaf fails rule 1 or rule 3, the
waiter is measured as a separate candidate after Stage 1, whatever the other transports do. A Dekaf failure of rule 2
only, or an inconclusive Dekaf verdict, falls back with no waiter.
If no transport is adopted, do not merge `perf/protopromise-stage1`; record the verdicts on `main`. If some are adopted,
a revert commit on the branch first sets the attribute of each transport not adopted back to
`PoolingAsyncValueTaskMethodBuilder<>`, then the branch is merged.

## 4. Risks

| Risk | Mitigation |
| --- | --- |
| The adapted code drifts from later runtime fixes | Headers pin v10.0.15; re-diff the three upstream files at each .NET major upgrade |
| A consumer outside the contract (read in the completion window, double read) corrupts a shared, process-wide pool | Every consumer in the repository keeps to the contract (section 2); it is in the box's doc comment; the pre-read check stops stale reads and reads before completion, not a read in the completion window |
| A registration exception ends the process | Same as the BCL; code review |
| About 32–40 B per scheduled resume remains | Measured by the totals; the adopt rule needs a net drop. `P07_ResumeCost` explains it, on demand |
| Up to 256 idle boxes per method stay in gen2 | Bounded: three methods. Exercised only if at least one candidate run at the chosen rate has `report.gc.gen1` ≥ 1; otherwise recorded as unmeasured (section 3, "The gen2 limit") |
| Lock contention at wide concurrency | `contended` counter, read in the on-demand wide-concurrency run (section 6); upgrade path in "Pool" |

## 5. Order of work

1. An implementation agent, on branch `perf/protopromise-stage1` from `main`, creates or modifies:

   | Action | Path |
   | --- | --- |
   | Create | `Princz.Outbox/Threading/SharedPoolValueTaskMethodBuilder.cs`, `SharedPoolBox.cs`, `BoxPool.cs` |
   | Create | `Princz.Outbox/THIRD-PARTY-NOTICES.md` |
   | Modify | `Princz.Outbox/Princz.Outbox.csproj` (pack the notice), `Princz.Outbox/Global.cs` (`Outbox.EndToEnd`) |
   | Modify | the three publisher files in the table at the top (attribute and `using` only) |
   | Create | `Princz.Outbox.Test/TestCases/SharedPoolBuilderTests.cs`, `Princz.Outbox.Test/TestUtils/ControlledValueTaskSource.cs` |
   | Modify | `Princz.Outbox.Benchmark/Benchmarks/Micro/ProtoPromiseBenchmarks.cs` (P01, P04 arms; `P07_ResumeCost`) |
   | Modify | `Princz.Outbox.Benchmark/Benchmarks/Micro/NewIdeaBenchmarks.cs` (`DeliverySource` flag) |
   | Modify | `benchmarks/Outbox.EndToEnd/Program.cs` (snapshots), `benchmarks/Outbox.EndToEnd/BenchmarkReport.cs` (`boxPools`, `gc`) |
   | Modify | `benchmarks/Outbox.Micro/micro.py` (P07 entry informational; `INFORMATIONAL_ARMS` with the P01 and P04 `SharedPoolGeneric` arms) |
   | Modify | `benchmarks/Outbox.Micro/test_micro.py` (the `INFORMATIONAL_ARMS` rows read "informational: the owner's decision stands") |
   | Create (owner, on the docs branch, not this branch) | `docs/performance/protopromise-stage1-gates-<date>.md` (section 3, "Gates") |

   This table is the implementation's allowlist. The review documents on the branch,
   `docs/performance/protopromise-stage1-implementation-review-2026-12-07.md` and
   `docs/performance/protopromise-stage1-implementation-review-brief-2026-12-07.md`, are outside it and are not part of
   what gets merged.

   The agent builds the solution with no new warnings. It does not run tests or benchmarks. Implementation began on
   this branch in parallel with review round 2; the files already there are the starting point, brought to this page.
2. The owner creates `perf/protopromise-stage1-baseline` and its sibling worktree (section 3, "Builds compared"),
   writes the gates file (the 50 B threshold, the p99 budget, the rate step, the floor, both SHAs and the NATS batch
   scope, with any change to the defaults in section 3), then runs the following cheapest first, with an early stop:
   1. The unit and transport tests, and `dotnet pack Princz.Outbox` with a listing of the `.nupkg` to check that
      `THIRD-PARTY-NOTICES.md` is in it.
   2. Start the services: `docker compose -f benchmarks/compose.yml up -d --wait pg rabbit kafka nats`.
   3. On WSL2, the totals pairs per transport. A transport that fails rule 1 stops there.
   4. On WSL2, the time pairs for the remaining transports.
3. On demand only, outside the Stage 1 verdicts: the runs in section 6.
4. Record the verdict per transport here and in the internal-copy plan; if no transport is adopted, follow section 3,
   "Fall back". Then the cleanup in the internal-copy plan's section 7.

## 6. Not in Stage 1

- The Dekaf waiter; when it is measured after Stage 1 is stated in section 3, "Fall back".
- A non-generic `ValueTask` builder and any other call site.
- P03 changes, the cross-thread read micro case, and the `CounterRunner --flowing` filter (Stage 2).
- Thread-identity sampling of rent and read, unless the cause split changes a decision.

On demand, as inputs to later work; none of these decides Stage 1:

- **Box profile**, when a transport fails rule 1, to find where the bytes went: Step 0's profile, the guide's
  [profile command](protopromise-benchmarks-guide.md#capture-and-read-the-allocation-profiles) limited to the transport
  in question, on both builds. Count the BCL box type, `SharedPoolBox` types, `QueueUserWorkItemCallbackDefaultContext`
  and `AwaitTaskContinuation`. A missing sample is a non-detection with Step 0's limit (about 1.6 B/message), not a
  measured zero.
- **Wide concurrency**, when a transport fails rule 2, or before any change to the pool's cap or lock. One
  `Outbox.EndToEnd` run per transport with the section 3 time command, changed to `--concurrent-batches 16
  --publish-parallelism 64 --offered-rate 0` and without `--p99-budget-ms` (the harness rejects a budget on an unpaced
  run). It is closed-loop, so the window can fill. Read the miss and drop rates and `contended` from
  `report.boxPools.delta`. A lifetime `peakOutstanding` above 256 in the transport's `report.boxPools.afterFinal`
  record shows the overflow was exercised. There is no threshold.
- **Micro benchmarks**, when the Stage 2 decision is taken (section 3).

## 7. What the reviews changed

First review ([review page](protopromise-stage1-plan-review-2026-12-07.md)):

| Review finding | Change |
| --- | --- |
| 1. Await and context behavior unspecified; the thread-pool hop changes scheduling | Section 2, "Await and context behavior": public `Start`, awaiter registration, BCL resumption rules; no hop |
| 2. Box ownership and return undefined | Section 2, "Box ownership and return" |
| 3. Cause overstated | Section 1: bursts and locality as contributors, thread sampling deferred |
| 4. Sizing and micro topology | Section 2, "Pool"; wide-concurrency run in section 3 |
| 5. Adoption needs total allocation and time at the operating point | Section 3: `-raw` totals, 3,000 messages/s pairs, per-transport verdicts |
| 6. Dekaf fallback semantics | Kept in that review; section 1 points to it |
| 7. Notices | Section 2, "Notices" |

Goldfish round 1 ([report](protopromise-stage1-plan-goldfish-round1-2026-12-07.md)):

| Finding | Change |
| --- | --- |
| Public-API registration allocates per scheduled resume | Section 2, "What public APIs cost"; `P07_ResumeCost`; adopt rule needs a net drop |
| Registration exceptions are rethrown on the thread pool, not propagated | Section 2, builder members |
| Stale and premature reads still recycle in the BCL pattern; completion window | Section 2, consumer contract and the pre-read check |
| Type structure, sync-fault box, `Task` before a yield, `SetStateMachine`, compiler shape | Section 2, "Types" and "Builder members" |
| Diagnostics unreachable from the harness; switch timing; per-type keys; contention | Section 2, "Diagnostics": always-on counters, registry, `Outbox.EndToEnd` report |
| File boundary, packing, test names, micro arms | Section 5 table; section 3 test and micro lists |
| No minimum saving, no miss tolerance, inconclusive time | Section 3, adopt rule |
| No pool alternative, no risks | Section 2, "Why not `Microsoft.Extensions.ObjectPool`"; section 4 |
| Revision mismatch | Section 1 and 2: v10.0.15, identical to v10.0.0 for these files |
| Micro work had no consumer | Section 3: diagnostic only, trimmed to P01, P04 and P07 |

Goldfish round 2 ([report](protopromise-stage1-plan-goldfish-round2-2026-12-07.md)):

| Finding | Change |
| --- | --- |
| The harness records no GC counts for adopt rule 3 | Section 2, "Diagnostics": a `gc` section at the same snapshot points |
| The totals cell and the pair aggregation are undefined | Section 3: the deciding cell, the full command, "Noise and verdicts" |
| Baseline is undefined; the harness differs from `main` | Section 3, "Builds compared" |
| Differential tests cannot assert pool counters for the BCL twin | Section 3: differential and shared-pool-only lists |
| Tests cannot find their pool | Section 2, "Diagnostics": key lookup, a missing record counts as zero |
| P07 needs `DeliverySource` changes and a `Task` body | Section 3 and the section 5 table |
| Harness files given as a directory | Section 5 table: `Program.cs`, `BenchmarkReport.cs` |
| Implementation already under way | Section 5, step 1 |
| Nits: consumers wording, `MoveNext` in place, headers, pack `Update`, scope provider, pragmas, parent override, wide run | Sections 1, 2, 3, 4 |

Goldfish round 3 ([report](protopromise-stage1-plan-goldfish-round3-2026-12-08.md)):

| Finding | Change |
| --- | --- |
| 1. The time command has no `--p99-budget-ms`, so `sustainableScreen` is always null | Section 3, time command: `--p99-budget-ms 100`, changeable in the gates file; a null screen marks a misconfigured run |
| 2. No `--broker`, `--output` or launch form; codec mismatch; rule 2 passes with no record | Section 3: the full `dotnet run` command per transport, `--codec json`; rule 2 needs the record and `rented` ≥ the message count |
| 3. The totals run is not a full command; samples are not aggregated | Section 3, "Totals": the full command, one row per invocation, a run's value as the median over its samples |
| 4. Asymmetric verdicts; rule 1 and the noise do not combine | Section 3, "Noise and verdicts": symmetric rules, noise from the A/A pair and the baseline range; rule 1 as one inequality |
| 5. Throughput passes by construction at a paced rate; the step-down hides a screen regression | Section 3, "The rate": baseline-only choice, a screen failure against a passing baseline is a regression; throughput a sanity check |
| 6. `delta` fields, lifetime peaks and JSON paths unstated | Section 2, "Diagnostics": differenced fields, lifetime peaks, negative `retained`, `report.boxPools…` paths, record lookup |
| 7. The wide run has no place in the rules and stays paced | Section 3, "Wide concurrency": diagnostic, closed-loop, lifetime `peakOutstanding` above 256; rule-2-only failure falls back |
| 8. `micro.py` missing from the file table; diagnostic arms judged | Section 5 table; section 3, `INFORMATIONAL_ARMS` |
| 9. Costly runs that feed no rule run first | Section 5: tests, totals, time pairs with early stop; profile and micro on demand; control-broker profiles dropped |
| 10. A short window may not exercise the gen2 risk | Section 3, "The gen2 limit"; section 4 risk row |
| Nits: line numbers, Types table, `BoxPool.cs` header and size, `_obj` reflection, shared generic-arm field, README path, micro and profile commands, what 50 B/message buys, P07 wording | Sections 1, 2, 3 |

Goldfish round 4 ([report](protopromise-stage1-plan-goldfish-round4-2026-12-08.md)):

| Finding | Change |
| --- | --- |
| 1. One screen failure in five blocks adoption | Section 3, "The screen": at least 2 of 5 candidate runs failing where their baselines pass |
| 2. The step-down has no procedure | Section 3, "The rate": per transport, A/A runs count, discard and restart 500 lower, floor 1,500, inconclusive below it |
| 3. "Improves" and the margins feed no rule | Section 3, "Noise and verdicts": rule 1 the only improvement test, rules 2 and 3 regression-only, no margins; the gates file contents |
| 4. Dekaf waiter conditions disagree | Section 3, "Fall back": one statement; sections 1 and 6 point to it |
| 5. Nothing adopted would ship unused code | Section 3, "Fall back": do not merge, record the verdicts on `main` |
| 6. Runs without a report; the run timeout overrides the drain timeout | Section 3: "Runs without a report" (now "Incomplete runs"); `--run-timeout-seconds 1800` in the time command |
| 7. `test_micro.py` missing from the file table | Section 5 table |
| 8. The guide's Stage 1 section contradicts the plan | Section 3 replaces it; the guide section now points here |
| Nits: gen2 indicator, wide run mandatory, baseline unnamed, NATS batch pair undefined | Section 3, "The gen2 limit" (`report.gc.gen1`), "Wide concurrency" on demand, "Builds compared", NATS bullet; sections 4 and 5 |

Goldfish round 5 ([report](protopromise-stage1-plan-goldfish-round5-2026-12-08.md)):

| Finding | Change |
| --- | --- |
| 1. Rule 2 compares `rented` with `--messages`; a paced run that drops before commit fails it | Section 3, rule 2: `rented` ≥ `report.admittedMessages`; drops are judged by the screen alone |
| 2. A crashed candidate run counts as a rule 2 failure, though all three transports share the builder | Section 3, "Incomplete runs": its own outcome, stops adoption for all three until the cause is found; rule 3 only over five complete pairs; "Fall back" |
| 3. Reruns have no cap; totals runs have no completeness or failure rule | Section 3, "Totals" and "Incomplete runs": complete means exit 0 and five deciding-cell rows; three attempts per step, then inconclusive; an incomplete candidate totals run fails rule 1; "The rate" and "Fall back" |
| 4. NATS batch scope is not fixed before the runs | Section 3, "Gates" and the NATS bullet: "NATS batch publishing in scope: yes/no" in the gates file; section 5, step 2 |
| 5. The gates file has no branch and no table row; committing it moves the candidate head | Section 3, "Gates": `docs/performance/protopromise-stage1-gates-<date>.md` on the docs branch, `OUTBOX_BENCHMARK_SOURCE_COMMIT` per run; section 5 table |
| Nits: mixed-result revert, profile and wide run feed no verdict, micro section too long, no service start, gen1 "any or all", review documents on the branch | Section 3, "Fall back" (revert commit), "The gen2 limit" (at least one candidate run at the chosen rate), micro paragraph cut to four lines; section 5, step 2.2 (`docker compose`) and the allowlist note; section 6, on-demand runs; section 4 |
