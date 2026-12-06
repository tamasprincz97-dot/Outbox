# ProtoPromise: plan for the internal copy (2026-12-06)

The owner decided on 2026-12-06 to copy and optimize ProtoPromise code into the library instead of referencing the
NuGet package, and that runs on WSL2 Ubuntu count as Linux. This replaces D4's "wait for a Linux end-to-end run" in
[the 2026-12-02 results](protopromise-results-2026-12-02.md) with: adopt as internal code, measured on WSL2. Option D of
that page ("vendor as internal source, 239 files, not tried") is the chosen direction; this plan keeps the copy far
smaller than 239 files.

## 1. What the repository already has

Read before copying anything; most of the machinery already exists in the library.

| Already adopted | Where | What it means for the copy |
| --- | --- | --- |
| `PoolingAsyncValueTaskMethodBuilder` (BCL) on about 70 async methods | every package, for example `OutboxDispatcher.PublishAtAsync` (line 675), `RabbitMqOutboxPublisher.SendAsync` (547), `RabbitMqConfirmedChannel.SendAsync` (97) and `FinishSendAsync` (172), `NatsOutboxPublisher.SendAsync` (191), `RabbitMqAmqp10OutboxPublisher.PublishCoreAsync` (357), `KafkaOutboxPublisher.PublishWhenRoomAsync` (280) | This is the `Control` arm of P01, P03 and P04. Swapping the builder attribute on a method is a one-line change that keeps its `ValueTask` signature. |
| Hand-written `IValueTaskSource` waiters on `ManualResetValueTaskSourceCore` | `OutboxDispatcher.PublishWindow`, `OutboxPipeline.Drain`, `OutboxWakeRelay`, `RabbitMqConfirmedChannel` confirm waiter (also an `IThreadPoolWorkItem`), `KafkaDeliveryWaiter`, `KafkaDekafDeliveryWaiter` | The waits the publishers await are already pooled and allocation-free. Nothing from ProtoPromise's waiters, `Deferred` or completion sources is needed. |
| A ProtoPromise source adaptation, with its MIT notice | `Princz.Outbox.Benchmark/Benchmarks/Micro/PooledFifoAsyncLock.cs` and `Princz.Outbox.Benchmark/THIRD-PARTY-NOTICES.md` (v3.5.2, commit `a9ecd3067894465da36edebf008cd5c504230e82`) | The precedent for headers and notices. Use the same version and commit. The lock itself stays benchmark-only: D1 chose `SemaphoreSlim`, and P06/N26 show at most 34 ns per contended send. |
| `InternalsVisibleTo` from `Princz.Outbox` to every persistence and transport package | `Princz.Outbox/Global.cs` | An internal type in `Princz.Outbox` is reachable from all hot paths. No shared-source linking is needed. |
| `PackageBoundaryTests.EachPackage_DeclaresItsTypesInItsOwnNamespace` | `Princz.Outbox.Test` | It checks exported types only, so an internal copy in `Princz.Outbox` passes as it is. |
| `Microsoft.Extensions.ObjectPool` and `[ThreadStatic]` caches | `Princz.Outbox`, the Npgsql package, serializers | Usable for the copy's pool if ProtoPromise's own pool does not measure better. |
| The end-to-end pair `RabbitMQ.Client-confirmed-layers-p16` / `-promise-p16` | `benchmarks/Outbox.Comparisons/LayeredRabbitMqPublisher.cs` | The regression guard for the copy: add a third row beside them. |

## 2. Where the measured gain comes from

The evidence on 2026-12-02 points at two separate sources, and only the first one is understood:

1. **Allocation.** The BCL builder caches one box per thread and one per core, with no setting to change it. With 16
   or 64 publishes suspended from one thread, it misses and allocates 86 to 147 B per message (experiment e15, section
   4.3 of the results). ProtoPromise keeps one unbounded pool per type, so it allocates nothing.
2. **Instructions.** The promise arms retire 0.67 to 0.92 of `Control`'s instructions on both hosts. Which part of
   ProtoPromise saves them (the box, the continuation path, skipping the execution-context capture) is not known. The
   arm the library would need (`PromiseFlowingContext`) keeps less of the saving than the fastest arm.

The first source needs no `Promise` type at all: a `ValueTask` builder with a bigger pool fixes it. So the copy goes in
two stages, and the second one only happens if the first leaves most of the instruction saving behind.

## 3. Stage 1: a pooled `ValueTask` builder (the smallest copy)

**What:** an internal `AsyncMethodBuilder` for `ValueTask` and `ValueTask<T>`, a copy of the BCL
`PoolingAsyncValueTaskMethodBuilder` shape whose state-machine box is pooled the way ProtoPromise pools its promise
objects (a per-type stack behind a spin lock, from ProtoPromise's `InternalShared` pool code). Execution context always
flows, as in the BCL builder today, so `Activity.Current` and logger scopes keep working and there is no switch.

**Where:** `Princz.Outbox/Threading/` (internal, namespace `Princz.Outbox`), with a header naming the ProtoPromise files
it adapts and a `THIRD-PARTY-NOTICES.md` next to the `Princz.Outbox` project, packed into the NuGet package.

**Bound the pool.** ProtoPromise's pools never shrink (hazard in the results, option B). The copy caps each type's pool
(start at 256 boxes per type, a constant, no option), so a burst of thousands of suspended publishes cannot hold memory
for the life of the process.

**Measure before using it anywhere:** add a `PooledBox` arm to P01, P03 and P04, beside `Control`, `ControlAgain` and
`PromiseFlowingContext`. Passing on WSL2 means all of these:

- 0 B per operation at 16 and 64 in flight;
- instructions no higher than `Control` at 1 in flight, and at or below `PromiseFlowingContext` at 16 and 64;
- time no worse than `Control` at 1 in flight, beyond the A/A arm's spread.

**Then use it:** change the builder attribute on the per-message methods only (the table in section 1, row 1). No
signature changes, no public API change. Startup, batch and channel-replacement methods keep the BCL builder.

## 4. Stage 2, only if stage 1 is not enough: a minimal `async Promise`

Do this only if `PooledBox` passes the allocation gate but keeps less than half of `PromiseFlowingContext`'s
instruction saving at 16 in flight on WSL2.

- **Copy:** the `async Promise` and `Promise<T>` builders, the promise box, its pool, and awaiting `Task`, `ValueTask`
  and `Promise` from inside an `async Promise` method. Execution context flow hard-wired on.
- **Leave out:** `Promise.Config`, causality traces, progress, cancelation sources, `Deferred`, channels, `AsyncLock`,
  parallel and race combinators, Unity support.
- **Boundary:** a promise never leaves the library's own code. Public interfaces keep returning `ValueTask`, so the
  dispatcher-to-publisher boundary (`IOutboxPublisher.PublishAsync`) goes through a `ValueTask` bridge, as `-promise`
  does today with `AsValueTask()`. P03's `PromiseChannel` arm (only the inner layer a promise) prices that bridge.
- **Gate:** a `VendoredPromise` arm in P01, P03 and P04 with the stage 1 gates, plus beating `PooledBox` in instructions
  at 16 in flight.

## 5. End-to-end check

On WSL2, add a `RabbitMQ.Client-confirmed-pooledbox-p16` row (stage 1) beside `-layers-p16` in the publishers lane, and
compare them over five paired rounds. Section 4.3 of the results puts the time gain below 0.1% of a 92 µs publish, so
this run is a guard: messages per second must not drop beyond the A/A spread, and bytes per message should drop by
roughly the 86 to 147 B the micro run shows. The owner starts these runs.

## 6. Order of work

1. Owner: finish the Ubuntu first-start setup in WSL2, install the .NET 10 SDK, clone inside the Linux filesystem.
2. WSL2 baseline: P01, P03, P04 as they are (BDN rounds and `CounterRunner`), plus a `counters --filter P06` smoke run
   to see whether hardware counts work in WSL2.
3. Stage 1 code and the `PooledBox` arm (subagent), then the owner's WSL2 run of P01, P03, P04.
4. If it passes: switch the per-message methods' builder (subagent), full test suite, the end-to-end pair on WSL2.
5. Stage 2 only on the condition in section 4.
6. Remove the ProtoPromise package from both benchmark projects (D9). Keep `PooledFifoAsyncLock.cs` and its notice.
   Update the results page's D4 row and the release notes.

## 7. Not decided here

- The pool cap of 256 per type is a starting value; the P01 64-in-flight case should not reach it.
- Whether `Princz.Outbox.Persistence.*` methods also get the builder. The allocation gap only appears where many
  calls are suspended at once, which the persistence paths do not do; leave them on the BCL builder.
