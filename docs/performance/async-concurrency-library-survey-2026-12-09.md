# Survey: high-performance .NET async, synchronization and concurrency libraries (2026-12-09)

Status: research only. Nothing here is measured, adopted or committed to code. Every allocation and CPU figure
marked "estimate" is unmeasured. Figures marked with an N, B or P item come from this repo's earlier
measurements. This noisy VM cannot decide a benchmark gate; the quiet Linux host does (owner decision D6).

## 1. Scope and method

Question: which outside libraries, or patterns from their authors, could cut bytes per message (first priority)
or CPU microseconds per message (second priority) on the Outbox hot paths, and still keep their effect when
.NET 11 runtime async is on.

Method:

- Five research sweeps: authors Cysharp/neuecc and xoofx; runtime and performance authors (Toub, Sadov,
  Gravell, Cleary, Sakno, Fowler and others); async primitive libraries; lock-free and concurrency structures;
  and a gap map that read every sync, signal and allocation site in the `Princz.Outbox*` hot paths.
- Each candidate repository was shallow-cloned (scratch clones under
  `/tmp/claude-0/s/722522520091/scratchpad/survey/`) to check its LICENSE, last commit, target frameworks and
  the cited types and line numbers.
- Each candidate was then checked by an adversarial verifier against both the upstream source and this repo.
  Corrections are applied below. Claims the verifier refuted are listed in [Appendix A](#appendix-a-refuted-or-corrected-claims).
- Duplicates across sweeps are merged (for example the AMQP 1.0 `WaitAsync` waiter came from three sweeps).

Baseline facts that frame the whole survey:

- Whole-process allocation is 29-35 KB/msg, and the async builder accounts for only 1-3% of it
  ([net11-runtime-async-analysis-2026-12-09.md](net11-runtime-async-analysis-2026-12-09.md):114). New async
  primitives cannot move that number much; transport driver costs can.
- The hot paths already use the patterns these libraries are known for: `PublishWindow`
  (`OutboxDispatcher.cs:495`) is a reused `IValueTaskSource` with pooled entries; RabbitMQ confirms use a
  power-of-two ring of pooled `ConfirmWaiter`s indexed by sequence (`RabbitMqConfirmedChannel.cs:208-228`);
  Kafka and Dekaf use pooled delivery waiters with `ct.UnsafeRegister`; `OutboxPhaseDeadline` reuses its
  `CancellationTokenSource` with `TryReset`; `OutboxWakeRelay` is a reused source; `OutboxNotifier` skips the
  channel lock with a `_pending` flag.
- Runtime async on .NET 11 added +400-560 B/msg on the publishers, so the `[RuntimeAsyncMethodGeneration(false)]`
  opt-outs stay. A candidate is "runtime-async safe" when its gain does not depend on a custom
  `[AsyncMethodBuilder]`: hand-written `IValueTaskSource`s, synchronous structures and driver-side changes are;
  pooling method builders (PooledAwait, UniTask's builder) are not.

## 2. Ranked adoption table

Ranked by expected bytes per message first, then CPU, then risk. "Pattern" means re-implement in this repo; no
package dependency is proposed for any item.

| Rank | Library / type | Author | License | Outbox target | Expected effect | Runtime-async safe | Effort | Risk |
|---|---|---|---|---|---|---|---|---|
| 1 | AMQPNetLite `IBufferManager` / `BufferManager`, set on the `ConnectionFactory` that RabbitMQ.AMQP.Client builds (upstream PR) | Azure/amqpnetlite (Microsoft); rabbitmq/rabbitmq-amqp-dotnet-client | Apache-2.0; client Apache-2.0 / MPL-2.0 dual | `Princz.Outbox.Transport.RabbitMqAmqp10/.../RabbitMqAmqp10OutboxPublisher.cs` connect delegate and `Send` (573-589); upstream `AmqpConnection.cs:453-464` | Estimate -0.8 to -0.9 KB/msg at 512 B (encode buffer is 40 + 64 per section + body + 8). At 51,200 B the buffer is 95.6% of the publisher's bytes (B12a): about -51 KB/msg and no LOH churn, only if `maxBufferSize` covers it. A `RefCountedByteBuffer` wrapper per send remains | Yes (synchronous driver code) | M (about 20-line upstream PR, one line here) | Medium: needs upstream acceptance or a fork; buffer lifetime under reconnect and abandoned sends |
| 2 | Pooled reply waiter for NATS JetStream publish: either an Outbox-side shared-inbox `NatsSubBase` subclass (AlterNats design) or an upstream pooled `ReplyTask` | Cysharp/neuecc (AlterNats design); nats-io (nats.net) | AlterNats MIT; nats.net Apache-2.0 | `Princz.Outbox.Transport.Nats/.../NatsOutboxPublisher.cs` `SendAsync` (198, call at 216-218), `PublishBatchAsync` (132), `NatsPubAckReader.cs` | Estimate -0.6 to -1.0 KB/msg of the 1.3 KB/msg that B12b attributes to `RequestAsync`; one timer arm/disarm less per message. Outbox-side version also takes `SendAsync` off the async builder | Yes | M (upstream) / M-L (Outbox side) | Medium: late acks need unique ids; 503 no-responders; reconnect must fail in-flight waiters; tracing `Activity` lost; low-level API may change |
| 3 | Pooled waiter in place of `Task<T>.WaitAsync(ct)` on AMQP 1.0 (Toub pattern; DotNext `ManualResetCompletionSource` and the repo's own `KafkaDeliveryWaiter` as references) | Stephen Toub (pattern); Roman Sakno / .NET Foundation (DotNext) | MIT (references only) | `RabbitMqAmqp10OutboxPublisher.cs:425` `await pending.WaitAsync(ct)`; abandoned-send accounting at 420-438 | About -104 B/msg (N23 `WaitAsync` cost, 192 B vs 88 B row). A further estimated -250 to -350 B/msg (client closure, delegate, TCS, two result objects) needs access to the private `SenderLink` | Yes | S for the -104 B part; L for the full version | Medium: cancel vs completion race; waiter must not return to the pool before an abandoned send completes |
| 4 | Coalesced cancellation: one registration per batch token instead of one per message (Kestrel `Heartbeat` / `TimeoutControl` pattern) | Microsoft (aspnetcore) | MIT (pattern) | `KafkaDelivery.cs:59`, `KafkaDekafDelivery.cs:146`, `RabbitMqConfirmedChannel.cs:496`; composes with rank 3 on AMQP 1.0 | 0 B/msg; estimate 30-80 ns/msg CPU, mostly lower contention on the shared CTS registration lock at PublishParallelism 16 | Yes | M | Medium: a waiter armed after the token fired must re-check `IsCancellationRequested`; fallback for non-batch tokens (`PublishAloneAsync`) |
| 5 | Non-async single-waiter source for `OutboxNotifier.WaitAsync` (runtime `StreamBuffer` `ResettableValueTaskSource`; CryptoHives `AsyncAutoResetEvent`; DotNext `ValueTaskPool`) | Microsoft (runtime); The Keepers of the CryptoHives; Sakno | MIT; MIT OR Apache-2.0; MIT | `Princz.Outbox/Outbox/BackgroundService/OutboxNotifier.cs`; inherited by `NpgsqlOutboxNotifier.cs:83`, `NpgsqlWalOutboxNotifier.cs:88` | Removes one `BlockedReadAsyncOperation<byte>` per blocking wake (estimate 110-150 B per wake), because Channels never pools cancellable reads (`BoundedChannel.cs:184`, `AsyncOperation.cs:119`). Per wake, not per message; amortized over a batch, so small B/msg | Yes; removes one `RuntimeAsyncMethodGeneration` site | S | Low-medium: lost-wake ordering, cancel vs signal race |
| 6 | `OwnSendLock` (option C) as the RabbitMQ 0.9.1 send lock | Own code; cross-checks: CryptoHives `AsyncLock`, Gravell `MutexSlim`, MDA2AV `TurnWaiter` | Own | `RabbitMqConfirmedChannel.cs:39/102/131`, `RabbitMqOutboxPublisher.cs` `SendRunAsync` (414) | Removes about 376 B per contended acquire (N26 `Hold=Yield`) / about 83 B (P06); 0 B uncontended either way | Yes | S (code exists) | Low-medium; gated on B15 |
| 7 | Lock-free 3-state signal in `PublishWindow` (Kestrel `IOQueue` `_doingWork` flag; DotNext `AsyncAutoResetEventSlim`; Orleans `SingleWaiterAutoResetEvent`) | Microsoft; Sakno; Orleans team | MIT (copy with notice; all types internal) | `OutboxDispatcher.cs:647-673` `WaitAsync` / `OnPublishFinished` | 0 B; estimate 10-25 ns/msg CPU, more under completer contention | Yes | S | Medium: lost-wake bugs; needs a 16-completer stress test |
| 8 | CAS-gated intrusive free list for per-message waiter rent/return (UniTask `TaskPool<T>`, nats.net `ObjectPool<T>`; alternative BitFaster `MpmcBoundedBuffer`) | Cysharp/neuecc; nats-io; Alex Peck | MIT; Apache-2.0; MIT | `KafkaOutboxPublisher.cs:487-499`, `KafkaDekafOutboxPublisher.cs:576-601`, `RabbitMqConfirmedChannel.cs:263`, `Threading/BoxPool.cs` | 0 B steady state, can allocate when the gate is contended; estimate 10-40 ns/msg CPU under contention, about nothing uncontended | Yes | S | Low-medium; must beat M12 (a capped Dekaf pool measured 1.258x slower) |
| 9 | CryptoHives.Foundation.Threading `AsyncLock` as a third-party arm in N26 | The Keepers of the CryptoHives | MIT OR Apache-2.0 | Benchmark project only | Not expected to beat `OwnSendLock`; comparison value only | Yes | S | Low as a benchmark arm; medium as a dependency (pre-1.0) |

## 3. Per-author findings

### Cysharp / Yoshifumi Kawai (neuecc)

- **AlterNats** ([repo](https://github.com/Cysharp/AlterNats), MIT, unmaintained since 2023-07-17; its README
  points to nats.net v2). Worth taking: the request/response design (`RequestResponseManager`,
  `AsyncCommandBase<TSelf,TResponse>`, `CancellationTimerPool`): one wildcard inbox per connection, pooled
  `IValueTaskSource` waiters keyed by request id, pooled timeout sources. This is rank 2.
- **UniTask `TaskPool<T>`** ([TaskPool.cs](https://github.com/Cysharp/UniTask/blob/master/src/UniTask/Assets/Plugins/UniTask/Runtime/TaskPool.cs),
  MIT, last commit 2026-10-06; node interface `ITaskPoolNode<T>`, default `MaxPoolSize` is `int.MaxValue`, so a
  cap must be added). The same code is nats.net `Internal/ObjectPool.cs` (`IObjectPoolNode<T>`). Rank 8, as a
  pattern. UniTask itself (struct `UniTask`, Unity-first, builder-based pooling) is not usable.
- **MessagePipe `AsyncHandlerWhenAll<T>`** (MIT): the same idea as `PublishWindow`, which already does it with
  pooled entries. Confirms the current design; no change.
- **ValueTaskSupplement**: already rejected (N23). **ZLogger, ZString, MemoryPack, R3, Ulid, MagicOnion,
  ObservableCollections, ZLinq**: no hot-path match (see section 6).

### xoofx (Alexandre Mutel)

No async, pooling, lock or channel primitive in his repositories (markdig, Tomlyn, Zio, SharpYaml, TurboXml,
Blake3.NET, CppAst, XenoAtom.*). XenoAtom.Collections/Allocators/Logging are BSD-2-Clause but map to no hot site
(checked only on NuGet). The one useful item is tooling: [ultra](https://github.com/xoofx/ultra) (BSD-2-Clause),
a sampling profiler with GC allocation ticks, as an extra way to profile CPU µs/msg on the Linux host.

### Vladimir Sadov (VSadov)

- **NonBlocking** ([repo](https://github.com/VSadov/NonBlocking), MIT; repo active 2026-12-02, last NuGet 2.1.2
  in 2023): its gain is on concurrent writes. The Outbox `ConcurrentDictionary` fields (`_topics`,
  `_routingKeys`, `_subjects`, `_linksByType`, `_deliveryDelays`) are read-mostly, and BCL reads are already
  lock-free and allocation-free. `Counter32/64` do not fit decrement-then-test-zero counters (`_active`,
  `_inFlight`). Not adopted.
- **Runtime async**: the .NET 11 docs say continuations are "reused more aggressively"
  ([What's new](https://learn.microsoft.com/en-us/dotnet/core/whats-new/dotnet-11/runtime)), but the repo measured
  +400-560 B/msg on publishers. No public plan to pool runtime-async continuations across calls was found. Keep
  the opt-outs.

### Marc Gravell (mgravell)

- **StackExchange.Redis `AwaitableMutex.net.cs`** wraps a plain `SemaphoreSlim(1,1)` on modern .NET ("Good
  enough is"); the hand-written mutex survives only in `AwaitableMutex.netfx.cs`. This supports D1 (ship
  `SemaphoreSlim`, measure option C on Linux).
- **Pipelines.Sockets.Unofficial `MutexSlim`** ([Threading](https://github.com/mgravell/Pipelines.Sockets.Unofficial/tree/main/src/Pipelines.Sockets.Unofficial/Threading),
  MIT, last commit 2026-05-22): by default it allocates an `AsyncTaskPendingLockToken` (a TCS subclass) per
  contended waiter. The 128-entry slab is used only with `WaitOptions.DisableAsyncContext`, gives up
  ExecutionContext flow, and still allocates a new slab plus `State[128]` every 128 waits. Design cross-check
  only; `OwnSendLock` is already 0 B.
- **PooledAwait** (last commit 2020): a pooling builder, superseded by the shipped
  `SharedPoolValueTaskMethodBuilder` and ignored by runtime async. **`ResultBox`/`TaskResultBox`** (TCS subclass
  fused with the box): saves one object per op, but the Outbox waiters already allocate 0 B.

### Stephen Toub

Patterns, not packages. Two are worth taking: the pooled `IValueTaskSource` that waits on a foreign `Task`
through a cached `Action` (`ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted`) plus `ct.UnsafeRegister`
(rank 3), and the single-waiter `ResettableValueTaskSource` in
[StreamBuffer.cs](https://github.com/dotnet/runtime/blob/main/src/libraries/Common/src/System/Net/StreamBuffer.cs)
(lines 285-352; rank 5). Background: [Async ValueTask pooling in .NET 5](https://devblogs.microsoft.com/dotnet/async-valuetask-pooling-in-net-5).
The Channels source confirms that cancellable `ReadAsync`/`WaitToReadAsync` on a bounded channel never use the
pooled `_readerSingleton` (`BoundedChannel.cs:173/184/220`).

### Stephen Cleary

**Nito.AsyncEx** (MIT, last commit 2021-09-25, netstandard1.3/2.0/net461): every waiter is a
`TaskCompletionSource` (`AsyncWaitQueue.cs`), so it allocates more than `SemaphoreSlim`. Nothing to take.

### Roman Sakno / DotNext

[dotnet/dotNext](https://github.com/dotnet/dotNext) (MIT, 6.16.0 on 2026-12-06, DotNext.Threading targets
net10.0 only). `AsyncExclusiveLock` was already replaced by `SemaphoreSlim` (D1, K3). Worth reading as reference
code, not as a dependency (re-adding DotNext.Threading would reverse a deliberate removal):

- `ManualResetCompletionSource` (+ `.Cancellation`, `.Timer` partials), internal
  `CancelableValueTaskCompletionSource` for the race handling in rank 3. DotNext has no public type that waits on
  a foreign `Task` with cancellation.
- Internal `ValueTaskPool<T>`: intrusive free list through `node.Next`, allocates only when empty (rank 5, 8).
- Internal `AsyncAutoResetEventSlim` (49 lines, in DotNext.Net.Cluster; no `CancellationToken`): rank 7.
- `AsyncParkingLot` (added 2026-10-26; caller-owned state, striped wait queues): interesting, no current target.
- `AsyncCorrelationSource`, `AsyncTrigger`, `AsyncCountdownEvent`, `CancellationTokenMultiplexer`: no gain; the
  RabbitMQ sequence ring beats a hashed correlation source, and `OutboxPhaseDeadline` already pools its CTS.

### BitFaster (Alex Peck)

[BitFaster.Caching](https://github.com/bitfaster/BitFaster.Caching) (MIT, 2.6.1, last commit 2026-12-08):
`MpmcBoundedBuffer<T>` (padded head/tail ring returning `Full`/`Empty`/`Contended`) is an alternative for rank 8.
Only the MPMC variant fits: rents run concurrently from parallel publish calls. Striped `Counter` does not fit the
exact-zero drain counters.

### Disruptor-net (Olivier Coanet / Deheurles)

Apache-2.0; 7.0.0 in rc2 since 2026-04-11, last stable 6.0.1. The Outbox already has the Disruptor shape where
it matters (the RabbitMQ sequence-indexed waiter ring), and `AsyncWaitStrategy`'s reused waiter is the
`PublishWindow` pattern. `SignalAllWhenBlocking` takes a lock and walks a list per publish, worse than the
notifier's flag. Busy-spin and yielding strategies cost CPU on shared production cores. Nothing to take.

### Garnet / FASTER (Microsoft)

[microsoft/garnet](https://github.com/microsoft/garnet) (MIT, active). `LightEpoch` protects lock-free readers of
a shared mutable index; the Outbox has none (batches have one owner, payload slabs are ref-counted).
`TsavoriteLog` duplicates PostgreSQL's role. `SingleWriterMultiReaderLock`, `ReadOptimizedLock`,
`LightConcurrentStack` are synchronous spin locks; `WaiterQueue` allocates a TCS on the slow path. Nothing to take.

### MDA2AV (Diogo Martins)

"MDAV" read as GitHub user MDA2AV; no exact match was found. [zerg / ioxide](https://github.com/MDA2AV/zerg)
(MIT, active 2026-12-08, net10/net11, Linux 6.1+ io_uring, experimental). `ioxide.http2` `TurnWaiter` (intrusive
`IValueTaskSource<FlushResult>` waiter list) is a cross-check for `OwnSendLock`. `ioxide.pg` is reactor-bound and
cannot replace Npgsql for the row-lock dispatcher. Unhinged and Wired.IO are HTTP servers.

### Others

- **dotnet/aspnetcore (Kestrel)**: `Heartbeat`/`TimeoutControl` (rank 4) and `IOQueue` `_doingWork` flag
  (rank 7), MIT, internal, pattern only. `IOQueue` as a wake-relay replacement saves work per wake burst only
  (about 1 NOTIFY per 20 commits, e13), so not adopted for the wake path.
- **CryptoHives.Foundation.Threading** ([repo](https://github.com/CryptoHives/Foundation), MIT OR Apache-2.0,
  0.7.79, pre-1.0, references Microsoft.Extensions.ObjectPool, TFMs net462 through net11.0). Pooled
  `AsyncLock`/`AsyncSemaphore`/`AsyncAutoResetEvent` with a preallocated local waiter. Contended waits are
  allocation-free on .NET 6+, but a finite timeout allocates a timer and the timeout overload a CTS. Reference for
  ranks 5 and 9; its CHT009 analyzer (SemaphoreSlim(1,1) as async lock) is noted.
- **Orleans** (`SingleWaiterAutoResetEvent`, 118 lines, internal, MIT): reference for rank 7. `BatchWorker`
  allocates a Task, Unwrap and ContinueWith per cycle: worse than `OutboxWakeRelay`.
- **Microsoft.VisualStudio.Threading** (MIT, active): allocates a TCS per waiter. No.
- **David Fowler** (BedrockFramework, AspNetCoreDiagnosticScenarios): guidance the code already follows.
- **Akka.NET, Aeron.NET/Agrona, AsyncKeyedLock, Open.ChannelExtensions, Collections.Pooled,
  CommunityToolkit.HighPerformance, RecyclableMemoryStream, Microsoft.Extensions.ObjectPool**: see section 6.
- **Blog and tool authors** (Egor Bogatov, Andrey Akinshin, Sergey Teplyakov, Kevin Gosse, Nick Craver): no
  primitive for this use. ErrorProne.NET's analyzers do not check `AsyncMethodBuilder` /
  `RuntimeAsyncMethodGeneration` pairing; keep the planned L2 reflection test.

## 4. What outbox competitors do

Inspected at HEAD on 2026-12-09 or the dates given:

| Competitor | Dispatch primitive | Compared with Outbox |
|---|---|---|
| MassTransit `BusOutboxDeliveryService` (2026-10-09) | Sequential sends per locked outbox, Task-based waits | No better primitive |
| DotNetCore.CAP `Dispatcher` (2026-12-02) | Bounded `Channel<MediumMessage>` (ProcessorCount*500, `FullMode.Wait`) drained by `Task.Run` workers | Allocates more per message; no pooled waiters |
| Wolverine `DurableSendingAgent` (2026-12-09) | JasperFx.Blocks `RetryBlock`, `SemaphoreSlim` queue lock, batched deletes | Batched delete matched by `ClaimWithSave`; `NoToken` skip already taken (N23) |
| Brighter `OutboxProducerMediator` (2026-12-07) | `SemaphoreSlim`-guarded `Task.Run` background clear | No better primitive |
| NServiceBus (2026-12-09) | Dispatch inline after the handler | Different model |
| Rebus | Outbox not in rebus-org/Rebus core | Not inspected |

None uses a primitive more advanced than what the Outbox ships. The remaining gaps are in the transport drivers
(ranks 1-3), which competitors share.

## 5. Top five to prototype next

Common rules for all five: one BenchmarkDotNet micro per change in `Princz.Outbox.Benchmark/Benchmarks/Micro/`
with `[MemoryDiagnoser]`, the current code as `Baseline = true`, and the new arm beside it; then the matching e2e
publishers lane. The Linux host reports bytes/msg and CPU µs/msg with the A/A spread, and the change is kept only
if bytes/msg falls outside that spread without a CPU regression. Correctness tests go in `Princz.Outbox.Test`.
The VM only proves the harness runs.

### 5.1 AMQP 1.0 pooled encode buffer (rank 1)

- Upstream: PR to rabbitmq/rabbitmq-amqp-dotnet-client adding a buffer-manager setting (for example on
  `ConnectionSettings`) that `AmqpConnection` passes to `ConnectionFactory.BufferManager`. Prototype locally
  first against a fork or a patched package in the benchmark project.
- Files: `Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/AmqpBufferManager.cs` (adapter over
  `ArrayPool<byte>.Shared` or AMQPNetLite's `BufferManager` with bounded `maxMemorySize` and `maxBufferSize` at
  least 51,200 B plus overhead); one line in the publisher's connect delegate.
- Tests: reconnect while sends are in flight; abandoned sends (`MaxAbandonedSends`) followed by pool reuse, with
  payload checksums on the consumer side to catch use-after-return; large payload above `maxBufferSize`.
- BDN: extend `Amqp10InteropBenchmark.cs` with `BufferManager = None | Pooled` at payloads 512 B, 4 KB, 51,200 B.
- Linux host: bytes/msg at the three sizes (expect -0.8 to -0.9 KB at 512 B, about -51 KB at 51,200 B), gen0/gen2
  and LOH counts, CPU µs/msg.

### 5.2 NATS pooled reply waiter (rank 2)

- Baseline is the 3.x default `RequestReplyMode.Direct`, which is already a shared-inbox design; the per-request
  cost is `ReplyTask<T>`, `Lock`, TCS and Task, `Task.WaitAsync(timeout, ct)` with its timer, a dictionary node,
  a subject string and two state machines.
- Two arms. (a) Upstream PR: `ReplyTask` as a pooled `IValueTaskSource<NatsMsg<T>>` + `IObjectPoolNode`, versioned
  so a late reply cannot complete a recycled task. (b) Outbox side: `Princz.Outbox.Transport.Nats/Outbox/NatsPubAckInbox.cs`
  (a `NatsSubBase` subclass registered with `AddSubAsync`, parsing the id from the subject tail and completing a
  pooled waiter) and `NatsPubAckWaiter.cs`; `SendAsync` becomes non-async and publishes with `PublishAsync(...,
  replyTo)`. `IsHeader503` is internal, so parse the 503 status header directly or rely on the sub's
  `ThrowIfNoResponders`.
- Tests: late ack after timeout does not complete a reused waiter; no-responders maps to the same result as
  today; reconnect fails in-flight waiters as disconnected; concurrent 64 in flight.
- BDN: `NatsInteropBenchmark.cs` with `Reply = RequestAsync | PooledInbox`.
- Linux host: bytes/msg against the 1.3 KB B12b figure, CPU µs/msg, TimerQueue contention (dotnet-counters
  `timer-count`), runtime-async on and off.

### 5.3 AMQP 1.0 pooled waiter for `pending.WaitAsync(ct)` (rank 3)

- Files: `Princz.Outbox.Transport.RabbitMqAmqp10/Outbox/Amqp10SendWaiter.cs`: `IValueTaskSource<PublishResult>`
  over `ManualResetValueTaskSourceCore`, attached to the client's `Task<PublishResult>` through a cached `Action`
  via `ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted` (not `ContinueWith`, which allocates), with
  `ct.UnsafeRegister` and one `Interlocked.Exchange` flag deciding the winner. Abandoned-send accounting moves
  into the waiter: on cancel it is not recycled until `pending` completes. Keep Wolverine's skip (already-completed
  task, or `!ct.CanBeCanceled`).
- Tests: cancel before completion, completion before cancel, simultaneous; abandoned count returns to zero;
  each waiter awaited once.
- BDN: micro `Amqp10SendGateBenchmarks.cs` arm `WaitAsync | PooledWaiter`. The new arm must beat both the 104 B
  `WaitAsync` cost and the 192 B awaited-wait row, and must not repeat the 312-400 B / 3.8-3.9x loss of the
  ValueTaskSupplement design (N23).
- Linux host: bytes/msg and CPU µs/msg in the AMQP 1.0 publishers lane.

### 5.4 Coalesced cancellation registration (rank 4)

- Files: `Princz.Outbox/Threading/BatchCancellation.cs`: one `UnsafeRegister` per distinct batch token per
  publisher; on fire, walk the true in-flight set (Kafka `_inFlight`, the RabbitMQ `_pending` ring; for Dekaf,
  `_waiters` is a registry of every waiter, so skip unarmed or pooled entries) and complete each with the existing
  `TrySet` (RabbitMQ uses `new OperationCanceledException(token)`). Arm path re-checks `IsCancellationRequested`
  after insertion. `PublishAloneAsync` and other non-batch tokens keep the per-message registration.
- Tests: token fires before, during and after arming; 16 concurrent completers; drain and isolation behave as
  today.
- BDN: micro with 16 parallel publishers sharing one token, `Register = PerMessage | PerBatch`.
- Linux host: CPU µs/msg at PublishParallelism 1, 16, 64 (this is a CPU-only change; bytes/msg must stay equal).

### 5.5 Notifier single-waiter source (rank 5)

- Files: replace the `Channel<byte>` in `Princz.Outbox/Outbox/BackgroundService/OutboxNotifier.cs` with a
  non-async `WaitAsync` returning `new ValueTask(this, version)`, keeping the `_pending` flag and the full fence
  after the read; model on `StreamBuffer`'s `ResettableValueTaskSource`.
- Tests: the existing N27 and wakeup tests, plus a lost-wake stress test (signal racing re-arm) and cancel vs
  signal.
- BDN: `NotifierRelayBenchmarks.cs` arm `Channel | SingleWaiter`, reporting bytes per blocking wake.
- Linux host: bytes per wake and wakes per message at `ConcurrentBatches = 1` (default) and `> 1`, to size the
  real B/msg effect; it is expected to be small. Note the archive already accepted this cost on purpose
  (`docs/archive/2026-11-14-overtake-wolverine-and-allocations.md:21`), so it needs a measured reason.

## 6. Rejected or already evaluated

| Item | Reason |
|---|---|
| Cysharp ValueTaskSupplement | Measured in N23: 312 B (400 B in 10 rounds) and 3.8-3.9x slower than `Task.WaitAsync`; removed |
| DotNext `AsyncExclusiveLock` | Replaced by `SemaphoreSlim(1,1)` in D1 |
| Cysharp Ulid | Evaluated in K2/BR-5; ByteAether kept |
| ProtoPromise | Covered separately; `PooledFifoAsyncLock` already adapted in the benchmark project |
| UniTask (as a library) | Struct `UniTask`, Unity-first, builder pooling ignored by runtime async; only `TaskPool<T>` pattern kept (rank 8) |
| PooledAwait (Gravell) | Stale (2020); a pooling builder, ignored by runtime async |
| Nito.AsyncEx (Cleary) | Stale (2021); TCS per waiter |
| Microsoft.VisualStudio.Threading | TCS per waiter; `AsyncSemaphore` wraps `SemaphoreSlim` |
| Pipelines.Sockets.Unofficial `MutexSlim` as dependency | Allocates per contended waiter by default; no gain over `OwnSendLock` |
| StackExchange.Redis `ResultBox` / RESPite | Waiters already 0 B; RESP-specific buffers |
| NonBlocking (Sadov) | Read-mostly dictionaries; counters need exact zero |
| Disruptor-net | Pattern already present; spin strategies cost CPU |
| Garnet `LightEpoch`, `TsavoriteLog`, pools, `WaiterQueue`, `LightConcurrentStack` | No shared mutable index; Postgres is the log; TCS on slow path; spin lock equivalent to current lock |
| Orleans `BatchWorker` / `WorkItemGroup` | Allocates per cycle; no analogue |
| Aeron.NET / Agrona | Byte ring buffers only; busy-spin idle strategies |
| Akka.NET mailbox | Same 0-to-1 CAS flag as Kestrel `IOQueue`; dependency out of scope; license not verified (repo access denied) |
| Kestrel `IOQueue` for the wake path | Per wake burst, not per message |
| SpinWait signalling / Garnet `ConfiguredSpinWait` | Evaluated as P04 and I6; unreliable on shared hosts |
| Microsoft.Extensions.ObjectPool / Orleans `ConcurrentObjectPool` | Pools used per batch, not per message; N09 per-thread writer slot already in place |
| DotNext `CancellationTokenMultiplexer`, timer wheel for deadlines | `OutboxPhaseDeadline` is 0 B warm and per batch |
| MessagePipe `AsyncHandlerWhenAll` | Equivalent to `PublishWindow` |
| ZLogger, ZString, Utf8StringInterpolation | No per-message logging; header strings must be `System.String` for `NatsHeaders` |
| MemoryPack, R3, ObservableCollections, MagicOnion, ZLinq | Serializer, reactive, collections, RPC: no hot-path match; wire format change would break users |
| nats.net `CommandWriter` | Internal to the client; send lock already uses the `Wait(0)` fast path |
| xoofx libraries, XenoAtom.* | No primitives; no hot-site match |
| MDA2AV ioxide.pg, Unhinged, Wired.IO | Reactor-bound, Linux 6.1+, experimental; HTTP servers |
| AsyncKeyedLock | No per-key locking on a hot path |
| Open.ChannelExtensions | Task-based pipeline plumbing; the only channel should be removed (rank 5), not extended |
| Microsoft.IO.RecyclableMemoryStream | No MemoryStream on hot paths; AMQP `content.ToArray()` is forced by the client API |
| CommunityToolkit.HighPerformance | Wire strings already interned per type id; own pooled writers |
| Collections.Pooled | Stale (2022); `ArrayPool` used directly |
| BedrockFramework | No primitive maps to publisher or dispatcher |
| ErrorProne.NET, BenchmarkDotNet/Perfolizer, blogs | Tools and guidance, not primitives |
| Ben.BlockingCollection | Not verified (clone needed authentication); synchronous, no async hot-path match |

## Appendix A: refuted or corrected claims

| Sweep claim | Verifier finding | Effect on this survey |
|---|---|---|
| NATS.Net default mode is SharedInbox with a `Channel` per request | Default is `RequestReplyMode.Direct` (3.x), already a shared wildcard inbox with an id table; the Outbox sets no mode | Rank 2 baseline rebuilt on Direct's per-request objects; -1 KB/msg kept only as an upper estimate |
| `NatsSubBase.IsHeader503` can be used by a subclass | It is `internal static` | Parse the 503 header directly or rely on sub-level `ThrowIfNoResponders` |
| `MutexSlim`: no allocation per contended wait | Default path allocates a TCS-subclass token per waiter; slab only with `DisableAsyncContext`, and it is not reused (new slab every 128 waits) | Kept as cross-check only |
| Kafka/Dekaf batch paths (`KafkaOutboxPublisher.cs:367`, `KafkaDekafOutboxPublisher.cs:369`) call `Task.WaitAsync` | They call the repo's pooled delivery waiters, already 0 B | Rank 3 is AMQP 1.0 only |
| Notifier per-wake allocation "never measured or noted" | Noted and accepted in the 2026-11-14 archive; never sized. Default `ConcurrentBatches = 1` awaits the notifier directly, so cost is per wake, amortized over a batch | Rank 5 lowered; must show a measured reason |
| Gap map: bounded single-reader `ReadAsync` uses a pooled operation (0 B), so replacing the notifier channel gains nothing | Contradicted by runtime source verified in another sweep: cancellable reads are never pooled (`BoundedChannel.cs:184`, `AsyncOperation.cs:119`) | Rejection dropped; item kept as rank 5 |
| UniTask pool "already evaluated via N09 (ObjectPool CAS replaced by thread slot)" | N09 is a per-thread JSON writer slot; the relevant prior result is M12 (capped Dekaf free list, 1.258x slower, not adopted) | Rank 8 must beat M12 |
| `MpscBoundedBuffer` fits the waiter pools | Rents are multi-consumer; only MPMC fits. Dekaf `_poolGate` also guards `_waiters.Add` and the headers pool | Noted in rank 8 |
| AMQP `BufferManager` removes the doubling copy for long type names | `DuplicateBuffer` still copies into a second (pooled) buffer; only the allocation is pooled | Effect revised; 512 B estimate raised to 0.8-0.9 KB |
| AMQP pooled completion: `SendOverride` is a hook | Exists only on client main and is internal; not in pinned v1.4.1 | Full version needs upstream or AMQPNetLite rewrite (L) |
| Single-waiter event fits `OutboxPipeline` drain signal; Orleans type is about 50 lines | Drain arming happens under `_lock` with lane state, so the lock stays; Orleans type is 118 lines | Rank 7 targets `PublishWindow` only |
| CryptoHives allocates only on cancellation | Also allocates a timer for finite timeouts and a CTS on the timeout overload | Noted |
| Wolverine skip helps only on synchronous completion | Also skips when `!ct.CanBeCanceled` | Noted in rank 3 |
| Line numbers: `ContinueWith` at 431; `SendRunAsync` at 421 | 433; declared at 414 | Corrected |
| Possible mismatch: memory says D1 "own-lock arm C", code ships `SemaphoreSlim` | The memory note says D1 = ship `SemaphoreSlim(1,1)` and add own-lock option C as an N26 arm for the Linux run. No mismatch | Rank 6 stays gated on B15 |
| `PooledFifoAsyncLock` correctness "covered by tests" | Covered by the benchmark project's `async-lock-check` command; no test project references it | Promotion of option C needs real tests in `Princz.Outbox.Test` |
