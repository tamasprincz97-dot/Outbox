# Stage 1 plan: a shared-pool `ValueTask<T>` builder for three publishers (2026-12-07)

This page turns section 4 of the [internal-copy plan](protopromise-vendoring-plan-2026-12-06.md#4-stage-1-a-bounded-pooled-valuetask-builder)
into work for the three methods that [Step 0](protopromise-step0-results-2026-12-07.md) found allocating a state-machine
box about once per message:

| Publisher | Method | Box B/message |
| --- | --- | --- |
| RabbitMQ AMQP 1.0 | `RabbitMqAmqp10OutboxPublisher.PublishCoreAsync` | 399.7 |
| Dekaf | `KafkaDekafOutboxPublisher.PublishAsync` | 335.2 |
| NATS JetStream | `NatsOutboxPublisher.SendAsync` | 154.8 |

All three return `ValueTask<OutboxPublishResult>` and use `PoolingAsyncValueTaskMethodBuilder<>`.

## 1. Why the BCL pool misses

Checked against the .NET 10 source (`PoolingAsyncValueTaskMethodBuilderT.cs`, release/10.0):

- A box is rented only when the method first yields. It comes from the renting thread's thread-static slot, then the
  current core's slot, else it is allocated.
- It is returned in its `GetResult` to the returning thread's thread-static slot, else that core's slot, else dropped.
- The three methods always yield: each waits for the broker's answer.
- The dispatcher rents up to 16 boxes on its own thread. They are returned on thread-pool workers, where the client's
  completion resumed the caller, often several at once when one broker response settles a batch. Each worker and core
  keeps one box; the rest are dropped, and the dispatcher's thread seldom finds its own slots filled.

The cache is one slot per thread and per core, and rent and return run on different threads. A pool shared by all
threads, per state-machine type, covers this pattern. That is the one idea Stage 1 takes from ProtoPromise
(`PoolInternal.cs`).

### Dekaf in detail

Read from Dekaf's source at the commit named in the 1.29.0 package (thomhurst/Dekaf c03199d):

- `ProduceAsync` (used by `PublishAsync`) returns a `ValueTask<RecordMetadata>` backed by Dekaf's own pooled
  `PooledValueTaskSource<RecordMetadata>` (`KafkaProducer.RentCompletion`). It goes back to Dekaf's pool in its own
  `GetResult`, and allocates nothing per call on the steady path. A cancelable token adds one cancellation registration.
- With `acks=all` it completes only on the broker's produce response (`BrokerSender` calls `batch.CompleteSend`), never on
  append. It completes synchronously only on failure.
- It runs continuations asynchronously, so `PublishAsync` resumes on a thread-pool worker, not on Dekaf's sender thread.
- Paths that allocate inside Dekaf: a metadata miss, a listened-to `Dekaf` activity source, metrics, interceptors and a
  retry policy switch to async-method slow paths. The default publisher configuration uses none of them.

So the box is the library's, not Dekaf's: Dekaf's own completion is already pooled, and the library's `async` wrapper
yields once per message and loses its box to the cross-thread return.

### The alternative for Dekaf: no state machine at all

Confluent Kafka and classic RabbitMQ allocate no box because their `PublishAsync` is not `async`: it returns a pooled
waiter's `ValueTask` directly. Dekaf could do the same. Rent a `KafkaDekafDeliveryWaiter`, call `ProduceAsync`, and hook
the waiter onto it with `pending.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(waiter.OnProduced)`, a callback
cached per waiter. The existing `async` code stays for start, isolation and refusals. The callback must call
`pending.GetResult()` exactly once, classify, return the headers only after a delivered record, run `Left(...)` before the
result is visible, then set it.

That gives the waiter a third mode with its own share counting. A missed `GetResult` leaks Dekaf's pooled source, and an
ordering slip in `Left` or the header return shows up as in-flight or topic-failure races. The builder swap changes one
attribute and none of this logic, so **Stage 1 uses the builder for Dekaf too**. The waiter stays the fallback if the
builder fails its gates for Dekaf only. `FireAsync` is not used for single publishes: it needs an explicit flush and
loses the early seal Dekaf gives an awaited append.

## 2. The builder

**Scope:** `ValueTask<TResult>` only. All three methods return a result; a non-generic `ValueTask` builder waits for a
measured call site that needs it.

**Files** (internal, namespace `Princz.Outbox`):

- `Princz.Outbox/Threading/SharedPoolValueTaskMethodBuilder.cs`: the builder struct, adapted from
  `PoolingAsyncValueTaskMethodBuilder<TResult>` (release/10.0, exact commit in the file header).
- `Princz.Outbox/Threading/SharedPoolStateMachineBox.cs`: the box, an `IValueTaskSource<TResult>` and
  `IThreadPoolWorkItem` over `ManualResetValueTaskSourceCore<TResult>`, adapted from the BCL's `StateMachineBox`.
- `Princz.Outbox/Threading/BoxPool.cs`: the pool, one static instance per box type.
- `Princz.Outbox/THIRD-PARTY-NOTICES.md`, packed into the `.nupkg`: the .NET Foundation MIT notice, and the ProtoPromise
  MIT notice for the shared-pool design.

**Public APIs only.** The BCL box uses runtime internals for execution-context restore and thread-pool dispatch. The
copy uses `ExecutionContext.Capture()` (null when flow is suppressed, as in the BCL), `ExecutionContext.Run` with a static
cached callback and the box as state, and `ThreadPool.UnsafeQueueUserWorkItem(IThreadPoolWorkItem, preferLocal: false)`.
Neither allocates per call. Where the BCL restores the default context with an internal method, the copy runs the
continuation with no captured context when the captured one is null.

**Pool:**

- A fixed array of 256 slots under a `System.Threading.Lock`; one push or one pop per lock hold. The array length is the
  idle-retention limit, so the cap needs no counter, and a box returned to a full pool is dropped.
- `GetResult` resets the core, clears the state machine, the captured context and the continuation, then returns the box.
  Clearing happens before the lock is taken.
- Debug-build counters, `Rented`, `Missed`, `Dropped` and the retained depth, read by tests and benchmarks through an
  internal static accessor.
- ponytail: one lock per box type. Under 16 to 64 in flight it is taken twice per message; replace it with a
  per-core-striped array if a profile shows contention.

**Call sites:** the three methods in the table above change their attribute from
`PoolingAsyncValueTaskMethodBuilder<>` to `SharedPoolValueTaskMethodBuilder<>`. Nothing else in them changes. `Global.cs`
already exposes `Princz.Outbox` internals to the transport packages.

## 3. Gates

Section 5 of the internal-copy plan stands, narrowed to these three methods:

- **Correctness tests** in `Princz.Outbox.Test`: execution-context flow with and without `ConfigureAwait(false)`,
  suppressed flow, isolation of concurrent operations across box reuse, synchronous completion, fault, cancellation, a
  result consumed later, and a burst above 256 leaving at most 256 retained boxes. Add a test that a box is not reused
  before its `GetResult`.
- **Transport tests:** the existing AMQP 1.0, Dekaf and NATS publisher tests pass unchanged.
- **Micro gates on WSL2:** the `PooledBox` arm in P01, P03 and P04 uses the new builder, with `Control` and
  `ControlAgain`, as in section 5.
- **Allocation on the shipped path:** rerun Step 0's command for `rabbitmq-amqp10`, `kafka-dekaf` and `jetstream` on the
  candidate build. Pass when the three methods' box ticks in the window fall to the detection limit (about 1.6 B/message)
  and the pool's `Missed` counter stays flat after warm-up. `rabbitmq` and `kafka` run unchanged as controls.
- **Time on the shipped path:** the baseline/candidate `Outbox.EndToEnd` pairs, A/A first, with the margins set in the run
  script beforehand. Expect no measurable time gain: 335 B/message at 3,000 messages/s is about 1 MB/s of
  short-lived allocation. The gate is no throughput or p99 regression.

**Adopt** when allocation drops for all three and time does not regress. **Fall back** per transport: a transport that
fails keeps the BCL builder; for Dekaf, try the waiter of section 1.

## 4. Order of work

1. An implementation agent writes the builder, box, pool, notices and correctness tests, and swaps the three
   attributes, on a branch from `main`. Tests and benchmark runs are left to the owner.
2. The owner runs the unit and transport tests.
3. The owner runs the Step 0 allocation rerun on WSL2 with the guide's command, including `--drain-timeout-seconds`.
4. The owner runs the micro gates and the shipped-path pairs.
5. Record the verdict here and in the internal-copy plan; then the cleanup in its section 7.
