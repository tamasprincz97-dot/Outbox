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
