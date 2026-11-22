# ProtoPromise evaluation (2026-11-22)

Whether [ProtoPromise](https://github.com/timcassell/ProtoPromise) 3.5.2 (`Proto.Promises`) should replace `Task` and
`ValueTask` inside the library, or on its public API through the interop of `Docs/Guides/async-interoperability.md`.

The repository is cloned at `C:\Users\tamas\source\repos\ProtoPromise` (commit `a9ecd306`, 2026-09-25). Every guide in
`Docs/Guides` and the 3.x change logs were read; the claims about internals below were checked in `Package/Core`.

**Verdict, not measured:** keep `Task` and `ValueTask` on the public API. Inside the library, ProtoPromise is a candidate
only for the per-message async methods that run 16 or more at once from one thread, and even there it brings a
process-wide switch the library would have to turn on in its host. The two benchmark classes below decide whether the
allocation saving is worth that; the smoke figures are a lead, not a finding.

## What ProtoPromise is

- `Promise` and `Promise<T>` are readonly structs over a pooled reference object, like `ValueTask` over an
  `IValueTaskSource`. `async Promise` methods use its own builder, which pools the state machine box.
- Pools are one unbounded stack per type behind a spin lock (`InternalShared/PoolInternal.cs`,
  `ValueLinkedStackSafe`). They never miss under concurrency and never shrink, unless the app calls
  `Promise.Manager.ClearObjectPool()`. The README's own table reports this as "Survived" memory.
- A promise must be awaited, returned or `Forget()`-ed exactly once. A promise that is dropped is not returned to its
  pool; the release build does not detect it.
- Its own `CancelationSource`/`CancelationToken` (pooled, with timers since 3.3), `AsyncLock`, `AsyncSemaphore`,
  `Channel<T>`, `AsyncEnumerable<T>`, structured-concurrency groups (`PromiseAllGroup`, `PromiseMergeGroup`, ...),
  `ParallelAsync`, `Progress`.
- Interop: `promise.AsValueTask()` (or the implicit cast), `valueTask.ToPromise()`, `promise.ToTask()`,
  `token.ToCancellationToken()` and `cancellationToken.ToCancelationToken()`. An `async Promise` can await any awaitable,
  so an Npgsql or RabbitMQ.Client `ValueTask` needs no conversion inside one.
- Targets netstandard2.0, netstandard2.1, net6.0, net8.0. On .NET 10 the net8.0 build loads.
- The NuGet package picks a Debug or a Release dll by the consumer's build configuration (`ProtoPromiseConfiguration`
  overrides it). The Debug dll records causality traces and is much slower, so a Debug test run exercises other code.

## Where the library could use it

The library already removed most async overhead it owns (experiments e15, the dispatcher's `PublishWindow`, the reused
`OutboxPhaseDeadline`). What e15 left that ProtoPromise could touch:

| e15 leftover | B per message | ProtoPromise counterpart |
|---|---:|---|
| Pooled state machines that missed their pool (three async methods per message) | 86 | `async Promise`: its pool does not miss |
| Cancellation registrations on the publish deadline | 18 | none: the clients take `CancellationToken` |
| Three deadline sources per batch (about 450 B per batch) | | `CancelationSource.New(TimeSpan, token)`; measured in P02 |

The dispatcher's own per-message method no longer runs on the window path (`PublishWindow` holds the publisher's
`ValueTask`); `PublishAtAsync` runs only for a single message, parallelism 1 and the alone retry. The per-message async
methods left are in the publishers (`RabbitMqOutboxPublisher`, Kafka, NATS, AMQP 1.0), where N14 and N15 already propose
removing a layer each.

Everything else is not a use case: the library's I/O is Npgsql, RabbitMQ.Client, Confluent.Kafka, Dekaf and NATS, all
of which return `Task`/`ValueTask` and take `CancellationToken`; the hosted services run on `BackgroundService`.

## What stands against it

1. **ExecutionContext does not flow by default.** `Promise.Config.AsyncFlowExecutionContextEnabled` is false, so an
   `AsyncLocal` set before an await is not restored after it. The dispatcher keeps its batch span in `Activity.Current`
   (an `AsyncLocal`) and stops it in a finally after awaits (`OutboxDispatcher.StartBatchActivity`/`StopBatchActivity`);
   logger scopes are `AsyncLocal` too. The library would have to turn the switch on.
2. **That switch is process-wide and one-way.** Setting it back to false throws `InvalidOperationException` ("Cannot
   disable AsyncFlowExecutionContext. It may only be enabled."), found by the smoke run. So is the rest of
   `Promise.Config` (`UncaughtRejectionHandler`, `ObjectPoolingEnabled`, the contexts): a library that sets them sets them
   for its host and for every other ProtoPromise user in the process.
3. **A dependency for every package.** On the public API, `Promise` would put ProtoPromise into
   `Princz.Outbox.Abstractions`, which references only the ULID package, and into every third-party `IOutboxPublisher`,
   `IOutboxStore` and inbox implementation. `PackageBoundaryTests` would have to change.
4. **The public-API interop costs a second object.** `AsValueTask()` on a pending promise takes a pooled
   `PooledValueTaskSource` and hooks it up as a second waiter (`Promises/Internal/AsValueTaskInternal.cs`), so the
   caller pays two pooled objects and one more callback per call. P01's `PromiseAsValueTask` arm measures it.
5. **Token conversion allocates.** `CancelationToken.ToCancellationToken()` creates a BCL `CancellationTokenSource` per
   ProtoPromise source and links it with a callback node (`CancelationInternal.cs`, `GetCancellationToken`). Every
   client call needs a BCL token, so ProtoPromise tokens only add work. P02 measures it.
6. **Pools that never shrink.** The peak number of in-flight publishes stays allocated. With `ConcurrentBatches` ×
   `PublishParallelism` in flight that is bounded, but it is held for the process's life.

## Benchmarks

`Princz.Outbox.Benchmark/Benchmarks/Micro/ProtoPromiseBenchmarks.cs`, in the micro A/B shape (`Control` against
candidates, items `P01` to `P06` in `benchmarks/Outbox.Micro/micro.py`). The package is referenced by the benchmark
project only. [protopromise-benchmarks-guide.md](protopromise-benchmarks-guide.md) is the step-by-step guide to running
them on another machine, with every arm explained.

Every hot-path async method of the library is covered by one of the six shapes:

| Hot-path method | Per | Item |
|---|---|---|
| `OutboxDispatcher.PublishAtAsync` (lone publish, parallelism 1, alone retry) | message | P01, P04 |
| `RabbitMqOutboxPublisher.SendAsync` over `RabbitMqConfirmedChannel.SendAsync` (lock contended, channel closed) | message | P03 |
| Kafka, NATS and AMQP 1.0 `PublishAsync` (one or two pooled layers over a waiter; N14, N15) | message | P01, P03 |
| `RabbitMqConfirmedChannel`'s send lock (DotNext `AsyncExclusiveLock`) | message | P06 |
| `NpgsqlInboxRepository.BeginProcessingAsync`, the session's `CommitAsync` | delivery | P05 |
| `OutboxPhaseDeadline` (read, publish and save deadlines) | phase | P02 |
| `OutboxDispatcher.DispatchAsync`, `OutboxPipeline` lanes, the store's `ReadBatchAsync` and `SaveAsync` | batch | P01 at `InFlight` 1 and 64 |
| `NpgsqlOutboxUnitOfWork.CommitAsync` | producer commit | P01 at `InFlight` 1 |

The per-batch and per-commit methods run one at a time per lane (or four with `ConcurrentBatches` 4, which `InFlight` 64
stands for as four windows of 16), so the pooling builder rarely misses there and P01 at `InFlight` 1 already shows what
a promise would change. Not covered, with the reason: the notifier (`OutboxNotifier`, a bounded `Channel` signalled per
commit; its cost is `TryWrite`, which N13 measures, and its reader wakes once per cycle), the retry and cleanup services
(per minute, not per message), and Npgsql's and RabbitMQ.Client's own state machines, which a promise in the library
cannot replace.

**P03_PublisherLayers**, **P04_CrossThreadCompletion**, **P05_InboxDelivery** and **P06_SendLock** were added after the
runs below; the guide describes them. Only their dry job has run (every case executes and its outcome check passes).

**P01_PublishStateMachine**: the dispatcher's per-message method (await the publisher's waiter, classify, store the
outcome) on each return type. A batch starts `InFlight` (1 or 16) from one thread, the waiters complete them, and each
result is read once. `Pending` false completes the waiter first, so nothing suspends. `InFlight` 64 and the
`ControlAgain` A/A arm were added after the runs below.

| Arm | What it is |
|---|---|
| `Control` | `async ValueTask` with `PoolingAsyncValueTaskMethodBuilder`, the library today |
| `DefaultValueTask` | `async ValueTask`, default builder |
| `PlainTask` | `async Task` |
| `AsyncPromise` | `async Promise`, internal use |
| `PromiseFlowingContext` | `async Promise` with `AsyncFlowExecutionContextEnabled`, which the library would need |
| `PromiseAsValueTask` | `async Promise` handed out as `ValueTask` through `AsValueTask()`, the public-API use |

**P02_PhaseDeadline**: one phase deadline. `Control` is `OutboxPhaseDeadline` (one reused source, reset per phase).
`CancelationSourceToBcl` creates `CancelationSource.New(limit, hostToken)` and converts its token for a client;
`ProtoTokenOnly` skips the conversion.

### Smoke run (a lead)

One in-process `ShortRun` (3 iterations) on the developer workstation (Windows 11, 24 logical cores, .NET 10), to prove
the arms run. Too noisy to decide anything, and in-process: once `PromiseFlowingContext` had run, the switch stayed on
for the cases after it, so the `AsyncPromise` rows after the first case ran with the context flowing. The run was cut
off by its one-minute limit before P01's last four cases.

P01, bytes per message from the GC counters:

| Case | Control | DefaultValueTask | PlainTask | AsyncPromise | PromiseFlowingContext | PromiseAsValueTask |
|---|---:|---:|---:|---:|---:|---:|
| InFlight 1, pending | 0 B, 71 ns | 152 B, 69 ns | 152 B, 67 ns | 0 B, 81 ns | 0 B, 77 ns | 0 B, 89 ns |
| InFlight 16, pending | 133 B, 94 ns | 152 B, 77 ns | 152 B, 71 ns | 0 B, 68 ns | not reached | not reached |
| InFlight 16, completed | 0 B, 19 ns | 0 B, 17 ns | 0 B, 18 ns | 0 B, 17 ns | 0 B, 16 ns | 0 B, 19 ns |

The 133 B at 16 in flight is e15's pool miss (14 of 16 boxes missed the per-thread and per-core cache). `async Promise`
allocates nothing there, with or without the flowing context.

P02, per phase:

| Arm | Time | Allocated |
|---|---:|---:|
| `Control` | 53 ns | 0 B |
| `CancelationSourceToBcl` | 494 ns | 86 B, with Gen1 and Gen2 collections |
| `ProtoTokenOnly` | 197 ns | 0 B |

P02 is decided by the lead already in direction (9 times slower, allocating, against an allocation-free control), but
like every row here it waits for the owner's run.

### Out-of-process run, one round (a lead)

2026-11-22 on the developer workstation: AMD Ryzen 9 9900X (24 logical cores), Windows 11 10.0.26200, .NET 10.0.15,
BenchmarkDotNet 0.15.8 default job, one launch per case, `OUTBOX_MICRO_ROUNDS` 1. Each case ran in its own process,
so the flowing-context switch did not leak. Time per message, allocation per message:

| Case | Control | DefaultValueTask | PlainTask | AsyncPromise | PromiseFlowingContext | PromiseAsValueTask |
|---|---:|---:|---:|---:|---:|---:|
| InFlight 1, completed | 19.1 ns | 17.8 ns | 15.5 ns | 18.5 ns | 28.4 ns | 17.8 ns |
| InFlight 1, pending | 48.1 ns | 52.5 ns, 152 B | 52.0 ns, 152 B | 49.0 ns | 49.4 ns | 64.7 ns |
| InFlight 16, completed | 14.3 ns | 14.2 ns | 15.8 ns | 20.5 ns | 14.4 ns | 13.7 ns |
| InFlight 16, pending | 54.7 ns, 133 B | 55.6 ns, 152 B | 54.1 ns, 152 B | 58.8 ns | 50.6 ns | 61.8 ns |

Every cell without a byte figure allocated nothing.

| P02 arm | Time | Allocated |
|---|---:|---:|
| `Control` | 37.5 ns | 0 B |
| `CancelationSourceToBcl` | 325.0 ns | 86 B (Gen0, Gen1 and Gen2 collections) |
| `ProtoTokenOnly` | 152.1 ns | 0 B |

What this lead shows:

- **Allocation is the only clear difference.** At 16 in flight and pending, `async Promise` allocates 0 B where the
  pooled builder allocates 133 B per message. That matches e15's pool miss. Both `async Promise` arms are allocation-free
  in every case.
- **Time shows no consistent winner.** `AsyncPromise` and `PromiseFlowingContext` run the same code apart from the
  switch, yet they trade places from case to case (20.5 against 14.4 ns at 16 completed, 58.8 against 50.6 ns at 16
  pending). That spread is process launch modes, not the switch. Deciding time needs the rounds of the micro workflow.
- **The public-API path is slower when a call suspends**: `PromiseAsValueTask` took 64.7 ns against 48.1 ns at 1 in
  flight and pending, which matches the second pooled source of point 4.
- **P02 is decided in direction:** ProtoPromise deadlines are 4 to 9 times slower than the reused source, and the
  conversion a client needs allocates and promotes to Gen2.

### Cloud VM, three rounds of P01 to P06 (a lead)

2026-11-22 on a shared cloud VM: Intel Xeon 2.10 GHz, 4 logical cores, 15 GB, Linux 6.18, .NET 10.0.15, BenchmarkDotNet
0.15.8, workstation concurrent GC. `MICRO_FILTER='Princz.Outbox.Benchmark.Micro.P0*' OUTBOX_MICRO_ROUNDS=3 bash
ci/micro-measure.sh`, no processor mask: 243 cases in 29.6 minutes, none failed, no arm tripped its outcome check.
Host class `shared`. **This host cannot decide time.** The A/A arm's per-round ratios ran from 0.63 to 1.45, its worst
median gain was 30.8%, and `micro.py` suggests a 61.6% threshold for it; within one process the coefficient of variation
reached 10 to 47%. Three rounds are below the five `micro.py` needs, so every row reads "not measured". Allocation is
deterministic and does read. Per-round ratio is candidate time over `Control` time; below 1 is faster.

Allocation per operation (the same in all three rounds):

| Item, case | Control | Candidates |
| --- | ---: | --- |
| P01 `InFlight` 16, pending | 133 B | `DefaultValueTask`, `PlainTask` 152 B; every promise arm 0 B |
| P01 `InFlight` 64, pending | 147 B | `DefaultValueTask`, `PlainTask` 152 B; every promise arm 0 B |
| P01 `InFlight` 1, pending | 0 B | `DefaultValueTask`, `PlainTask` 152 B; promise arms 0 B |
| P03, both lock cases | 280 B | `PromiseLayers`, `PromiseFlowingContext` 0 B; `PromiseInnerLayer` 210 B |
| P04 `InFlight` 16 | 133 B | `PlainTask` 152 B; promise arms 0 B |
| P04 `InFlight` 1 | 0 B | `PlainTask` 152 B; promise arms 0 B |
| P05 `Deliveries` 16 | 410 B | both promise arms 144 B |
| P05 `Deliveries` 1 | 144 B | both promise arms 144 B |
| P06 `Waiters` 15 | 1 B | `ProtoPromiseAsyncLock` 1 B; `Semaphore` 1,321 B |

Time, per-round ratios, for the arms that stand for an adoption and the items that read beyond the noise:

| Item, case | Arm | Ratios | A/A ratios of the case |
| --- | --- | --- | --- |
| P01 `InFlight` 16, pending | `PromiseFlowingContext` | 0.85, 0.96, 0.77 | 0.79, 1.13, 1.18 |
| P01 `InFlight` 64, pending | `PromiseFlowingContext` | 0.83, 0.90, 0.70 | 0.88, 1.15, 1.45 |
| P01 `InFlight` 1, pending | `PromiseFlowingContext` | 1.21, 0.92, 1.36 | 1.08, 0.79, 1.30 |
| P02 | `CancelationSourceToBcl` | 7.31, 6.33, 5.93 | no A/A arm |
| P02 | `ProtoTokenOnly` | 3.86, 3.37, 3.29 | no A/A arm |
| P03 lock pending | `PromiseLayers` | 0.78, 0.72, 0.69 | 0.96, 1.32, 0.69 |
| P03 lock pending | `PromiseFlowingContext` | 1.10, 1.56, 0.82 | 0.96, 1.32, 0.69 |
| P04 `InFlight` 1 | `PromiseFlowingContext` | 1.23, 1.31, 1.25 | 1.09, 1.06, 1.03 |
| P04 `InFlight` 1 | `PromiseAsValueTask` | 1.14, 1.18, 1.21 | 1.09, 1.06, 1.03 |
| P04 `InFlight` 16 | `PromiseFlowingContext` | 0.91, 0.88, 0.97 | 1.23, 1.05, 0.63 |
| P05 `Deliveries` 16 | `PromiseFlowingContext` | 1.40, 1.27, 1.10 | 0.97, 0.87, 0.91 |
| P06 `Waiters` 0 | `ProtoPromiseAsyncLock` | 0.65, 0.60, 0.59 | no A/A arm |
| P06 `Waiters` 0 | `Semaphore` | 0.69, 0.78, 0.66 | no A/A arm |
| P06 `Waiters` 15 | `ProtoPromiseAsyncLock` | 0.60, 0.51, 0.33 | no A/A arm |
| P06 `Waiters` 15 | `Semaphore` | 0.71, 0.63, 0.41 | no A/A arm |

What this lead shows:

- **The allocation saving holds on Linux with 4 cores**, and P03 and P05 add to it. The promise arms remove the pool miss
  of P01 (133 to 147 B per message at 16 and 64 in flight), the 280 B of P03's two layers (210 B remain when only the
  inner layer is a promise) and 266 of P05's 410 B at 16 deliveries. With one call in flight nothing is saved: the
  pooled builder's cache already covers it.
- **P04 did not show the cross-thread penalty it was written to find.** `Control` allocates 133 B at 16 in flight and
  0 B at 1, the same as P01, so completing on another thread did not make the BCL cache miss more on this host. This
  is ProtoPromise's "strongest case" in the guide, and here it adds nothing beyond P01. The 24-core workstation, with
  its 24 per-core slots, may differ; not measured.
- **Time: no adoption arm reads beyond the A/A spread.** `PromiseFlowingContext` was ahead in every round at P01's 16
  and 64 in flight and pending (0.70 to 0.96), but the A/A ratios of those cases reach 0.79 and 0.88 on the same side.
  It leaned slower where one call suspends across threads (P04 `InFlight` 1: 1.23 to 1.31, against an A/A of 1.03 to
  1.09) and in the inbox at 16 deliveries (1.10 to 1.40, against 0.87 to 0.97). Those two leans are the rows to watch
  in the quiet run.
- **P02 confirms its direction**: the ProtoPromise deadline is 3.3 to 3.9 times slower, and with the token conversion
  5.9 to 7.3 times, allocating 86 B. Nothing changes for P02.
- **P06 is the strongest time lead**, though still not beyond this host's worst A/A ratio (0.63):
  `ProtoPromiseAsyncLock` takes 0.59 to 0.65 of DotNext's lock uncontended and 0.33 to 0.60 with 15 waiters, every
  round, with no extra allocation. `SemaphoreSlim` is also ahead of DotNext's lock but allocates 1,321 B per queue of 15. P06 has no
  A/A arm, so its noise is inferred from the other items, and its gain is below the 61.6% the host's A/A suggests.
  Whether `await`ing ProtoPromise's lock from a BCL `async` method needs the flowing-context switch is not checked.
- **The A/A arm is missing from P02 and P06.** For P06 it is the item that needs one most; adding `ControlAgain` there
  would let the quiet run judge it on its own noise.

Why this host cannot decide time, with the probes that showed it (pinning, launches, `DOTNET_TieredPGO=0`) and what
would reduce the noise: [handover-2026-11-22-protopromise-runs.md](../handover-2026-11-22-protopromise-runs.md).

## To measure

On a quiet host, out of process (each case in its own process, so the flowing-context switch does not leak):

```
MICRO_FILTER='Princz.Outbox.Benchmark.Micro.P0*' OUTBOX_MICRO_ROUNDS=10 bash ci/micro-measure.sh
```

[protopromise-benchmarks-guide.md](protopromise-benchmarks-guide.md) has the host preparation, the report and how to
read each item. `MICRO_FILTER` is new in `ci/micro-measure.sh`; without it the script runs every micro class as before.

**The micro workflow now runs these items too.** The commit-message marker `[benchmark-micro]` runs every class in
`Benchmarks/Micro`, and the six items add 81 cases to the 109 a round had. Five rounds fit the workflow's 180-minute
timeout by the earlier estimate (101 cases took 58 minutes for five rounds); ten rounds no longer do. Not measured.

What would make internal use worth it: `AsyncPromise` or `PromiseFlowingContext` ahead of `Control` in time at
`InFlight` 16 and pending, with its 0 B confirmed, and no worse than `Control` at `InFlight` 1. Even then the gain is
about 86 B per message out of about 350 B, against the global switch of point 2.

## Not measured, not checked

- P04 is the only item on two threads (the waiters complete on a completer thread). The spin-locked pool under more
  threads is not measured.
- The real publishers and the end-to-end dispatch were not changed or run with ProtoPromise.
- `ProtoPromise.Analyzer`, `AsyncEnumerable<T>`, the channels, locks and promise groups were read about only: the library
  has no use for them that the BCL does not already cover.
- Checked, and no: the BCL pool's cache cannot be enlarged. `PoolingAsyncValueTaskMethodBuilderT.cs` in dotnet/runtime
  (main, read 2026-11-22) keeps one box in a thread-static field and one per core in an array of
  `Environment.ProcessorCount` slots; no environment variable or AppContext switch sizes it. The variable an earlier
  draft of this page named does not exist, so there is no configuration-only fix to compare against.
- Vendoring the ProtoPromise source as internal types (MIT) would remove points 2 and 3: the copy's `Promise.Config`
  and pools would be the library's own, not shared with the host. The cost is 239 source files to keep in step
  with upstream, and every rule of the library's analyzers on them. Not tried.
