# ProtoPromise: plan for the internal copy (2026-12-06, revised 2026-12-07)

The owner decided on 2026-12-06 to copy and optimize ProtoPromise code into the library instead of referencing the
NuGet package, and that runs on WSL2 Ubuntu count as Linux. This replaces D4's "wait for a Linux end-to-end run" in
[the 2026-12-02 results](protopromise-results-2026-12-02.md) with a WSL2 allocation screen of the shipped publishers.
If the screen establishes a useful allocation target, proceed with a small internal copy under option D.

Section 8 records the first [review](protopromise-vendoring-plan-review-2026-12-06.md). The [follow-up change record](protopromise-vendoring-plan-changes-2026-12-06.md)
explains the corrections to the run procedure and decision gates.

## 1. What the repository already has

Read before copying anything; most of the machinery already exists in the library.

| Already adopted | Where | What it means for the copy |
| --- | --- | --- |
| `PoolingAsyncValueTaskMethodBuilder` (BCL) on 79 production async methods | every package; the per-message candidates are in section 4 | This is the `Control` arm of P01, P03 and P04. Swapping the builder attribute on a method is a one-line change that keeps its `ValueTask` signature. |
| Hand-written `IValueTaskSource` waiters on `ManualResetValueTaskSourceCore` | `OutboxDispatcher.PublishWindow`, `OutboxPipeline.Drain`, `OutboxWakeRelay`, `RabbitMqConfirmedChannel` confirm waiter (also an `IThreadPoolWorkItem`), `KafkaDeliveryWaiter`, `KafkaDekafDeliveryWaiter` | The waits the publishers await are already pooled. Nothing from ProtoPromise's waiters, `Deferred` or completion sources is needed. |
| Direct waiter return on the fast path | `RabbitMqOutboxPublisher.PublishAsync` returns `waiter.WaitAsync(...)` when `TrySend` succeeds synchronously; Confluent Kafka returns its delivery waiter the same way | On these paths no async state machine runs per message, so no builder can save anything there. Where a wrapper does no work after its await, this pattern beats any builder. |
| A ProtoPromise source adaptation, with its MIT notice | `Princz.Outbox.Benchmark/Benchmarks/Micro/PooledFifoAsyncLock.cs` and `Princz.Outbox.Benchmark/THIRD-PARTY-NOTICES.md` (v3.5.2, commit `a9ecd3067894465da36edebf008cd5c504230e82`) | The precedent for headers and notices. Use the same version and commit. The lock stays benchmark-only (D1 chose `SemaphoreSlim`). |
| `InternalsVisibleTo` from `Princz.Outbox` to every persistence and transport package | `Princz.Outbox/Global.cs` | An internal type in `Princz.Outbox` is reachable from all hot paths. `Outbox.Comparisons` is not a friend yet; add it only if its layered mirror uses the builder. |
| `PackageBoundaryTests.EachPackage_DeclaresItsTypesInItsOwnNamespace` | `Princz.Outbox.Test` | It checks exported types only, so an internal copy in `Princz.Outbox` passes as it is. |
| `Microsoft.Extensions.ObjectPool` | `NpgsqlCommandPool` | The comparison for the copied pool if the copied stack contends. |

## 2. Where the measured gain comes from, and whether shipped code still pays it

1. **Allocation.** The BCL builder caches one box per thread and one per core per state-machine type, with no setting.
   When many calls of one method are suspended from one thread, it misses. Two figures exist and measure different
   things: experiment e15 (2026-11-11) attributed about 86 B per dispatched RabbitMQ message to three pooled methods
   that missed; P01 shows 133 to 147 B per message in a synthetic arm that suspends `PublishAtAsync` 16 or 64 times.
2. **Instructions.** The promise arms retire 0.67 to 0.92 of `Control`'s instructions. Which part saves them (the box,
   the continuation path, the execution-context capture) is not known.

**The shipped path may no longer pay the first cost.** With the default `PublishParallelism` of 16 and no batch
publisher, the dispatcher uses `PublishInWindowAsync`, which holds the publisher's own `ValueTask`; `PublishAtAsync`
runs one at a time (one message, parallelism 1, the alone retry). And RabbitMQ's `TrySend` fast path returns the
confirm waiter directly. So P01's 16-in-flight shape is not what the shipped dispatcher does, and e15 predates part of
the fast path. Step 0 measures this before any code is written.

## 3. Step 0: measure the shipped path's misses (no new library code)

The owner profiles the shipped RabbitMQ 0.9.1, RabbitMQ AMQP 1.0, Confluent Kafka, Dekaf, and NATS JetStream publishers
through `Outbox.EndToEnd` on WSL2. Use the default dispatcher and publisher settings first and record the workload used.
The corresponding `-raw-p16` publisher-lane rows can help attribute an allocation to a shipped publisher.

Before collecting results, record the smallest useful saving in **managed state-machine box bytes per completed message**
and the workload volume needed to resolve it. Use P01's pending `Control` as a positive control for identifying boxed
state machines. Attribute sampled box bytes to their builder-annotated methods in the warmed-up workload, and normalize
by the completed messages in that same window. Measure suspension frequency separately if it would change the decision.
Use the [Step 0 procedure in the guide](protopromise-benchmarks-guide.md#step-0-profile-the-shipped-publishers-on-wsl2)
to check sensitivity and keep the raw evidence.

**Result (2026-12-07):** proceed to Stage 1 for RabbitMQ AMQP 1.0, Dekaf and NATS JetStream; no publisher box was
detected for RabbitMQ 0.9.1 and Confluent Kafka. See [Step 0 results](protopromise-step0-results-2026-12-07.md).

- **Proceed to Stage 1** when a covered workload has a repeatable, actionable box allocation rate. Build the allowlist
  from the methods attributed to those misses.
- **Close the copy work for the covered workloads** when the evidence puts box allocation below the recorded minimum
  in every measured configuration. Record the scope and the detection limit, then proceed to the cleanup in section 7.
- **Record an inconclusive result** when the profiler or workload cannot resolve the minimum. A trace with no box
  samples is a non-detection. Extend or refine the measurement before making the stop decision.

## 4. Stage 1: a bounded pooled `ValueTask` builder

The [Stage 1 plan](protopromise-stage1-plan-2026-12-07.md) narrows this section to the three methods Step 0 found.

**Result (2026-12-08):** RabbitMQ AMQP 1.0 (291 B/message saved, 3,000/s) and Dekaf (169 B/message, 1,500/s) adopt
the shared-pool builder; NATS JetStream falls back to `PoolingAsyncValueTaskMethodBuilder<>` after failing the time
screen and the pool rule. See the [Stage 1 plan](protopromise-stage1-plan-2026-12-07.md) for the per-rule results.

**What:** an internal `AsyncMethodBuilder` for `ValueTask` and `ValueTask<T>`, adapted from the .NET 10
`PoolingAsyncValueTaskMethodBuilder` (box, reset and consumption paths, continuation registration) with its pool
replaced by a shared per-type pool modeled on ProtoPromise's `PoolInternal.cs`. Follow the BCL's execution-context
semantics, including caller-suppressed flow.

**Pool rules:**

- 256 is an idle-retention limit per type, a constant. A box returned to a full pool is cleared and dropped.
- A box goes back only when its consumer takes the result (`GetResult`), after the source is reset and the state
  machine, captured execution context and references to the prior operation are cleared.
- The lock covers one push or pop; clearing and allocation happen outside it.
- Debug counters for misses, drops and retained depth, used by the tests and benchmarks.

**Where:** `Princz.Outbox/Threading/` (internal, namespace `Princz.Outbox`). Each adapted file names its upstream
file and exact revision. A `THIRD-PARTY-NOTICES.md` beside the project, packed into the `.nupkg`, carries the full
ProtoPromise MIT notice and the .NET Foundation notice.

**Call sites:** only the step 0 allowlist. Candidates by reading the code, to be confirmed by step 0:

| Package | Methods |
| --- | --- |
| Core | `OutboxDispatcher.PublishAtAsync` (serial only; low priority) |
| RabbitMQ 0.9.1 | `RabbitMqOutboxPublisher.EndSendAsync` (when `TrySend` cannot finish synchronously), `RabbitMqConfirmedChannel.SendAsync` and `FinishSendAsync`; `RabbitMqOutboxPublisher.SendAsync` only on closed-channel and isolation paths |
| Kafka | `PublishWhenRoomAsync` and `WaitForRoomAsync` (local backpressure only) |
| Dekaf | `PublishAsync`, and `AppendedAsync` if pending appends are common |
| NATS, AMQP 1.0 | `NatsOutboxPublisher.SendAsync`, `RabbitMqAmqp10OutboxPublisher.PublishCoreAsync` |
| MassTransit, Wolverine, persistence | Require their own measured workloads before entering the allowlist. The five default profiles do not establish coverage for these paths. |

Where a wrapper has no classification, cleanup or other work after its await, return the inner waiter's `ValueTask`
directly instead, as RabbitMQ's fast path does; that needs no builder at all.

## 5. Stage 1 gates, fixed before measuring

**Correctness (unit tests, deterministic):**

- For `ValueTask` and `ValueTask<T>`, force an incomplete await that resumes on another thread. With normal flow,
  assert that the initiating `Activity.Current` and logger scope are visible after resumption. Repeat with
  `ConfigureAwait(false)`.
- For suppressed flow, suppress around the invocation and restore flow on the initiating thread before awaiting the
  result. Resume on a worker with clean ambient state and assert that the initiating activity and scope are absent.
- Concurrent operations with distinct ambient values stay isolated across box reuse.
- Synchronous completion, success, fault, cancellation, and a completed result consumed later.
- A burst above 256 followed by idle leaves at most 256 retained boxes per type.

**Micro (WSL2, paired BenchmarkDotNet rounds with `ControlAgain`):**

- Arms in P01, P03, P04: `Control`, `ControlAgain`, `PooledBox`, `PromiseFlowingContext`.
- P03 gains the in-flight parameter (1, 16, 64); P04 gains 64.
- Allocation: no state-machine box allocated per operation in warmed-up rounds, confirmed from the raw measurements
  and the pool's miss counter, not from a rounded bytes-per-operation figure.
- Time: no worse than `Control` at 1 in flight and in P01's synchronous cases, beyond the A/A spread.
- Instructions are **reported, not gated**: `CounterRunner --flowing` must include `ControlAgain` and `PooledBox` (its
  arm filter takes only `Control` and `*FlowingContext` today), with the switch set before any measured arm. P04's
  counts cover the benchmark thread only, so P04 is judged on time and allocation. If WSL2 does not expose a hardware
  counter, the instruction column is marked unavailable.

**Shipped path on WSL2:**

- **Throughput and latency.** Compare five baseline/candidate `Outbox.EndToEnd` pairs with the shipped publisher,
  using the same broker, workload and offered rate. Run an A/A pair first. Read
  `firstBusinessHandlerMessagesPerSecond` and `producerCommitToFirstHandlerMs.p99` from the reconciled runs.
- **Managed allocation.** Compare the same two builds in the publisher lane's matching shipped `-raw-p16` rows, with
  their own A/A and five pairs. Read `AllocatedBytesPerOperation / BatchSize` from `samples.json` for each matching
  cell. This is process-wide managed allocation within the publisher lane's dispatch-to-consumer boundary.
- Adopt when the allocation comparison shows a repeatable drop on the allowlisted transports and the end-to-end
  comparison clears the throughput and p99 regression margins. Set the margins and paired verdict rules in the
  run script before the runs. The layered `-layers-p16` row diagnoses the builder in isolation.

## 6. Stage 2: a minimal `async Promise`, only on separate evidence

Stage 1's result against `PromiseFlowingContext` informs the separate Stage 2 decision. Stage 2 opens only when a
flowing-context prototype **with the real public `ValueTask` bridge** shows a material, repeatable gain over stage 1 on
the shipped-path run, with the minimum useful gain set before that run. P03's `PromiseFlowingContext` runs both
promise layers and converts the outer promise with `AsValueTask()`. `PromiseInnerLayer` measures a direct await of the
inner promise inside the outer `ValueTask` method.

If it opens: copy the `async Promise` and `Promise<T>` builders, the promise box, its pool, and awaiting `Task`,
`ValueTask` and `Promise` inside an `async Promise` method, with execution-context flow hard-wired on. Leave out
`Promise.Config`, causality traces, progress, cancelation sources, `Deferred`, channels, `AsyncLock`, combinators and
Unity support. A promise never leaves the library's own code.

## 7. Order of work

1. Owner: finish the Ubuntu first-start setup in WSL2, install the .NET 10 SDK, clone inside the Linux filesystem.
2. Owner runs Step 0 on WSL2 and records its decision. Resolve an inconclusive result before proceeding.
3. If Step 0 identifies an allocation target, implement the Stage 1 builder, pool counters, correctness tests, and
   benchmark changes in section 5.
4. Owner runs the WSL2 micro gates, then both shipped-path comparisons. The optional `counters --filter P06` smoke
   checks hardware counts for the instruction report.
5. Apply the separate Stage 2 decision in section 6.
6. Cleanup once the decisions are recorded: remove or replace the ProtoPromise arms in P01, P03, P04 and P06, the
   comparison's `-promise` row and its environment metadata, both package references and the central version entry.
   Keep `PooledFifoAsyncLock.cs` and its notice. Update D4 in the results page and the release notes.

## 8. What the review changed

| Review finding | Change |
| --- | --- |
| Stage 1 acceptance and the stage 2 trigger contradicted each other | Instructions are reported, not gated, in stage 1; stage 2 needs its own shipped-path evidence with the real bridge (sections 5, 6) |
| No correctness gate for context flow and box lifetime | Correctness tests and box return rules (sections 4, 5) |
| The tools cover only part of the gate | `CounterRunner` filter, P03/P04 in-flight levels, P04 judged on time and allocation, raw allocation data (section 5) |
| The layered comparison does not verify the shipped path | Shipped-publisher pairs in `Outbox.EndToEnd` decide; the layered row diagnoses (section 5) |
| Use a measured allowlist of call sites | Step 0 and the allowlist; `EndSendAsync` and Dekaf added, `PublishAtAsync` demoted (sections 3, 4) |
| Size the pool from retention | 256 as idle retention, drop on overflow, lock-free of clearing, pool counters (section 4) |
| Notices and benchmark removal | .NET Foundation notice added, `.nupkg` check, full cleanup list (sections 4, 7) |
| Added after checking the code for the review | The shipped dispatcher does not suspend `PublishAtAsync` 16 at a time, and RabbitMQ's fast path returns its waiter directly, so step 0 can end the work (sections 2, 3) |
