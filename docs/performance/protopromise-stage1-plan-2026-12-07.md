# Stage 1 plan: a shared-pool `ValueTask<T>` builder for three publishers (2026-12-07)

This page turns section 4 of the [internal-copy plan](protopromise-vendoring-plan-2026-12-06.md#4-stage-1-a-bounded-pooled-valuetask-builder)
into work for the three methods that [Step 0](protopromise-step0-results-2026-12-07.md) found allocating a state-machine
box about once per message. It was revised after [its first review](protopromise-stage1-plan-review-2026-12-07.md) and
again after a [Goldfish review round](protopromise-stage1-plan-goldfish-round1-2026-12-07.md); section 7 maps each
finding to its change.

| Publisher | File | Method | Box B/message |
| --- | --- | --- | --- |
| RabbitMQ AMQP 1.0 | `Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/RabbitMqAmqp10OutboxPublisher.cs:356` | `PublishCoreAsync` | 399.7 |
| Dekaf | `Princz.Outbox.Transport.KafkaDekaf/Outbox/BackgroundService/KafkaDekafOutboxPublisher.cs:232` | `PublishAsync` | 335.2 |
| NATS JetStream | `Princz.Outbox.Transport.Nats/Outbox/BackgroundService/NatsOutboxPublisher.cs:190` | `SendAsync` | 154.8 |

All three return `ValueTask<OutboxPublishResult>` and use `PoolingAsyncValueTaskMethodBuilder<>`.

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
each, and reads each result once in `Reap`, from or after that callback. Two effects can each exhaust a
one-slot-per-thread, one-slot-per-core cache:

- **Bursts.** Up to 16 boxes are outstanding at once. Even if every result came back on the renting thread, two slots
  cannot hold 16 boxes, so the next burst allocates most of its boxes.
- **Locality.** The client's completion thread, the publisher's resumption thread, and the thread that reads the result
  in `Reap` can all differ from the renting thread. A box returned elsewhere is not found by the next rent.

Step 0 sampled allocations by type and did not record thread identities, so it does not say which effect dominates.
Both are covered by a pool that all threads share and that holds more than one window's worth of boxes. That is the idea
Stage 1 takes from ProtoPromise (`PoolInternal.cs`).

**Dekaf.** Its `ProduceAsync` result is already pooled by Dekaf (thomhurst/Dekaf c03199d, `KafkaProducer.RentCompletion`)
and, with `acks=all`, completes on the broker's response with continuations run asynchronously. The box is the
library's. If Dekaf alone fails the gates, a hand-written waiter with no state machine is the fallback; its requirements
are in [the earlier review's finding 6](protopromise-stage1-plan-review-2026-12-07.md) and are not Stage 1 work.

## 2. The builder

**Scope:** `ValueTask<TResult>` only. A non-generic `ValueTask` builder waits for a measured call site that needs it.

**Source to adapt:** the local copies in `C:\Users\tamas\source\repos\Outbox-wt\stage1-context\` (fetched from v10.0.0,
identical to v10.0.15 for the files above). File headers name `dotnet/runtime v10.0.15 (a3788b7)` and the upstream path.

### Types

All in namespace `Princz.Outbox.Threading`, assembly `Princz.Outbox`:

| Type | File | Shape |
| --- | --- | --- |
| `SharedPoolValueTaskMethodBuilder<TResult>` | `Princz.Outbox/Threading/SharedPoolValueTaskMethodBuilder.cs` | mutable `struct`; fields `SharedPoolBox<TResult>? _box`, `TResult _result`, `bool _syncDone` |
| `SharedPoolBox<TResult>` | `Princz.Outbox/Threading/SharedPoolBox.cs` | `abstract class : IValueTaskSource<TResult>`; field `ManualResetValueTaskSourceCore<TResult> Core`; `Version`, `SetResult`, `SetException`, `GetStatus`, `OnCompleted` forward to `Core` |
| `SharedPoolBox<TResult, TStateMachine>` | same file | `sealed`; fields `TStateMachine? StateMachine`, `ExecutionContext? Context`, `readonly Action _moveNext`; static `BoxPool<…>` instance |
| `SyncFaultBox<TResult>` | same file | `sealed : SharedPoolBox<TResult>`; never pooled, never counted; its `GetResult` does not recycle |
| `BoxPool<TBox>` | `Princz.Outbox/Threading/BoxPool.cs` | `sealed class`, one static instance per box type |
| `BoxPoolDiagnostics` | same file | non-generic `static class`; registry of every pool and `Snapshot()` |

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
- **Resumption.** The action reads `Context`; if null it calls `StateMachine.MoveNext()` directly, so the method resumes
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
  continuation is outside the contract: `Reset` would clear fields the completer still reads. The dispatcher's `Reap`
  already keeps to this (`OutboxDispatcher.cs:598-602`). Two concurrent reads with the same token are also outside it.
- **`GetResult(token)`**, unlike the BCL, which recycles even on a bad read:

  ```csharp
  if (Core.GetStatus(token) == ValueTaskSourceStatus.Pending) throw new InvalidOperationException(); // also validates the token
  try { return Core.GetResult(token); }
  finally { StateMachine = default; Context = null; Core.Reset(); Pool.Return(this); }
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
  pool-wide hidden fast slot. The pool here is about 60 lines.
- **Sizing.** The default deployment has one window of 16 publishes; the harness operating point below has 4 batches of
  16, so 64. The stress setting is 16 batches of 64, so 1,024 outstanding, which can overflow 256 and miss on the next
  wave. Neither the library (`PublishParallelism` has no upper bound) nor the harness (256 per batch) caps it. The
  counters measure this; the cap or the lock change only on measurement.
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
`…RabbitMqAmqp10OutboxPublisher+<PublishCoreAsync>d__37`), plus totals. Each pool registers itself once, in its static
constructor. Tests read their own method's pool: each test uses its own async method, so pools do not leak between
tests.

`Princz.Outbox/Global.cs` gains `InternalsVisibleTo("Outbox.EndToEnd")`. The harness writes a `boxPools` section to its
report: the snapshot after warm-up drain and after the final drain, and their difference.

### Call sites

The three methods change their attribute from `PoolingAsyncValueTaskMethodBuilder<>` to
`SharedPoolValueTaskMethodBuilder<>`, plus a `using Princz.Outbox.Threading;`. Nothing else in them changes.

### Notices

`Princz.Outbox/THIRD-PARTY-NOTICES.md`, packed into the `.nupkg` by
`<None Include="THIRD-PARTY-NOTICES.md" Pack="true" PackagePath="\" />` in `Princz.Outbox/Princz.Outbox.csproj`:

- The .NET Foundation copyright and full MIT grant, with the upstream revision and paths of the adapted files
  (`PoolingAsyncValueTaskMethodBuilderT.cs`, and `ManualResetValueTaskSourceCore.cs` only as used through its public
  API, not copied).
- A credit to ProtoPromise for the shared-pool design. The pool is written for the library, not copied; if any
  ProtoPromise code is copied or adapted, its copyright, MIT grant and revision (a9ecd30) are added as well.

## 3. Gates

The owner writes the margins and thresholds into `benchmarks/Outbox.EndToEnd/stage1-gates.md` before any measured run.
The values below are defaults the owner may change then, not after. Verdicts are per transport.

**Correctness tests** in `Princz.Outbox.Test/TestCases/SharedPoolBuilderTests.cs`, deterministic and differential: each
case has a twin method with each builder attribute and asserts the same observations from both. Helpers in
`Princz.Outbox.Test/TestUtils/ControlledValueTaskSource.cs`: an `IValueTaskSource<int>` over
`ManualResetValueTaskSourceCore<int>` whose `RunContinuationsAsynchronously` is set per test and which the test completes
on a thread it chooses; a recording `SynchronizationContext`; and a `TaskScheduler` that runs on one named thread.

- Ambient state (`Activity.Current`, an `AsyncLocal<int>`, a logger scope) set before the first await and changed
  between two suspensions is seen after each resumption, with and without `ConfigureAwait(false)`.
- Suppressed flow (`ExecutionContext.SuppressFlow`): completed inline on a thread with its own `AsyncLocal` value, the
  method resumes seeing the completing thread's value with both builders.
- Under the recording `SynchronizationContext` and under the one-thread `TaskScheduler`, a plain await posts or runs
  there and `ConfigureAwait(false)` does not, with both builders. Each case awaits inside the method and also consumes
  the returned `ValueTask` with `await`.
- Synchronous success rents no box (`Rented` unchanged). A synchronous exception and an `OperationCanceledException`
  with a default token surface from the returned `ValueTask` as faulted and canceled, with the same exception object,
  and take no box (`Rented` unchanged).
- Delayed consumption after success, fault and cancellation: the result, exception or cancellation token survives;
  `Returned` rises by one; the next operation rents the same box object (`Missed` unchanged).
- A read with the old token after the box is reused throws `InvalidOperationException` and leaves the new operation
  intact. A read before completion throws and does not change `Returned`.
- A read made inside the registered continuation recycles the box and the method completes normally.
- Concurrent operations on many threads with distinct `AsyncLocal` values stay isolated across box reuse.
- Burst: from a cold pool, 300 operations pending at once, then all completed and read. Expect `Rented` 300, `Missed`
  300, `Returned` 300, `Dropped` 44, `Retained` 256, `PeakOutstanding` 300. A second burst of 256 then gives `Missed` 0.

A registration exception is rethrown on the thread pool and ends the test host, so it is a code-review item, not a test.

**Transport tests:** the existing AMQP 1.0, Dekaf and NATS publisher tests pass unchanged.

**Micro benchmarks on WSL2.** Diagnostic: they explain the totals and feed the Stage 2 decision in the internal-copy
plan, but do not decide adoption.

- `P01_PublishStateMachine` and `P04_CrossThreadCompletion` in
  `Princz.Outbox.Benchmark/Benchmarks/Micro/ProtoPromiseBenchmarks.cs` gain two arms built like `Control`:
  `ControlGeneric`, over a new `ValueTask<int> PooledAtT(DeliverySource, int)` with `PoolingAsyncValueTaskMethodBuilder<>`,
  and `SharedPoolBox`, over `SharedAtT` with the same body and `SharedPoolValueTaskMethodBuilder<>`. `Control` and
  `ControlAgain` keep the non-generic `PooledAt`, so Step 0's calibration type is unchanged.
- A new `P07_ResumeCost` in the same file, `[Params(1, 16)] InFlight`, measures per-operation allocation of the
  `ControlGeneric` and `SharedPoolBox` bodies against three sources: the inline `DeliverySource`, a `DeliverySource` whose
  core runs continuations asynchronously, and a `TaskCompletionSource<OutboxPublishResult>` created with
  `RunContinuationsAsynchronously`. Expected: the shared-pool arm allocates about 32 B and 40 B per operation on the last
  two; the BCL arm allocates its box on misses.
- P03, the cross-thread read case and the `CounterRunner --flowing` filter wait for Stage 2.

**Allocation on the shipped path:**

- **Totals.** The publisher lane's matched rows `RabbitMQ.AMQP.Client-confirmed-raw` at p16, `Dekaf-confirmed-raw-p16`
  and `NATS.JetStream-confirmed-raw-p16`, baseline against candidate, with an A/A pair first and five pairs each. Read
  `AllocatedBytesPerOperation / BatchSize`. This catches cost that moves from boxes into work items, delegates or
  awaiters.
- **Boxes.** Step 0's profile for `rabbitmq-amqp10`, `kafka-dekaf` and `jetstream` on both builds. Count the BCL box
  type, `SharedPoolBox` types, `QueueUserWorkItemCallbackDefaultContext` and `AwaitTaskContinuation`. A missing sample
  is a non-detection with Step 0's limit (about 1.6 B/message), not a measured zero. The candidate's `boxPools` report
  gives the exact miss and drop counts. `rabbitmq` and `kafka` run as unchanged instrumentation controls.
- **Wide concurrency.** One allocation run per transport at `--concurrent-batches 16 --publish-parallelism 64`,
  recording `PeakOutstanding`, miss and drop rates, and `Contended`.

**Time on the shipped path:**

- Baseline/candidate `Outbox.EndToEnd` pairs at the README's 3,000 messages/s operating point (`--consumers 8
  --inbox-batch 16 --concurrent-batches 4 --producer-batch 10 --offered-rate 3000`), with `--publish-parallelism 16
  --batch-publish 0`, clean Release builds. A/A first.
- Read reconciled `firstBusinessHandlerMessagesPerSecond`, `producerCommitToFirstHandlerMs.p99`, and the gen0 and gen2
  collection counts. 256 retained boxes per method live in gen2 and are written on every rent, so a card-marking cost
  could show up in p99 or gen0 pause time and not in throughput.
- If the setup cannot sustain 3,000 messages/s, run at the highest rate it sustains and record that rate.
- Expect no measurable throughput gain: 335 B/message at 3,000 messages/s is about 1 MB/s. The gate is no regression.
- NATS batch mode also calls `SendAsync`; include a `--batch-publish 1` NATS pair if batch publishing is in deployment
  scope. Dekaf's batch path uses `TryFire` and is not changed.

**Adopt** a transport when all hold:

1. Its total allocation drops by at least 50 B/message beyond the A/A noise.
2. After warm-up at the operating point, `Missed` is at most 1% of `Rented` and `Dropped` is 0.
3. Throughput, p99 and gen0 count do not regress beyond the A/A noise, at 3,000 messages/s or at the highest rate the
   setup sustains.

**Fall back** per transport: a transport that fails keeps the BCL builder; for Dekaf, the waiter is then measured as a
separate candidate.

## 4. Risks

| Risk | Mitigation |
| --- | --- |
| The adapted code drifts from later runtime fixes | Headers pin v10.0.15; re-diff the three upstream files at each .NET major upgrade |
| A consumer outside the contract (read in the completion window, double read) corrupts a shared, process-wide pool | Only the dispatcher's `Reap` consumes these methods; the contract is in the box's doc comment; the pre-read status check stops stale and premature reads |
| A registration exception ends the process | Same as the BCL; code review |
| About 32–40 B per scheduled resume remains | Measured by `P07_ResumeCost` and the totals; the adopt rule needs a net drop |
| Up to 256 idle boxes per method stay in gen2 | Bounded: three methods; gen counts are read in the time pairs |
| Lock contention at wide concurrency | `Contended` counter; upgrade path in "Pool" |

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
   | Modify | `benchmarks/Outbox.EndToEnd/` report and warm-up hook (`boxPools` section) |

   The agent builds the solution with no new warnings. It does not run tests or benchmarks.
2. The owner runs the unit and transport tests, and `dotnet pack Princz.Outbox` with a listing of the `.nupkg` to check
   that `THIRD-PARTY-NOTICES.md` is in it.
3. The owner writes `stage1-gates.md`, then runs the micro benchmarks, the allocation runs, and the time pairs on WSL2,
   with `--drain-timeout-seconds` on every end-to-end run.
4. Record the verdict per transport here and in the internal-copy plan; then the cleanup in its section 7.

## 6. Not in Stage 1

- The Dekaf waiter, unless Dekaf alone fails the gates.
- A non-generic `ValueTask` builder and any other call site.
- P03 changes, the cross-thread read micro case, and the `CounterRunner --flowing` filter (Stage 2).
- Thread-identity sampling of rent and read, unless the cause split changes a decision.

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
