# ProtoPromise: plan for the internal copy (2026-12-06, revised 2026-12-07)

The owner decided on 2026-12-06 to copy and optimize ProtoPromise code into the library instead of referencing the
NuGet package, and that runs on WSL2 Ubuntu count as Linux. This replaces D4's "wait for a Linux end-to-end run" in
[the 2026-12-02 results](protopromise-results-2026-12-02.md) with: adopt as internal code, measured on WSL2. Option D of
that page ("vendor as internal source, 239 files, not tried") is the chosen direction; this plan keeps the copy far
smaller than 239 files.

Revised on 2026-12-07 after [the review](protopromise-vendoring-plan-review-2026-12-06.md); section 8 lists what changed
and why.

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

On WSL2, with the shipped RabbitMQ publisher through `Outbox.EndToEnd` (or the publisher lane's `-raw-p16` row), take
an allocation profile and count, per builder-annotated method, how often it suspends and how many boxes it allocates
per message. Do the same for NATS, AMQP 1.0 and Dekaf at their default settings.

- If no shipped path allocates state-machine boxes per message at the default settings, **stop**: record that stage 1
  is not needed and go to the cleanup (section 7, step 6). The copy decision then has nothing to copy.
- Otherwise the methods that miss form the **allowlist** for stage 1. No method gets the new builder without a
  measured miss.

## 4. Stage 1: a bounded pooled `ValueTask` builder

**What:** an internal `AsyncMethodBuilder` for `ValueTask` and `ValueTask<T>`, adapted from the .NET 10
`PoolingAsyncValueTaskMethodBuilder` (box, reset and consumption paths, continuation registration) with its pool
replaced by a shared per-type pool modeled on ProtoPromise's `PoolInternal.cs`. Execution context always flows, as in
the BCL builder, so there is no switch.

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
| MassTransit, Wolverine, persistence | not unless step 0 shows misses |

Where a wrapper has no classification, cleanup or other work after its await, return the inner waiter's `ValueTask`
directly instead, as RabbitMQ's fast path does; that needs no builder at all.

## 5. Stage 1 gates, fixed before measuring

**Correctness (unit tests, deterministic):**

- For `ValueTask` and `ValueTask<T>`: an incomplete await that resumes on another thread still sees the original
  `Activity.Current` and logger scope; also under `ConfigureAwait(false)` and with execution-context flow suppressed by
  the caller.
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

**Shipped path (WSL2, `Outbox.EndToEnd`, shipped publisher):**

- Baseline build against candidate build, same broker, workload and offered rate, five pairs, an A/A pair first.
- Metrics: first business handler entries per second, commit-to-first-handler p99, managed bytes per message (the
  publisher lane reports bytes per operation; divide by the batch size).
- Adopt when bytes per message drop on the allowlisted transports and throughput and p99 do not get worse than the A/A
  spread. The margins are written into the run script before the run.
- The layered `-layers-p16` row stays as a diagnostic for the builder in isolation, not as the verdict.

## 6. Stage 2: a minimal `async Promise`, only on separate evidence

Stage 1's result against `PromiseFlowingContext` is evidence for stage 2, not a trigger. Stage 2 opens only when a
flowing-context prototype **with the real public `ValueTask` bridge** shows a material, repeatable gain over stage 1 on
the shipped-path run, with the minimum useful gain set before that run. P03's `PromiseInnerLayer` arm (inner layer a
promise, awaited directly from a `ValueTask` method) prices the bridge.

If it opens: copy the `async Promise` and `Promise<T>` builders, the promise box, its pool, and awaiting `Task`,
`ValueTask` and `Promise` inside an `async Promise` method, with execution-context flow hard-wired on. Leave out
`Promise.Config`, causality traces, progress, cancelation sources, `Deferred`, channels, `AsyncLock`, combinators and
Unity support. A promise never leaves the library's own code.

## 7. Order of work

1. Owner: finish the Ubuntu first-start setup in WSL2, install the .NET 10 SDK, clone inside the Linux filesystem.
2. WSL2 smoke: `counters --filter P06` to see whether hardware counts work in WSL2.
3. Step 0 on WSL2 (owner runs). Stop here if nothing misses.
4. Stage 1 code, pool counters and correctness tests; the benchmark changes of section 5 (implementation by a
   delegated agent, no runs).
5. Owner's WSL2 runs: micro gates, then the shipped-path pairs.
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
