# Stage 1 plan: a shared-pool `ValueTask<T>` builder for three publishers (2026-12-07)

This page turns section 4 of the [internal-copy plan](protopromise-vendoring-plan-2026-12-06.md#4-stage-1-a-bounded-pooled-valuetask-builder)
into work for the three methods that [Step 0](protopromise-step0-results-2026-12-07.md) found allocating a state-machine
box about once per message. It was revised after [its review](protopromise-stage1-plan-review-2026-12-07.md); section 6
maps each finding to its change.

| Publisher | Method | Box B/message |
| --- | --- | --- |
| RabbitMQ AMQP 1.0 | `RabbitMqAmqp10OutboxPublisher.PublishCoreAsync` | 399.7 |
| Dekaf | `KafkaDekafOutboxPublisher.PublishAsync` | 335.2 |
| NATS JetStream | `NatsOutboxPublisher.SendAsync` | 154.8 |

All three return `ValueTask<OutboxPublishResult>` and use `PoolingAsyncValueTaskMethodBuilder<>`.

## 1. Why the BCL pool misses

Checked against the .NET 10 source (`PoolingAsyncValueTaskMethodBuilderT.cs`, v10.0.15):

- A box is rented only when the method first yields. It comes from the renting thread's thread-static slot, then the
  current core's slot, else it is allocated. There is no setting for the cache size.
- It is returned when its result is read (`GetResult`), to the reading thread's thread-static slot, else that core's
  slot, else it is dropped.
- On the common successful path all three methods yield: each waits for the broker's answer. Cancellation or an
  already completed result can end a call without yielding.

The dispatcher's window (`OutboxDispatcher.PublishInWindowAsync`) starts up to 16 publishes, registers a callback on
each, and reads each result once in `Reap`. Two effects can each exhaust a one-slot-per-thread, one-slot-per-core cache:

- **Bursts.** Up to 16 boxes are outstanding at once. Even if every result came back on the renting thread, two slots
  cannot hold 16 boxes, so the next burst allocates most of its boxes.
- **Locality.** The client's completion thread, the publisher's resumption thread, and the thread that reads the result
  in `Reap` can all differ from the renting thread. A box returned elsewhere is not found by the next rent.

Step 0 sampled allocations by type and did not record thread identities, so it does not say which effect dominates.
Both are covered by a pool that all threads share and that holds more than one window's worth of boxes. That is the idea
Stage 1 takes from ProtoPromise (`PoolInternal.cs`). If the split between the two matters to a later decision, sample
the rent and read thread IDs and the outstanding count around a few bursts.

### Dekaf in detail

Read from Dekaf's source at the commit named in the 1.29.0 package (thomhurst/Dekaf c03199d):

- `ProduceAsync` (used by `PublishAsync`) returns a `ValueTask<RecordMetadata>` backed by Dekaf's own pooled
  `PooledValueTaskSource<RecordMetadata>` (`KafkaProducer.RentCompletion`). It goes back to Dekaf's pool in its own
  `GetResult` and allocates nothing per call on the warm path. A cancelable token adds a cancellation registration; a
  source canceled by that registration is dropped, not pooled, because the producer may still hold it.
- With `acks=all` a successful send completes on the broker's produce response (`BrokerSender` calls `CompleteSend`),
  not on append. It runs continuations asynchronously, so `PublishAsync` resumes on a thread-pool worker.
- A metadata miss, a listened-to `Dekaf` activity source, metrics, interceptors and a retry policy switch Dekaf to
  async slow paths that allocate. The default publisher configuration uses none of them.

So the box is the library's: Dekaf's own completion is already pooled, and the library's `async` wrapper yields once per
successful message.

### The alternative for Dekaf: no state machine

Confluent Kafka and classic RabbitMQ allocate no box because their `PublishAsync` returns a pooled waiter's `ValueTask`
directly. Dekaf could do the same with a waiter hooked onto `ProduceAsync`'s result. Stage 1 keeps the builder for Dekaf
because it changes one attribute and none of the publisher's logic. The waiter is a separate candidate, tried only if
Dekaf alone fails the gates. Its own requirements:

- It consumes Dekaf's result exactly once, including when the result was already complete before registration and
  when completion races registration.
- It keeps today's classification: a synchronous `ObjectDisposedException` is `Disposed`, a canceled token is
  `Canceled` (`Unavailable`), any other error goes through `Classify`.
- It returns the headers only after a delivered record, and completes `Left(...)` before the result is visible.
- It keeps the current await's scheduling and execution-context behavior or states the difference.
- It has its own lifetime tests: late settlement after cancellation, registration versus completion, disposal and
  isolation, and exactly-once cleanup when completion processing throws.

`FireAsync` is not used for single publishes: it needs an explicit flush and loses the early seal Dekaf gives an awaited
append. The same rewrite for AMQP 1.0 or NATS would also have to keep AMQP's abandoned-send and isolation handling and
NATS's header lifetime, so it is not proposed for them.

## 2. The builder

**Scope:** `ValueTask<TResult>` only. A non-generic `ValueTask` builder waits for a measured call site that needs it.

**Files** (internal, namespace `Princz.Outbox`):

- `Princz.Outbox/Threading/SharedPoolValueTaskMethodBuilder.cs`: the builder struct, adapted from
  `PoolingAsyncValueTaskMethodBuilder<TResult>` (v10.0.15).
- `Princz.Outbox/Threading/SharedPoolStateMachineBox.cs`: the box, an `IValueTaskSource<TResult>` over
  `ManualResetValueTaskSourceCore<TResult>`, adapted from the BCL's `StateMachineBox`.
- `Princz.Outbox/Threading/BoxPool.cs`: the pool, one static instance per box type, written for the library.
- Each adapted file names its upstream path and revision in its header and keeps the .NET Foundation copyright.

### Await and context behavior

The BCL box reaches runtime internals for awaiter-specific registration and context restore. The copy uses public APIs
and keeps the BCL's observable behavior:

- **Start.** `Start(ref stateMachine)` delegates to the public BCL builder's `Start`, which saves and restores the
  execution and synchronization contexts around the first `MoveNext`.
- **Synchronous completion.** A method that returns without yielding rents no box and returns its result in the
  `ValueTask`. One that throws without yielding gives a faulted `ValueTask`, and an `OperationCanceledException` gives a
  canceled one even when the exception carries no canceled token. The BCL builder uses an unpooled box for both; the
  copy does the same. `ValueTask.FromCanceled` is not a substitute: it requires an already canceled token.
- **Suspension.** On the first yield the builder rents a box, assigns it to itself, then copies the state machine into
  it, in the BCL's order. At each suspension the box captures `ExecutionContext.Capture()` (null when flow is
  suppressed) and registers one `Action` cached on the box through the awaiter's own `UnsafeOnCompleted` (for
  `ICriticalNotifyCompletion`) or `OnCompleted`. The awaiter keeps its configuration: `ConfigureAwait(false)`, a
  captured `SynchronizationContext` or a non-default `TaskScheduler` behave as with the BCL builder. There is no
  thread-pool hop of the builder's own.
- **Resumption.** The cached action runs `MoveNext` through `ExecutionContext.Run` with a static callback when a context
  was captured, the default context included, and calls `MoveNext` directly when the capture was null, as the BCL box
  does.
- **The returned `ValueTask`.** `OnCompleted` on the box forwards its arguments and flags to the core unchanged. The core's
  `RunContinuationsAsynchronously` is false, as in the BCL builder.
- **Exceptions.** An exception from the method body, including cancellation, goes to the core as in the BCL. An exception
  thrown by an awaiter's registration propagates as the BCL's does; the box is not returned to the pool in that case.

Whether registration allocates depends on the awaiter: `Task`, `ValueTask` and `IValueTaskSource` awaiters take a
cached `Action` without allocating in the common case, but this is measured, not assumed (section 3).

### Box ownership and return

- One consumer per operation. `GetResult(token)` checks the token against the core's version and that the operation has
  completed; a stale token or a read before completion throws from the core and never reaches the recycle path.
- A valid read takes the result or lets the original exception or cancellation propagate, and recycles in a `finally`,
  so faulted and canceled boxes return too.
- Recycling order: clear the state machine and the captured context, reset the core (this clears consumer references and
  advances the version), then push the box to the pool. Every read of the box's fields happens before the push, because
  after the push another operation may rent it at once.
- The cached `Action` stays on the box; it targets only the box.

### Pool

- A fixed array of 256 slots per box type under a `System.Threading.Lock`; one push or one pop per lock hold. A pop
  clears its slot. A box returned to a full pool is dropped. The cap applies to idle boxes per generated method in the
  process.
- Sizing: the default deployment has one window of 16 publishes, and the harness operating point below has 4 batches of
  16, so 64. The planned stress setting is 16 batches of 64, so 1,024 outstanding, which can overflow 256 and miss on the
  next wave. It is not the maximum: the harness allows up to 256 publishes per batch. The pool counters measure this (section 3); the cap or the lock changes only on measurement. Per-core
  stripes without sharing would bring back the locality problem.
- ponytail: one lock per box type, taken twice per message. Replace it if a profile shows contention.

### Diagnostics

`Rented`, `Missed`, `Dropped`, the peak retained depth and the peak outstanding count (rented and not yet returned),
counted only when the `Princz.Outbox.BoxPoolDiagnostics`
`AppContext` switch is on. It is read once into a `static readonly` field, so a Release build with the switch off pays
nothing. Tests and the allocation runs read the counters through an internal static accessor; timing runs keep the
switch off.

### Call sites

The three methods change their attribute from `PoolingAsyncValueTaskMethodBuilder<>` to
`SharedPoolValueTaskMethodBuilder<>`. Nothing else in them changes. `Global.cs` already exposes `Princz.Outbox` internals
to the three transport packages.

### Notices

`Princz.Outbox/THIRD-PARTY-NOTICES.md`, packed into the `.nupkg` and checked in the packed package:

- The .NET runtime copyright and full MIT grant, with the upstream revision and paths of the adapted files.
- A credit to ProtoPromise for the shared-pool design. The pool is written for the library, not copied; if any
  ProtoPromise code is copied or adapted, its copyright, MIT grant and revision (a9ecd30) are added as well.

## 3. Gates

Margins, thresholds and verdict rules are written into the run script before any measured run. Verdicts are per
transport.

**Correctness tests** in `Princz.Outbox.Test`, deterministic:

- Ambient state (`Activity.Current`, an `AsyncLocal`, a logger scope) changed before the first await and between two
  suspensions is seen after each resumption, with and without `ConfigureAwait(false)`.
- Suppressed flow: an inline completion on a thread with its own ambient state matches the BCL builder's behavior.
- Under a recording `SynchronizationContext` and a non-default `TaskScheduler`, a plain await and
  `ConfigureAwait(false)` resume where the BCL builder resumes. Each case awaits inside the method and also consumes the
  returned `ValueTask`.
- Synchronous success rents no box. A synchronous exception or cancellation surfaces from the returned `ValueTask` as
  with the BCL builder, and takes no box from the pool. Include an `OperationCanceledException` with a default token:
  the `ValueTask` reports canceled, as with the BCL builder.
- Delayed consumption and reentrant reuse after success, fault and cancellation: the exception or cancellation token
  survives, the box is reused by a new operation, and a stale or premature read throws without recycling a live box.
- Concurrent operations with distinct ambient values stay isolated across box reuse.
- A burst above 256 leaves at most 256 retained boxes, and the counters match.

**Transport tests:** the existing AMQP 1.0, Dekaf and NATS publisher tests pass unchanged.

**Micro benchmarks on WSL2** (paired BenchmarkDotNet rounds with `ControlAgain`):

- P01 and P04 get generic `ValueTask<T>` helpers so the `Control` and `PooledBox` arms differ only in the builder, with the
  same result and continuation setup. In P03 the inner channel builder stays fixed while the outer builder changes.
- P04 gains a case that rents on one thread and reads the result on another, for both arms; its current topology stays
  as a control.
- In-flight levels and the `CounterRunner --flowing` arm filter change as section 5 of the internal-copy plan says.
- Registration cost: allocation per operation of the `PooledBox` arm with `Task`, `ValueTask` and `IValueTaskSource`
  awaiters, from the raw measurements.

**Allocation on the shipped path:**

- **Totals.** The publisher lane's matched rows `RabbitMQ.AMQP.Client-confirmed-raw` at p16, `Dekaf-confirmed-raw-p16`
  and `NATS.JetStream-confirmed-raw-p16`, baseline against candidate, with an A/A pair first and five pairs each. Read
  `AllocatedBytesPerOperation / BatchSize`. This catches cost that moves from boxes into delegates, awaiters or queued
  work.
- **Boxes.** Step 0's profile for `rabbitmq-amqp10`, `kafka-dekaf` and `jetstream`, on both builds, with the
  diagnostics switch on in the candidate. Count both the BCL box type and the new box type. A missing sample is a
  non-detection with Step 0's limit (about 1.6 B/message), not a measured zero; the pool counters, snapshotted after
  warm-up and after drain, give the exact miss and drop counts. `rabbitmq` and `kafka` run as unchanged instrumentation
  controls.
- **Wide concurrency.** One allocation run per transport at `--concurrent-batches 16 --publish-parallelism 64`,
  recording the peak outstanding count, miss and drop rates, and lock contention.

**Time on the shipped path:**

- Baseline/candidate `Outbox.EndToEnd` pairs at the README's 3,000 messages/s operating point (`--consumers 8
  --inbox-batch 16 --concurrent-batches 4 --producer-batch 10 --offered-rate 3000`), with `--publish-parallelism 16
  --batch-publish 0`, clean Release builds and the diagnostics switch off. A/A first.
- Read reconciled `firstBusinessHandlerMessagesPerSecond` and `producerCommitToFirstHandlerMs.p99`. If the WSL2 setup
  cannot sustain 3,000 messages/s, record the time verdict at that operating point as inconclusive.
- Expect no measurable gain: 335 B/message at 3,000 messages/s is about 1 MB/s of short-lived allocation. The gate is no
  regression.
- NATS batch mode also calls `SendAsync`; include a `--batch-publish 1` NATS pair if batch publishing is in deployment
  scope. Dekaf's batch path uses `TryFire` and is not changed.

**Adopt** a transport when its total allocation drops beyond the A/A noise, its box misses fall to the predeclared
tolerance, and its time does not regress. **Fall back** per transport: a transport that fails keeps the BCL builder; for
Dekaf, the waiter of section 1 is then measured as a separate candidate.

## 4. Order of work

1. An implementation agent writes the builder, box, pool, diagnostics, notices and correctness tests, the micro
   benchmark changes, and the three attribute swaps, on a branch from `main`. Tests and benchmark runs are left to the
   owner.
2. The owner runs the unit and transport tests.
3. The owner runs the micro benchmarks, then the allocation runs, then the time pairs on WSL2, with the run script's
   margins set first and `--drain-timeout-seconds` on every end-to-end run.
4. Record the verdict per transport here and in the internal-copy plan; then the cleanup in its section 7.

## 5. Not in Stage 1

- The Dekaf waiter (section 1), unless Dekaf alone fails the gates.
- A non-generic `ValueTask` builder and any other call site.
- Thread-identity sampling of rent and read, unless the cause split changes a decision.

## 6. What the review changed

| Review finding | Change |
| --- | --- |
| 1. Await and context behavior unspecified; the thread-pool hop changes scheduling | Section 2, "Await and context behavior": public `Start`, awaiter registration, BCL resumption rules; no hop. Context and scheduler tests in section 3 |
| 2. Box ownership and return undefined | Section 2, "Box ownership and return"; delayed-consumption and reuse tests in section 3 |
| 3. Cause overstated | Section 1: bursts and locality as contributors, "always yields" qualified, thread sampling deferred |
| 4. Sizing and micro topology | Section 2, "Pool" sizing; generic P01/P04 helpers, cross-thread P04 case, wide-concurrency run in section 3 |
| 5. Adoption needs total allocation and time at the operating point | Section 3: `-raw` total pairs, both box types, Release diagnostics switch, 3,000 messages/s pairs, per-transport verdicts |
| 6. Dekaf fallback semantics | Section 1, the waiter's requirements and its own tests |
| 7. Notices | Section 2, "Notices": adapted files and design credit separated |
