# ProtoPromise adoption candidates (2026-12-09)

Which classes of [ProtoPromise](https://github.com/timcassell/ProtoPromise) 3.5.2 (MIT, the version
`Directory.Packages.props` references; source tag `v3.5.2`, commit `a9ecd306`) are worth copying into Princz.Outbox, and
what was copied. Branch `perf/protopromise-adoption-candidates`, based on `perf/net11-runtime-async` (`ab913e8`), because
the runtime-async switches this page builds with exist only there.

**Outcome.** One candidate shipped and one is ready but not wired in:

- **Shipped:** `OutboxNotifier` waits on `Threading/AsyncWakeEvent.cs`, adapted from ProtoPromise's
  `AsyncAutoResetEvent`, instead of a bounded `Channel<byte>` behind a pending flag. A warm worker wake allocated
  **97.7 to 98.0 B before and 0 to 1.7 B after** (whole process, `OutboxWorkerAllocationTests`, Release, this cloud VM).
  The notifier has no async method left, so it does not depend on how the compiler lowers async methods; it behaves the
  same with `runtime-async=on`.
- **Ready, not wired:** `Threading/LinkedPool.cs` (with `Threading/SpinLocker.cs`), adapted from ProtoPromise's
  `ValueLinkedStackSafe` and `ObjectPool`. It allocates no more than `BoxPool` or the publishers' `Lock` plus `Stack`, so
  only time can decide it, and this VM cannot decide time. Its only user is `AsyncWakeEvent`'s waiter pool.

Earlier ProtoPromise work this page builds on and does not repeat: the
[evaluation](protopromise-evaluation-2026-11-22.md), the [results and decisions D1 to D9](protopromise-results-2026-12-02.md),
the Stage 1 shared-pool builder ([review brief](protopromise-stage1-implementation-review-brief-2026-12-07.md)) and the
[.NET 11 runtime-async analysis](net11-runtime-async-analysis-2026-12-09.md), whose section 7 closes the builder track.

## 1. Candidates, ranked

Rank is the expected allocation gain per message on a hot path (the owner's first metric), then CPU per message, then
risk. "Survives runtime async" means the gain does not depend on a custom `[AsyncMethodBuilder]`, which Roslyn ignores
under `runtime-async=on` unless the method also carries `[RuntimeAsyncMethodGeneration(false)]`.

| # | ProtoPromise class | Outbox code it would replace | Expected gain | Risk | Survives runtime async | Verdict |
|---|---|---|---|---|---|---|
| 1 | `AsyncAutoResetEvent` (+ `AsyncEventPromise` waiters) | `OutboxNotifier` (bounded channel, pending flag, pooled async method), the worker's wait per wake | About 98 B per wake whole process; at 3,000 events/s a paced worker wakes up to once per commit. CPU: one async layer and the channel's lock gone | Low: same coalescing contract (section 2); 23 new test cases plus the existing notifier, worker and drain tests | Yes: no async method, no builder | **Shipped** |
| 2 | `ValueLinkedStackSafe`, `ObjectPool`, `SpinLocker` | `BoxPool` (its remarks name a lock-free upgrade if `Contended` shows); the waiter pools of Kafka, Dekaf and RabbitMQ 0.9.1 (`Lock` around `Stack<T>`) | 0 B (all arms allocate nothing warm). A few ns per rent and return, more under contention: undecided here | Low for new users; wiring into `BoxPool` loses its counters unless they are kept | Yes for the publishers' waiter pools; `BoxPool` serves only builder methods | **Implemented, not wired** (needs the Linux P09 run) |
| 3 | `AsyncLock` | RabbitMQ 0.9.1 send lock | Already evaluated: P06 and N26, decision D1 (`SemaphoreSlim(1, 1)` shipped; own lock "arm C" waits for the owner's Linux run) | | | **Not re-proposed**: no new evidence |
| 4 | `CancelationSource` / pooled `CancelationRef` registrations | `OutboxPhaseDeadline` | Already evaluated: P02, 3.1 to 8.9 times slower, decision D2 | | | **Not re-proposed** |
| 5 | `Promise`, `async Promise` builder, `AsValueTask` | Per-message async methods, public API | Already evaluated: D3, D4, D5; the Stage 1 shared-pool builder took the allocation gain, and the .NET 11 analysis (section 7) closes the builder track | | | **Not re-proposed** |
| 6 | `AsyncSemaphore` | `SemaphoreSlim` in Dekaf (`_alone`, `_starting`), RabbitMQ (`Replacing`), AMQP 1.0 (`Opening`, `_replacing`), `OutboxWriterLifetime.Operation` | None per message: every one is a reconnect, isolation or lifetime path. The writer's semaphore is per unit of work but uncontended (`WaitAsync` on a free `SemaphoreSlim` allocates nothing) | Medium (cancellation and disposal semantics differ) | Yes | Skip |
| 7 | `AsyncManualResetEvent`, `AsyncCountdownEvent` | `_drained`, `_quiet`, `_isolation` `TaskCompletionSource`s in the publishers | None per message: once per dispose or outage | Low | Yes | Skip |
| 8 | `Channel<T>` (ProtoPromise channels) | `OutboxNotifier` (covered by 1), `NpgsqlLaneOutboxStore` (obsolete in 0.1.1, deleted in 0.2.0) | None left after 1 | | | Skip |
| 9 | `Promise.All` / merge and race groups, `PromiseRetainer` | The dispatcher's `PublishWindow` | None: the window is already one reused `IValueTaskSource` counting its publishes | | | Skip |
| 10 | `AsyncReaderWriterLock`, `AsyncConditionVariable`, `AsyncMonitor`, `AsyncLazy`, `ParallelAsync` | AMQP 1.0's send gate (replaced by interlocked counts, N25); the Npgsql notifier's first-wait connect | None on a hot path | | | Skip |

Not a ProtoPromise item but on the same hot path: the AMQP 1.0 publisher's `pending.WaitAsync(ct)` per send (L4 of the
.NET 11 analysis, about 104 B per send as measured for Wolverine in N23). ProtoPromise has nothing for it: a pooled
waiter lost in N23 (312 B, 3.8 times slower).

## 2. What was implemented

All in `Princz.Outbox/Threading`, `internal`, with a header in each file listing the changes; notice and revision in
`Princz.Outbox/THIRD-PARTY-NOTICES.md`.

**`AsyncWakeEvent`** (from `AsyncAutoResetEvent.cs`, `AsyncAutoResetEventInternal.cs`, `AsyncSynchronizationPromisesInternal.cs`):

- `ValueTask` over a pooled `IValueTaskSource` built on `ManualResetValueTaskSourceCore`, BCL `CancellationToken`, a
  canceled wait throws `OperationCanceledException` carrying its token (ProtoPromise's `TryWaitAsync` resolves `false`).
  Continuations run asynchronously, never inside `Set`; the execution context flows (ProtoPromise flows it only when the
  process-wide switch is on, which the evaluation found one-way).
- **The signal stays taken until the woken waiter resumes** (state `Delivered`), so every `Set` between the hand-off and
  the resume coalesces into that wake. That is exactly what `OutboxNotifier`'s `_pending` flag did in front of the
  channel: a producer that skips a signal is covered by the store read the worker makes after it resumes. A plain
  auto-reset event (ProtoPromise's) resets at the hand-off, so a commit landing in that window would cost the worker a
  second, empty store read.
- Lock-free fast paths: a `Set` on a signaled or delivered event is one volatile read (the old flag's cost), a wait on a
  signaled event one compare-exchange. ProtoPromise takes its spin lock for both.
- A doubly linked waiter queue, so a canceled waiter leaves in O(1) (ProtoPromise walks a singly linked queue). The
  cancellation callback is registered outside the lock; whichever of signal and cancel removes the waiter from the queue
  wins, and the waiter's `GetResult` disposes the registration (waiting for a running callback) before the waiter goes
  back to its pool.
- `System.Threading.Lock` for the queue instead of `SpinLocker`: the holder can be preempted and nothing completes under it.
- Waiters pooled per event in a bounded `LinkedPool` (16) instead of ProtoPromise's unbounded process-wide pool, which the
  evaluation listed as a hazard (pools that never shrink).
- No synchronization-context option, no synchronous `Wait`, no debug finalizer or causality tracing.

**`LinkedPool<T>`** (from `ValueLinkedStackSafe` and `ObjectPool`) and **`SpinLocker`**: links threaded through the items
(a `LinkedPoolNode<T>` base class, so access is a field load, not an interface call), bounded capacity, a pooled flag so
a second return of a pooled item throws in Release too (ProtoPromise checks only in its debug build), the empty check
before the lock, a test-and-test-and-set spin that never sleeps a full millisecond.

**Wiring.** `OutboxNotifier` is now three lines over `AsyncWakeEvent`; `NpgsqlOutboxNotifier` and
`NpgsqlWalOutboxNotifier` use it for their local wake and inherit the change. Its public surface is unchanged. One
behaviour to know, unchanged from before: a woken wait that is never awaited keeps every later signal skipped (before,
the pending flag stayed set the same way). `LinkedPool` is not wired into `BoxPool` or the publishers.

## 3. Results

### Tests

New: `LinkedPoolTests` (6 tests, 7 cases: LIFO, capacity, double return, a contention stress that fails on any item held twice),
`AsyncWakeEventTests` (14: coalescing before and during hand-off, FIFO, no inline continuation, already-canceled and
canceled-while-waiting tokens, a 20,000-round cancel-against-signal race that checks the signal is neither lost nor
doubled, four producers by 20,000 signals without a lost wake, pooled waiter reuse and stale-token rejection, execution
context flow, 0 B per suspended wait with a cancelable token), and two `OutboxNotifierTests` (0 B per suspended wait with
the stopping token; a host-canceled wait throws its token and a later signal still wakes). Each was watched failing first:
against stubs, and the notifier's allocation test against the old notifier (527,904 B over 1,000 waits on the calling
thread). `OutboxWorkerAllocationTests.WarmWakeAndDrain` now bounds a warm wake at 16 B instead of 128 B.

### Allocation (decided)

| Measurement | Before (channel) | After (`AsyncWakeEvent`) | ProtoPromise original |
|---|---:|---:|---:|
| Warm worker wake, whole process, 5 cases of `WarmWakeAndDrain` | 97.7 to 98.0 B | 0.0 to 1.7 B | |
| P08 `Remote` (idle worker woken from the thread pool), BDN Short | 100 B | 3 B | 4 B |
| P08 `Pending` (wake already signaled) | 1 B | 1 B | 1 B |
| P09 rent and return, 1 and 4 threads | 0 B (`BoxPool`, `Lock`+`Stack`) | 0 B | not reachable (internal) |

BDN 0.15.8, .NET 10.0.16, workstation concurrent GC, Ubuntu 24.04 cloud VM with 4 cores. The 1 to 4 B are BDN's
per-operation noise floor of `OperationsPerInvoke` 64 (an async `Task` per invocation), present in every arm.

### Time (not decided here)

This VM is shared and noisy; its A/A arms moved up to 23% in the Short runs, so no timing is quoted as a result. The
open time questions are: P08 `Remote` (the wake latency of an idle worker, where the old notifier hopped once inside its
own async method), P08 `Pending`, and P09 at 4 and 16 threads (16 needs 17 cores to be judged).

### Builds

Release builds of `Princz.Outbox.sln`, all with 0 errors and no warning from a changed file: default (net10.0),
`-p:OutboxTargetFramework=net11.0 -p:OutboxRuntimeAsync=keepPooled`, and `-p:OutboxTargetFramework=net11.0
-p:OutboxRuntimeAsync=all`. The new tests and the notifier, worker and drain tests pass on net10.0 and on net11.0
`keepPooled` (87 of 87, three runs) and `all` (86 of 87: `DefaultSaveAndReadNext_ReusesItsBox_WhenTheSaveSuspends`
allocates 288 B under `all` with the old notifier as well; it is one of the allocation-budget tests the .NET 11 analysis
says fail under runtime async everywhere). That test also failed once in four runs of the same set under `keepPooled`
(440 B) and passed alone and in the three reruns; it does not touch the notifier.

Full `Princz.Outbox.Test` suite, net10.0 Release, Docker up: **1,631 of 1,639 passed**. The 8 failures, none in code this
branch touches: four NATS tests (this VM cannot pull `nats:2.15.3-alpine`); two `OutboxSchemaScriptTests` (they look
for `outbox.sql` above the test output, which the out-of-tree `--artifacts-path` used here moves away);
`OutboxMessageBatchTests.CopyFrom_Warm_AllocatesOnlyTheBatchObject` (72 B, fails the same with the old notifier, so it
predates this branch); and `OutboxPartitioningTests.TwoStoresPurgingAtOnce` (a Postgres syntax error in
`OutboxPartitioning.GuardAsync`, which passed when rerun alone).

## 4. Similar libraries and authors

A survey of comparable async, synchronization and pooling code, for later candidates. The repositories marked
"checked" were found again on 2026-12-09; the rest is from knowledge and should be re-read before anything is copied.

| Library (author) | What it has | Relevance here |
|---|---|---|
| [UniTask](https://github.com/Cysharp/UniTask) (Cysharp, Yoshifumi Kawai), checked | `TaskPool<T>`: a bounded, per-type pool linked through its nodes behind an interlocked gate; `AutoResetUniTaskCompletionSource`; pooled `WhenAll` promises; its own `Channel` | The same design as `LinkedPool` (bounded and intrusive), which supports the choice. Built for Unity's player loop; copy designs, not code |
| ValueTaskSupplement (Cysharp) | Allocation-light `WhenAll`/`WhenAny` over `ValueTask` | Already measured: the `WhenAny` arm of N23 lost |
| Cysharp ZString, MemoryPack, Ulid | Struct string builder, serializer, ULID | MemoryPack and a ULID are in the repository; ZString is not on a hot path |
| [Pipelines.Sockets.Unofficial](https://github.com/mgravell/Pipelines.Sockets.Unofficial) (Marc Gravell), checked | `MutexSlim`: an async mutex whose pending waits come from slab-pooled tokens (`AsyncDirectPendingLockSlab`), used by StackExchange.Redis | A reference arm for N26 next to `Own` and `Semaphore`, if the owner's Linux run leaves the send lock open. MIT |
| DotNext.Threading (Roman Sakno) | `AsyncExclusiveLock`, `AsyncAutoResetEvent`, `AsyncReaderWriterLock`, pooled `ValueTask` waiters | Already the baseline in N25, N26 and P06; removed from the transports by D1 |
| Nito.AsyncEx (Stephen Cleary) | `AsyncAutoResetEvent`, `AsyncLock`, `AsyncCountdownEvent` on `TaskCompletionSource` | A `Task` per wait: more allocation than the shipped code; nothing to adopt |
| Microsoft.VisualStudio.Threading | `AsyncAutoResetEvent`, `AsyncSemaphore`, `AsyncQueue`, `JoinableTaskFactory` | `Task`-based and built for UI-thread deadlock avoidance; not for per-message paths |
| dotnet/runtime | `ManualResetValueTaskSourceCore`, `PoolingAsyncValueTaskMethodBuilder`, `Channel`'s `AsyncOperation` | The shared-pool builder is adapted from it; `AsyncOperation` reuses its singleton only for reads that cannot be canceled, which is where the old notifier's 98 B came from |
| xoofx (Alexandre Mutel): Ultra, Varena, XenoAtom.* | A sampling profiler for .NET on Linux; memory arenas | No async primitives found. Ultra is already the profiler of decision D8 for the Linux runs |
| VSadov NonBlocking, Disruptor-net, AsyncKeyedLock | Lock-free dictionary, ring buffer, per-key locks | No matching hot path in the library |
| "MDAV" | Not identified (Marc Gravell's `mgravell` or David Fowler's `davidfowl` are possible readings) | Owner to say which author was meant |

## 5. On the Linux benchmark host

Owner decisions D6 and C8 apply: the Linux host decides time, and runs use server GC. From the repository root, on this
branch:

```bash
dotnet build Princz.Outbox.Benchmark -c Release -p:RunAnalyzers=false -v minimal
# Ten rounds of P08 and P09 in the micro runner's schedule (one launch per case and round), then micro.py's verdicts.
# P09 is CONTENDED by Threads: its 4-thread case is judged only with at least 5 cores.
OUTBOX_MICRO_ROUNDS=10 dotnet run -c Release --no-build --project Princz.Outbox.Benchmark -- \
  --filter '*.P08_*' '*.P09_*' --launchCount 1 --warmupCount 8 --iterationCount 16 --iterationTime 200 \
  --noOverheadEvaluation --buildTimeout 600 --artifacts results/pp-adoption > results/pp-adoption.log 2>&1
python3 benchmarks/Outbox.Micro/micro.py report results/pp-adoption results/pp-adoption-report.md --host-class dedicated
# The same with server GC, as production runs.
OUTBOX_MICRO_ROUNDS=10 dotnet run -c Release --no-build --project Princz.Outbox.Benchmark -- \
  --filter '*.P08_*' '*.P09_*' --launchCount 1 --warmupCount 8 --iterationCount 16 --iterationTime 200 \
  --noOverheadEvaluation --envVars DOTNET_gcServer:1 --buildTimeout 600 --artifacts results/pp-adoption-servergc \
  > results/pp-adoption-servergc.log 2>&1
python3 benchmarks/Outbox.Micro/micro.py report results/pp-adoption-servergc results/pp-adoption-servergc-report.md --host-class dedicated
```

For P09 at 16 threads, add `16` to `P09_IntrusivePool.Threads` on a host with at least 17 physical cores. End to end, the
change shows only where the worker idles between commits: run lane B of `benchmarks/net11-runtime-async/matrix.py`
(paced, `--offered-rate` below capacity) once on `ab913e8` and once on this branch, both `n10-shared`, and compare
`allocatedBytesPerMessage` and the worker's CPU per message. The expected allocation gain per message is about 98 B
times the wakes per message, so it is largest at low and medium rates.

## 6. Open questions for the owner

1. Keep the notifier change on its allocation result (98 B per wake to about 0), with time to be checked on Linux, or
   hold it until the P08 `Remote` and lane B runs? **Answered 2026-12-09: keep it.** P08 `Remote` and lane B on Linux
   check the wake latency only.
2. Wire `LinkedPool` into `BoxPool` and the three publishers' waiter pools if P09 shows it faster at 4 threads on Linux?
   `BoxPool` would keep its counters, which costs part of the gain.
3. Add Marc Gravell's `MutexSlim` as a reference arm of N26 next to `Own`?
4. Which author did "MDAV" mean?
5. Two failures predate this branch and are left alone: `test_micro.py` reports a micro class `N28` with no item in
   `micro.py`; the allocation-budget tests under `OutboxRuntimeAsync=all`; and `CopyFrom_Warm_AllocatesOnlyTheBatchObject`
   (72 B on net10.0). `TwoStoresPurgingAtOnce` failed once with a Postgres syntax error near a number in the partition
   guard and passed alone; worth a look.
