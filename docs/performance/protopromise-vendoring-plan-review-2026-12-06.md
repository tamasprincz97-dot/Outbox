# Review of the ProtoPromise vendoring plan

Reviewed revision `86d820e` on `docs/protopromise-vendoring-plan` on 2026-12-06. The review uses source inspection and
the committed benchmark results. New runs are for the owner to start. [Plan](protopromise-vendoring-plan-2026-12-06.md) ·
[Review brief](protopromise-vendoring-plan-review-brief-2026-12-06.md)

**Revise the gates before implementation.** A bounded shared pool is a plausible way to recover the state-machine box
allocations that motivated Stage 1. Give the candidate a correctness gate and a comparison on the shipped path. Stage 2
needs separate evidence that the extra promise implementation improves the production workload.

## Findings

### High — §§3–4. Stage 1 acceptance and the Stage 2 trigger conflict

Stage 1 requires `PooledBox` to match or beat `PromiseFlowingContext` in instructions at 16 and 64 in flight. Stage 2
requires the candidate to keep less than half of the same saving at 16. For example, with `Control` at 100 instructions
and `PromiseFlowingContext` at 82, a candidate at 93 recovers 7 of the 18 instructions. It could eliminate the box
allocations and pass the time gate, yet fail Stage 1 acceptance and trigger the more complex design. Stage 2 also needs a
bridge measurement. P03's `PromiseInnerLayer` awaits the channel promise directly from a `ValueTask` method. The
`PromiseFlowingContext` arm measures both promise layers with the outer `AsValueTask()` bridge. [Stage 1 and Stage 2
rules](protopromise-vendoring-plan-2026-12-06.md#3-stage-1-a-pooled-valuetask-builder-the-smallest-copy) ·
[P03 arms](../../Princz.Outbox.Benchmark/Benchmarks/Micro/ProtoPromiseBenchmarks.cs#L280)

**Proposed change.** Adopt Stage 1 when it saves allocations on the targeted shipped path and clears the correctness and
regression gates below. Report the comparison with `PromiseFlowingContext` as evidence for Stage 2. Open Stage 2 only
when a flowing-context prototype with the actual public `ValueTask` bridge shows a material, repeatable improvement
over Stage 1 on that workload. Set the minimum useful improvement before the run and evaluate it against the A/A spread.

### High — §3. Context flow and box lifetime need a correctness gate

`PromiseFlowingContext` enables upstream execution-context flow. The benchmark cleanup checks publish results, so an
implementation that drops the ambient activity or logger scope could still pass. The dispatcher relies on
`Activity.Current` for its batch phase events and to stop the span. The .NET builder also has internal state-machine-box
registration paths for standard awaiters. A public-API implementation generally needs a cached continuation delegate
and must preserve the awaiter's scheduling behavior. The change to continuation registration can affect instruction
counts independently of the pool. [Benchmark setup and cleanup](../../Princz.Outbox.Benchmark/Benchmarks/Micro/ProtoPromiseBenchmarks.cs#L84) ·
[Dispatcher span handling](../../Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs#L381) ·
[.NET awaiter dispatch](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/System/Runtime/CompilerServices/AsyncTaskMethodBuilderT.cs#L99)

**Proposed change.** Add deterministic tests for both `ValueTask` and `ValueTask<T>`. Force an incomplete await to
resume on another thread and assert that the original `Activity.Current` and logger scope are visible after resumption.
Cover default scheduling, `ConfigureAwait(false)`, and caller-suppressed execution-context flow. Run concurrent
operations with distinct ambient values and check that reuse preserves isolation. Exercise synchronous completion,
success, faults, cancellation, and a completed operation whose result is consumed later. Return a box only when its
consumer takes the result. Before reuse, reset the source and clear the state machine, captured execution context, and
references to the prior operation. [The BCL reset path](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/System/Runtime/CompilerServices/PoolingAsyncValueTaskMethodBuilderT.cs#L324) ·
[The BCL consumption path](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/System/Runtime/CompilerServices/PoolingAsyncValueTaskMethodBuilderT.cs#L418)

### High — §§3 and 6. The tools cover only part of the proposed gate

| Check | Existing coverage | Proposed change |
| --- | --- | --- |
| Pending publishes at 1, 16, and 64 in flight | P01 has all three levels and a synchronous control case. P03 fixes in-flight at 16 and varies lock contention. P04 has 1 and 16. | Parameterize P03 and add 64 to P04 if the same matrix applies to all three. Keep P01's synchronous cases to detect fast-path regressions. |
| Time and managed bytes per message | BenchmarkDotNet has a memory diagnoser and per-round A/A via `ControlAgain`. `CounterRunner` records process-wide bytes and normalizes by `OperationsPerInvoke`. | Use paired BenchmarkDotNet rounds for time and raw allocation data for the warmed-up allocation check. Check the baseline and A/A first. The counters report rounds bytes per operation to one decimal place. Inspect the raw measurements and pool misses before claiming zero box allocations. |
| Instructions against `PromiseFlowingContext` | `CounterRunner --flowing` includes `Control` and the flowing arm. It skips both `ControlAgain` and a newly named `PooledBox`. `counters.py` pairs observations within the same source file. | Include the three comparators and A/A in the same flowing-mode run, with the switch set before any measured arm. Record the A/A instruction spread. Confirm that WSL2 exposes a usable hardware counter and label the instruction result unavailable if it cannot be measured. |
| Cross-thread instructions in P04 | The counter covers user-mode instructions on the benchmark thread. The completer thread runs the state-machine continuations. | Count both threads for a whole-operation instruction gate, or use P04 for wall time, allocation, and completion behavior. |

P04 completes the state machines on the worker, then consumes the `ValueTask` results on the initiating thread. The
BCL returns a box to its cache from `GetResult`. The P04 comment about where the BCL thread-local cache is populated
should reflect consumption on the initiating thread. If cross-thread **return** matters for the pool decision, add a
workload that consumes results on a different thread from the one that starts them. [P01, P03, and P04
cases](../../Princz.Outbox.Benchmark/Benchmarks/Micro/ProtoPromiseBenchmarks.cs) ·
[Microbenchmark configuration](../../Princz.Outbox.Benchmark/Benchmarks/Micro/MicroBenchmark.cs#L83) ·
[Counter arm filter](../../Princz.Outbox.Benchmark/Benchmarks/Micro/CounterRunner.cs#L82) ·
[Counter scope](../../Princz.Outbox.Benchmark/Benchmarks/Micro/CounterRunner.cs#L337) ·
[Counter report pairing](../../benchmarks/Outbox.Micro/counters.py#L37)

### High — §5. The layered comparison leaves the shipped path unverified

The publisher lane runs the dispatcher over an in-memory store. Its RabbitMQ mirror forces both async layers on every
message. In the shipped publisher a successful synchronous `TrySend` hands the confirm waiter directly to the
dispatcher. The mirror therefore measures a path where the candidate gets more opportunities to save boxes. The two
published allocation figures also have different boundaries. E15 attributed about 86 B per dispatched message to pool
misses across three methods in its run. P01 observed 133 to 147 B per message in the synthetic suspended arm. The 92 µs
figure is the reciprocal of the E3 throughput. It puts the microbenchmarks in scale, while a new run is needed to tell
whether CPU work or allocation limits the shipped path. [Publisher comparison
boundary](../../benchmarks/Outbox.Comparisons/README.md#the-protopromise-pair-decision-d4) ·
[Shipped RabbitMQ routing](../../Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqOutboxPublisher.cs#L177) ·
[E15 allocation profile](experiments-2026-11-11-e15.md#what-is-left-and-why) ·
[Historical results and scale estimate](protopromise-results-2026-12-02.md#43-what-a-gain-here-is-worth-end-to-end)

**Proposed change.** Use the layered row to diagnose the builder in isolation. Pair baseline and candidate builds with
the shipped RabbitMQ publisher in `Outbox.EndToEnd` on WSL2, including an A/A baseline in the same session. Use first
business handler entries per second and commit-to-first-handler latency, with the same broker, workload, and offered
rate per pair. Set the throughput regression margin and verdict rule before collecting data. Use the shipped publisher
row to measure managed bytes per message and record how often the affected branches suspend. The publisher lane emits
bytes per operation, so divide by the batch size when comparing bytes per message. If the layered mirror uses the
internal builder directly, its `Outbox.Comparisons` assembly needs internal access from the core project. [Existing
comparison recipe](../../benchmarks/Outbox.Comparisons/README.md#L114) ·
[Allocation denominator](../../benchmarks/Outbox.Comparisons/PublisherComparison.cs#L245) ·
[End-to-end metrics](../../benchmarks/Outbox.EndToEnd/README.md#L111) ·
[Core friend assemblies](../../Princz.Outbox/Global.cs#L3)

### Medium — §§1 and 3. Use a measured allowlist of call sites

| Path | Review and proposed scope |
| --- | --- |
| Dispatcher `PublishAtAsync` | The single-message and parallelism-one paths await it serially within a batch. Interrupted messages are also retried through it serially. The parallel publish window holds the publisher's own `ValueTask`. Prioritize the transport call sites for an allocation result in the normal window. [Dispatcher selection](../../Princz.Outbox/Outbox/BackgroundService/OutboxDispatcher.cs#L138) |
| RabbitMQ 0.9.1 | Add `RabbitMqOutboxPublisher.EndSendAsync` to the slow-path candidates. When `TrySend` has to wait on the lock, sequence number, or client write, the outer layer calls `EndSendAsync` and the channel uses `SendAsync` or `FinishSendAsync`. The outer `RabbitMqOutboxPublisher.SendAsync` is used on closed-channel and isolation paths. Measure the frequency of each before selecting the swaps. [Publisher routing and end step](../../Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqOutboxPublisher.cs#L177) · [Channel routing](../../Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqConfirmedChannel.cs#L125) |
| Kafka and Dekaf | Confluent Kafka returns its delivery waiter directly in the normal path. `PublishWhenRoomAsync` handles local backpressure and calls `WaitForRoomAsync`. Dekaf's ordinary `PublishAsync` awaits the client's produce operation and is a candidate for an independent measurement. Its per-record `AppendedAsync` belongs to the measured batch or isolated path if pending appends are common. [Kafka routing](../../Princz.Outbox.Transport.Kafka/Outbox/BackgroundService/KafkaOutboxPublisher.cs#L269) · [Dekaf publish](../../Princz.Outbox.Transport.KafkaDekaf/Outbox/BackgroundService/KafkaDekafOutboxPublisher.cs#L232) · [Dekaf append](../../Princz.Outbox.Transport.KafkaDekaf/Outbox/BackgroundService/KafkaDekafOutboxPublisher.cs#L498) |
| Other publishers and persistence | The NATS and AMQP 1.0 examples are per-message methods, but use different client awaits. MassTransit and Wolverine also have per-message builder annotations. Use allocation profiles under each transport's supported workload before extending the allowlist. Check batch and persistence paths separately if their measured allocation justifies it. [NATS](../../Princz.Outbox.Transport.Nats/Outbox/BackgroundService/NatsOutboxPublisher.cs#L190) · [AMQP 1.0](../../Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/RabbitMqAmqp10OutboxPublisher.cs#L356) · [MassTransit](../../Princz.Outbox.Transport.MassTransit/Outbox/BackgroundService/MassTransitOutboxPublisher.cs#L18) · [Wolverine](../../Princz.Outbox.Transport.Wolverine/Outbox/BackgroundService/WolverineOutboxPublisher.cs#L22) |

There are 79 production builder annotations at the reviewed revision. Core declares the intended transport and
persistence assemblies as friends, and the namespace test inspects exported types. The repository has several reusable
waiters, with allocations on cold starts or pool misses, as well as native client and `Task` awaits. Describe Stage 1's
target as the measured state-machine boxes. [Friend assemblies](../../Princz.Outbox/Global.cs#L3) ·
[Namespace boundary test](../../Princz.Outbox.Test/TestCases/PackageBoundaryTests.cs#L84) ·
[Confirm waiter rent](../../Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqConfirmedChannel.cs#L206) ·
[AMQP client await](../../Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/BackgroundService/RabbitMqAmqp10OutboxPublisher.cs#L418)

### Medium — §§2–3. Size the pool from observed concurrency and retention

The .NET 10 builder caches one box locally per thread and one per core per closed state-machine box type, with fixed
capacity and no public setting. The generic `ManualResetValueTaskSourceCore<T>` supports reusable sources. A shared
pool therefore can remove steady-state box misses at 16 and 64 if it can retain enough completed and consumed boxes.
Execution-context capture and the continuation adapter are separate costs. ProtoPromise's per-type pool uses a linked
stack behind a short spin lock. It has explicit pool clearing and its ordinary return path has no depth cap.
[.NET pool](https://github.com/dotnet/runtime/blob/v10.0.0/src/libraries/System.Private.CoreLib/src/System/Runtime/CompilerServices/PoolingAsyncValueTaskMethodBuilderT.cs#L280) ·
[ProtoPromise pool](https://github.com/timcassell/ProtoPromise/blob/a9ecd3067894465da36edebf008cd5c504230e82/Package/Core/InternalShared/PoolInternal.cs#L62) ·
[Upstream stack](https://github.com/timcassell/ProtoPromise/blob/a9ecd3067894465da36edebf008cd5c504230e82/Package/Core/InternalShared/ValueCollectionsInternal.cs#L200)

**Proposed change.** Use 256 as an initial **idle retention** limit per type. Clear and drop overflow boxes. Keep the
critical section to a bounded push or pop, with clearing and allocation outside the lock. Measure misses, drops, and
retained depth across types, with concurrent producers, cross-thread returns, and a burst above the limit followed by
idle time. Check tail latency under contention before choosing a single shared stack. The existing
`DefaultObjectPoolProvider` is a comparison for the pool alone if the copied stack contends. At individual call sites
the simpler built-in optimization is direct `ValueTask` forwarding from a reusable `IValueTaskSource`, as the
RabbitMQ fast path already does. Use that approach where the wrapper has no result classification, cleanup, or other
work after the await. [Existing object pool](../../Princz.Outbox.Persistence.Npgsql/Utils/NpgsqlCommandPool.cs#L9) ·
[RabbitMQ direct waiter return](../../Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqOutboxPublisher.cs#L198)

### Medium — §§3 and 6. Record both sources and plan the benchmark removal

The existing benchmark notice contains the full upstream copyright and MIT text for ProtoPromise. A packed notice in
the core package can cover the adaptation when it includes the complete upstream notices. If the builder adapts
.NET runtime implementation code as planned, include the .NET Foundation and Contributors notice as well. The core
project's own MIT metadata identifies its license. Keep each adapted file's origin, exact revision, and applicable
notice in the source distribution. Verify that the produced `.nupkg` contains the notices. [Existing
notice](../../Princz.Outbox.Benchmark/THIRD-PARTY-NOTICES.md) ·
[ProtoPromise license](https://github.com/timcassell/ProtoPromise/blob/a9ecd3067894465da36edebf008cd5c504230e82/LICENSE) ·
[.NET runtime license](https://github.com/dotnet/runtime/blob/v10.0.0/LICENSE.TXT) ·
[Core package metadata](../../Princz.Outbox/Princz.Outbox.csproj#L8)

Keep the upstream benchmark arms available through the decisions that depend on them. Once those decisions are recorded,
remove or replace the ProtoPromise arms in P01, P03, P04, and P06, the comparison's promise row and environment
metadata, and both package references and the central version entry. Keep the adapted FIFO lock and its notice.
[Microbenchmarks](../../Princz.Outbox.Benchmark/Benchmarks/Micro/ProtoPromiseBenchmarks.cs) ·
[Comparison cleanup](../../benchmarks/Outbox.Comparisons/README.md#L146) ·
[Central package version](../../Directory.Packages.props#L62)

## Suggested decision order

1. Define the Stage 1 correctness checks, workload matrix, A/A comparisons, and acceptance margins before measuring.
2. Prototype the bounded `ValueTask` builder and run the correctness and micro gates. Use pool statistics to explain
   the allocation change and pick the initial call sites.
3. Measure the selected builder swaps with the shipped RabbitMQ path on WSL2. Use the layered publisher case to
   explain any difference in allocation or throughput. Use transport-specific evidence for later swaps.
4. Revisit Stage 2 only if the matching flowing-context and bridged prototype still demonstrates material value over Stage 1.
