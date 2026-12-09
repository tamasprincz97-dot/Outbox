# LinkedPool: decision brief (2026-12-09)

Branch `ccr-695e1db2-i5wajc` (PR #40 into `perf/net11-runtime-async`), at `c6de4e4`. This brief collects what is known
about `LinkedPool<T>` so the owner can decide whether to use it in more places. Every timing below is labelled with its
host. The cloud VM numbers are noisy and cannot decide anything; no quiet-host number for P09 exists yet.

**Short version.** `LinkedPool` is a small, bounded, lock-protected free list that links idle objects through the
objects themselves. It is about twice as fast as the library's other pools when only one thread uses it (VM only:
15.5 ns against 34.6 ns per rent and return). It allocates nothing, and neither do the pools it would replace, so it
offers time only. Under contention nobody has a trustworthy number. Production-shaped runs show the existing `BoxPool`
lock almost never contended (176 waits in 722,904 rents). One fact the earlier notes missed: `LinkedPool` is already
used in two places, not one. `DeadlineWait<T>` (B12, the AMQP 1.0 send wait) keeps two process-wide pools of 256. So
"delete it in 0.2.0" is no longer a free option. The open question is narrower: should `BoxPool` and the three
publishers' waiter pools move to it?

## What LinkedPool is

Files: `Princz.Outbox/Threading/LinkedPool.cs` and `Princz.Outbox/Threading/SpinLocker.cs`, both `internal`.

**The job.** Several parts of the library reuse objects instead of allocating a new one per message: waiters that a
publish awaits, async state-machine boxes, wake-up waiters. Each reuse is a rent (take an idle object or get null and
allocate) and a return (put it back for the next renter). A pool is the place where idle objects wait between uses.
`LinkedPool<T>` is one such pool.

**How it works.**

- *Intrusive.* The pooled type derives from `LinkedPoolNode<T>`, which adds two fields: `PoolNext` (the next idle item)
  and `InPool` (true while the item sits in the pool). The pool keeps only `_head`, `_count`, `_capacity` and a lock.
  Idle items form a singly linked stack through their own `PoolNext` field. So there is no array to grow, index or
  clear, a rent or return writes two or three fields, and the link is a plain field load (a base class, not an
  interface call). The cost: the pooled type has to inherit from `LinkedPoolNode<T>`. A type that already has a base
  class cannot do that, and C# has only single inheritance.
- *LIFO.* The last item returned is the first item rented. It is the one most likely still in cache.
- *Bounded.* The constructor takes a capacity (must be positive). `Return` on a full pool drops the item and returns
  `false`; the GC collects it. A burst therefore cannot leave memory pinned forever. ProtoPromise's own pools never
  shrink, and the 2026-11-22 evaluation listed that as a hazard (`protopromise-evaluation-2026-11-22.md`, point 6).
- *Lock-free empty check.* `TryRent` first reads `_head` with `Volatile.Read`. If it is null it returns null without
  taking the lock. A return racing with that read only means this rent allocates one object.
- *Spin lock.* Rent and return each take a `SpinLocker` for a few writes. `SpinLocker` is a struct with one `int`:
  `Interlocked.Exchange` to enter, `Volatile.Write` to leave. When contended it spins with `SpinWait.SpinOnce(sleep1Threshold: -1)`:
  it spins, yields and calls `Sleep(0)`, never `Sleep(1)`, and it reads the flag before it tries the exchange
  (test-and-test-and-set) so waiters do not keep stealing the cache line from the holder. It never blocks. A waiter
  keeps burning CPU while a preempted holder is off the core.
- *Double return throws.* `Return` of an item whose `InPool` is still true throws `InvalidOperationException` and leaves
  the pool intact, in Release builds too. ProtoPromise checks this only in its Debug build. Two double returns are not
  caught. (1) An item the pool dropped because it was full: its `InPool` is false, so a second return is accepted.
  (2) An item that was returned, rented by someone else, then returned again by the first owner. It is accepted and now
  sits in the pool while its new holder still uses it. The `Stack<T>` pools have the same blind spot and catch neither
  case.
- *`Count`* is a volatile read, for tests and diagnostics. There are no other counters.

**Origin.** Adapted from ProtoPromise v3.5.2 by Tim Cassell, MIT, commit `a9ecd3067894465da36edebf008cd5c504230e82`:
`Package/Core/InternalShared/ValueCollectionsInternal.cs` (`ValueLinkedStackSafe`), `PoolInternal.cs` (`ObjectPool`)
and `SpinLocker.cs`. Recorded in `Princz.Outbox/THIRD-PARTY-NOTICES.md` (section ProtoPromise). Changes from the original
are listed in each file's header: generic over the pooled type, null instead of a sentinel node, bounded, the double-return
check in Release, the empty check before the lock, one `Enter` that never sleeps a full millisecond, no
`Promise.Config` switch and no `ClearObjectPool` registry. UniTask's `TaskPool<T>` and nats.net's `ObjectPool<T>`
use the same design: intrusive, linked through nodes, behind a gate. The library survey lists that as rank 8
(`async-concurrency-library-survey-2026-12-09.md`, section 2). UniTask's is unbounded by default.

**Tests.** `Princz.Outbox.Test/TestCases/LinkedPoolTests.cs`, 6 tests and 7 cases: empty rent returns null; LIFO order;
a full pool drops; a second return of a pooled item throws and leaves the pool intact; an item rented again can be
returned again; capacity 0 and -1 throw; and a stress test. In the stress test, `max(4, cores)` threads rent and return
50,000 times each against a pool of 8, and it fails if any item is ever held by two threads at once. At the end the
pool holds 1 to 8 distinct, idle items.

## Where it is used today

The earlier notes say "implemented, not wired" (adoption doc table row 2, session summary section 3, and the remarks on
`P09_IntrusivePool`). That was true when P09 was written. It stopped being true when B12 merged. Two users exist:

| User | Pool | Capacity | Who rents and returns | Contention |
|---|---|---:|---|---|
| `AsyncWakeEvent` (`Threading/AsyncWakeEvent.cs:53`), behind `OutboxNotifier` and so behind `NpgsqlOutboxNotifier` and `NpgsqlWalOutboxNotifier` | one per event instance | 16 | Rent at `WaitAsync` (line 98), **inside** the event's `System.Threading.Lock`. Return in the waiter's `GetResult` (line 176), outside it | Practically none. One worker waits per event, and the rent already holds the event's lock, so the spin lock inside is always free there. One pooled waiter covers a single consumer |
| `DeadlineWait<T>` (`Threading/DeadlineWait.cs:50-51`), used by `RabbitMqAmqp10OutboxPublisher` line 436 (`DeadlineWait<PublishResult>.WaitAsync(pending, ct, sender)`) | two **static** pools per `T`, one per continuation mode (`s_inline`, `s_async`) | 256 each | Rent per AMQP 1.0 send whose task is still pending and whose token can cancel. Return when the awaiting code reads the result, on whatever thread completed the send | This is the one place that can be contended: every AMQP 1.0 publisher in the process shares the pool, and rents and returns come from the send loop and from broker-ack threads. A wait the token won is never returned (it stays hooked to the task) |

`DeadlineWait` replaced `pending.WaitAsync(ct)` and its `ContinueWith` (B12, commit `bfc0bd0`). The expected saving is
about 100 B per message (a .NET 10 probe measured 104 B per `WaitAsync`). That saving is still unmeasured in lane A/B
(session summary, section 3). The saving comes from not allocating a promise per send. It would come from any pool,
not from this pool in particular.

## How the other pools work

None of these use `LinkedPool`. The first four are the ones the open question is about.

| Pool | Where | Structure | Bound | Notes |
|---|---|---|---|---|
| `BoxPool<TBox>` | `Princz.Outbox/Threading/BoxPool.cs`; one static per generated state machine (`SharedPoolBox<TResult, TStateMachine>.Pool`) behind `SharedPoolValueTaskMethodBuilder` | `System.Threading.Lock` around a `TBox?[256]` array, used as a stack | 256, drops above | Takes the lock twice per round trip (once to rent, once to return). Under the lock it also updates 7 counters (`rented`, `missed`, `returned`, `dropped`, `peakRetained`, `peakOutstanding`, `contended`). `Enter` tries `TryEnter` first and counts a contended acquisition when that fails. `BoxPoolDiagnostics.Snapshot()` feeds the lane JSON. The remarks say: "If `Contended` shows up, the upgrade is a lock-free bounded array with an Interlocked index" |
| Kafka waiter pool | `KafkaOutboxPublisher.cs:155-156, 487-499` | `Lock _freeGate` around `Stack<KafkaDeliveryWaiter>` | **unbounded** | A lock used only for the pool. `RentWaiter` pops or allocates; `Recycle` pushes |
| Dekaf waiter pool | `KafkaDekafOutboxPublisher.cs:122-128, 585-602` | `Lock _poolGate` around `Stack<KafkaDekafDeliveryWaiter>` | **unbounded** | The same lock also guards a headers pool (`_freeHeaders`) and a registry `_waiters` (every waiter ever created, so `Dispose` can fail them all, line 695). A miss adds to `_waiters` under the lock |
| RabbitMQ 0.9.1 confirm waiters | `RabbitMqConfirmedChannel.cs:28-34, 201-213, 261-264` | `Stack<ConfirmWaiter>` under the channel's `_gate` | **unbounded** | The rent runs inside `Arm`, which holds `_gate` anyway to put the waiter in the pending-confirm ring. Only `Recycle` takes `_gate` just for the push |
| Npgsql commands, write buffers, batches | `NpgsqlCommandPool.Create` over `Microsoft.Extensions.ObjectPool` 10.0.0 `DefaultObjectPool` | one fast slot plus a `ConcurrentQueue<T>`, lock-free | `max(2 x cores, 100)` | Rented once per batch or transaction, not per message |
| JSON writer, Zstd scratch, activity links | `SystemTextJsonOutboxSerializer.cs:82`, `ZstdDictionaryOutboxSerializer.cs:199`, `OutboxDispatcher.cs:395` | `[ThreadStatic]` slot | one per thread | No sharing, so no lock (N09) |
| Zstd compressors | `ZstdDictionaryOutboxSerializer.cs:28-30` | `DefaultObjectPool` | default | |
| BCL `PoolingAsyncValueTaskMethodBuilder` | publishers' `[AsyncMethodBuilder]` methods | per-thread slot plus per-core slots | fixed, no setting | Misses when more boxes are in flight than slots. That miss is why `BoxPool` exists (Stage 1 shared pool: -262 / -201 / -114 B per message on AMQP 1.0 / Dekaf / NATS, session summary section 4) |
| `ArrayPool<T>.Shared` | per-batch waiter arrays, AMQP buffers | BCL | BCL | |

In steady state none of the first four allocates. The P09 `Allocated` column is 0 B for every arm at 1 and 4 threads
(adoption doc, section 3). So moving them to `LinkedPool` can change only CPU time and the bound.

## Benchmarks and results so far

### P09_IntrusivePool (the deciding benchmark)

`Princz.Outbox.Benchmark/Benchmarks/Micro/ProtoPromiseAdoptionBenchmarks.cs`, class `P09_IntrusivePool`.

- One operation is one rent and one return on **each** of `Threads` threads, all on one shared pool, repeated
  `Rows` = 1,024 times per invocation (`OperationsPerInvoke = Rows`). The reported ns is the wall time of one such
  round, not per thread.
- `[Params(1, 2, 4, 8)] Threads` (1 and 4 until 2026-12-09; the results below ran at 1 and 4). When Threads > 1, the extra threads are long-lived workers released by a `Barrier` (as in
  N27), so the measurement contains no thread start-up. The pool is warmed with one item per thread, so a measured rent
  never allocates.
- Arms: `Control` = `BoxPool<Item>` (baseline, with its counters). `ControlAgain` = the same code again (the A/A arm,
  which shows the host's own spread). `LockStack` = `Lock` + `Stack<Item>`, the Kafka/Dekaf/RabbitMQ shape.
  `LinkedPool` = `LinkedPool<Item>(256)`.
- The loop does nothing between rent and return except `item.Uses++`. So at 4 threads it measures four cores fighting
  over one cache line nonstop. That is the worst case for every arm, and far denser than any publisher produces.
- Registration: `benchmarks/Outbox.Micro/micro.py` line 118, `"P09": (... "informational")`, and line 128,
  `CONTENDED = {..., "P09": "Threads"}`. "Informational" means the report gives no apply/keep advice. `CONTENDED` means
  a case with N threads is judged only on a runner with at least N + 1 cores (physical where BDN records them). The
  extra core is left for the harness, the OS and the GC. On a 4-core box the 4-thread case is marked oversubscribed
  and not judged.
- Judging rule (`micro.py` via `benchmarks/Outbox.Gates/gates.py`): a candidate is "faster" when it is ahead of
  `Control` in every round (9 of 10 with 10 rounds) **and** its median gain is at least the host-class threshold:
  `shared` 5%, `dedicated` 3%, `bare-metal` 1%. A case whose A/A arm moves further in some round than the candidate's
  median is "not judged: the A/A arm moves more than the candidate".

**Results.**

| Source | Host | Threads | Control (BoxPool) | ControlAgain | LockStack | LinkedPool | Allocated | Status |
|---|---|---:|---:|---:|---:|---:|---|---|
| Adoption doc, section 3 (2026-12-09) | Ubuntu 24.04 cloud VM, 4 cores, BDN Short | 1, 4 | 0 B | | 0 B | 0 B | 0 B all | Allocation decided. "Its A/A arms moved up to 23% in the Short runs, so no timing is quoted" |
| This brief: dry run, in-process toolchain, 1 round, 2 warm-ups + 5 iterations of 100 ms | same VM (Intel Xeon 2.30 GHz, 4 physical cores), .NET 10.0.16 | 1 | 34.58 ns | 34.69 ns | 34.23 ns | **15.47 ns (0.45x)** | 0 B all | **VM only.** Shows the arms run. Not decision-grade: one round, one process, noisy host |
| same dry run | same VM | 4 | 1,223.84 ns | 1,006.28 ns (0.84x) | 1,222.58 ns | 872.87 ns (0.73x) | 0 B all | **VM only and oversubscribed** (4 threads on 4 cores). The A/A arm alone moved 16 to 18%, so this case says nothing |
| Quiet Linux host | none | | | | | | | **No result yet.** The commands in the last section have not been run |

How to read the single-thread VM number: a rent plus a return costs about 19 ns less with `LinkedPool` than with
`BoxPool` or `Lock`+`Stack`. That fits what the code does. `Lock.Enter`/`Exit` twice plus 7 counter writes against
one `Interlocked.Exchange` and one volatile write twice. It is a single process on a noisy VM, so treat it as a lead.
Scale: one `BoxPool` round trip happens about once per message on the shared-pool path. At the 3,000 msg/s of lane B
NATS, 19 ns per message is about 57 µs of CPU per second, under 0.01% of one core. A database round trip costs
0.3 to 1 ms per batch.

### Production-shaped contention data (lane B, `BoxPool` counters)

The .NET 11 runtime-async matrix of 2026-12-09 recorded `BoxPoolDiagnostics` in every lane B result
(`docs/performance/data/net11-runtime-async-2026-12-09/laneB/*/*/*.json`, key `boxPools.afterFinal.total`). Summed over
all runs that used the shared pool. Same 4-core cloud VM; paced rates of 2,500 (AMQP 1.0), 1,000 (Dekaf) and
3,000 (NATS) msg/s:

| Transport | Runs | Rents | Contended acquisitions | Share | Peak outstanding | Misses | Dropped |
|---|---:|---:|---:|---:|---:|---:|---:|
| AMQP 1.0 | 68 | 722,904 | 176 | 0.024% | 64 | 2,169 | 0 |
| Dekaf | 71 | 735,560 | 179 | 0.024% | 64 | 2,304 | 0 |
| NATS | 58 | 569,231 | 148 | 0.026% | 64 | 1,559 | 0 |

These are counts, not timings, so the VM noise matters less here. The VM is, if anything, more prone to contention
than a quiet host because of preemption. So the existing `Lock` waits about once in 4,000 rents at these rates. Nothing
comparable exists for the Kafka, Dekaf or RabbitMQ waiter pools, which have no counters.

### Older related results

- **M12 `IdleCapBookkeeping`** (`HolderBenchmarks.cs:248`), Ryzen 9 9900X Windows workstation, 10 rounds, 2026-11-27
  (`unmeasured-items-results-2026-11-27.md`, D6 and line 544). Adding a cap and a `HashSet` of live waiters to the
  Dekaf-shaped `Lock`+`Stack` pool cost 18,377 to 23,109 ns per 1,024 round trips: 1.258x (1.251 to 1.260), behind in
  10 of 10, about +4.6 ns per rent and recycle. Left out. This is a workstation time, so a lead, but it was the
  steadiest result of its run. Lesson: in these pools a few ns per round trip is measurable, and bookkeeping under
  the lock is what costs. The survey says rank 8 "must beat M12".
- **ProtoPromise evaluation (2026-11-22) and guide**: ProtoPromise's pools are "one unbounded stack per type behind a
  spin lock". They "never miss under concurrency and never shrink". The guide lists "more than two threads ...
  contention at 24 threads, which `ConcurrentBatches` 16 could reach, is not measured" as not covered. The P01/P03
  promise results (`protopromise-results-2026-12-02.md`) measure ProtoPromise's pool only inside its promises and do
  not separate the pool's cost. The data under `docs/performance/data/protopromise/` (`protopromise-runs.csv`,
  `protopromise-all-runs.csv`, `desktop-2026-12-02/`) has no P09 rows: P09 did not exist before 2026-12-09.
- **Survey rank 8** (`async-concurrency-library-survey-2026-12-09.md`, line 55): a CAS-gated intrusive free list for
  the Kafka/Dekaf/RabbitMQ waiter pools and `BoxPool`. Estimate "10-40 ns/msg CPU under contention, about nothing
  uncontended". That is an estimate, not a measurement.
- **Session summary**, section 3: "`LinkedPool` / `SpinLocker` (adapted, not wired) ... 0 B difference (P09); time
  only". Sections 10 and 12: "Wire `LinkedPool` into `BoxPool` and the waiter pools only if P09 beats A/A noise at 4+
  threads on Linux" and "do not wire yet; only if P09 wins on Linux at 4+ threads, otherwise delete in 0.2.0".

## The open question and the recommendation

**The question as written** (adoption doc, section 6, question 2): wire `LinkedPool` into `BoxPool` and the three
publishers' waiter pools if P09 shows it faster at 4 threads on Linux? The recommendation as written: do not wire it
yet. Wire it only if P09 beats A/A noise at 4+ threads on Linux; otherwise delete it in 0.2.0.

**Why "not yet".**

1. *There is no allocation to win.* Every candidate pool already allocates 0 B warm (P09). The adoption work used
   allocation as its deciding metric because any host measures it reliably. Here it is level, so only time is left,
   and only a quiet host can measure time.
2. *The contention it is built for is not seen.* The library's busiest pool waits for its lock about once per 4,000
   rents at 1,000 to 3,000 msg/s (lane B counters above). A spin lock pays off when the lock is contended often and
   held briefly. Uncontended, the gain is the difference between `Lock` and one exchange, about 19 ns on the VM.
   That is under 0.01% of a core at these rates.
3. *The change is not free.* Each target needs edits, and some change behaviour (next section). A pool that is
   hard to wire and saves under 20 ns per message has to show the gain on the host that decides.
4. *A spin lock has a failure mode `Lock` does not.* `Lock` spins briefly and then blocks, so a preempted holder costs
   the waiters little. `SpinLocker` never blocks. On an oversubscribed machine, or in a container throttled by a CPU
   quota, waiters burn the quota until the holder runs again. `AsyncWakeEvent` itself kept `Lock` for its queue for
   this reason ("a holder can be preempted").

**What "wire into `BoxPool` and the waiter pools" would change, target by target.**

| Target | Edit | Behaviour change | Cost or risk |
|---|---|---|---|
| `BoxPool` | Replace `Lock` + array with `LinkedPool<SharedPoolBox<...>>` | Same bound (256), LIFO kept | `SharedPoolBox<TResult, TStateMachine>` already derives from `SharedPoolBox<TResult>`, so it cannot also derive from `LinkedPoolNode<itself>`. The node fields have to move into the `SharedPoolBox<TResult>` base, typed to the base, with a cast on rent. The 7 counters must stay (`BoxPoolDiagnostics` feeds the lane JSON and the remarks' own upgrade trigger), so they move under the spin lock or become `Interlocked` updates, which "costs part of the gain" (adoption doc, question 2). `contended` would count failed `SpinLocker.TryEnter` instead of failed `Lock.TryEnter`, which is not quite the same event |
| Kafka waiters | `KafkaDeliveryWaiter : LinkedPoolNode<KafkaDeliveryWaiter>`; replace `_freeGate` + `Stack` | **Becomes bounded.** After a burst above capacity, waiters are dropped and later allocated again | Choose a capacity, e.g. at least the in-flight window (`ConcurrentBatches` x `PublishParallelism`), or 256 as elsewhere. The simplest of the three |
| Dekaf waiters | Same, plus `_waiters` | Bounded as above | `_poolGate` also guards `_freeHeaders` and `_waiters`. A miss must still add to `_waiters` under the lock, so the miss path keeps the lock. A dropped waiter must be removed from `_waiters`, or the registry grows without bound, which turns a bounded pool into a leak. Removing it costs an O(n) `List` removal or a new structure |
| RabbitMQ 0.9.1 confirm waiters | Same | Bounded as above | The rent already runs inside `_gate` (it has to, for the pending ring), so `LinkedPool` would add a second lock there and remove none. Only `Recycle` would stop taking `_gate`. The gain is at most one `Lock` round trip per message, on the return |

**My reading of the decision rule** (the brief's own view; the owner decides).

- "Otherwise delete in 0.2.0" needs amending. `DeadlineWait<T>` depends on `LinkedPool`, and it is the one user that
  sees cross-thread traffic. Deleting it means giving `DeadlineWait` another pool (a `Lock` + `Stack` with a bound, or
  `BoxPool`). That is a small edit, but a deliberate one. `AsyncWakeEvent`'s use is harmless either way (its spin lock
  is always free).
- Keeping `LinkedPool` for those two users costs about 100 lines and a test class. The extension to the four pools
  above is the real decision, and the case for it is weak until a quiet host shows otherwise.
- Kafka/Dekaf/RabbitMQ waiter pools are unbounded today. If the owner wants them bounded anyway (the ProtoPromise
  evaluation's "pools that never shrink" hazard applies to them too), `LinkedPool` is a reasonable way to add the
  bound. M12 showed that adding bookkeeping under a `Lock` costs about 4.6 ns per round trip. That is a separate
  reason from speed, and the owner can judge it without P09.

**Risks in detail.**

- *Capacity.* Too small and a busy publisher drops and reallocates on every burst. That is visible as allocation and
  as `missed` in `BoxPool`'s counters, but the waiter pools have no counters. Too large and memory stays pinned. 16
  (`AsyncWakeEvent`) and 256 (`DeadlineWait`, `BoxPool`) are the current choices; lane B's peak outstanding was 64.
- *False sharing.* `_head`, `_count` and the spin lock's `int` share one cache line. That is intended: rent and return
  touch all three together. The pool object is small (about 40 B), and nothing pads it from whatever the allocator puts
  next to it, such as its owner's other hot fields. `BoxPool` has the same exposure. Neither has been measured.
- *Spin under contention.* `SpinWait` with `sleep1Threshold: -1` yields and calls `Sleep(0)`, never `Sleep(1)`. That is
  fine while the holder is on a core. When the holder is preempted, every waiter spins for the rest of its time slice.
  P09 at Threads > cores, or a CPU-quota container, is where this shows. P09 on a 4-core VM at 4 threads is exactly
  that case, and it was not slower there (VM only, not judged).
- *Double return.* Caught only while the item is still in the pool. A double return after the pool dropped the item,
  or after another renter took it, goes undetected. That is no worse than `Stack<T>`, which catches nothing. The
  check adds one field write per return and one branch.
- *Empty-check race.* A rent can miss an item returned a moment earlier and allocate. Under contention this shows as
  rare allocation, not as an error.
- *Async continuations under the lock.* There are none: the critical sections are a few field writes, with nothing
  that can throw, block or allocate. `SpinLocker` is only correct under that rule, and each new caller has to keep it.

## What would change the decision

To **wire** `LinkedPool` into `BoxPool` and the waiter pools, all of these should hold:

1. On the quiet Linux host with at least 5 physical cores, `micro.py` judges P09 `LinkedPool` **faster** than `Control`
   at `Threads=4`. That means ahead in at least 9 of 10 rounds, a median gain of at least 3% (host class `dedicated`),
   and an A/A arm that moves less than that gain. It is also faster or level at `Threads=1`, under both GC modes
   (workstation and server, decision C8).
2. `LockStack` is also beaten at `Threads=4`, since that is the shape of the three publisher pools.
3. An end-to-end run confirms it matters. At the highest rate the host sustains, `BoxPool`'s `contended / rented`
   share is well above lane B's 0.024%. As a rule of thumb, about 1% or more means the lock is a real wait point.
   Alternatively, a publishers-lane comparison row shows CPU per message moving beyond its paired noise. If the share
   stays at about 0.02% even at saturation, a P09 win at 4 threads describes a load the library does not produce.

To **delete** `LinkedPool` in 0.2.0 instead: P09 on the quiet host shows `LinkedPool` level with or slower than
`Control` at both thread counts, **and** `DeadlineWait<T>` gets a replacement pool (with its `DeadlineWaitTests`,
including the pooling and stress tests, passing unchanged).

To **keep it as is** (used by `AsyncWakeEvent` and `DeadlineWait` only): P09 is level or mixed. This is the default
if nobody acts. It costs nothing at run time.

## What to run on the quiet host

From the repository root on this branch, on Linux or WSL2, with nothing else running. First check `nproc` is at least
5, and preferably at least 5 physical cores. BDN records `PhysicalCoreCount`, and `micro.py` uses it. These are the
adoption doc's section 5 commands, restricted to P09 (add `'*.P08_*'` back to run the notifier item in the same pass):

```bash
mkdir -p results
dotnet build Princz.Outbox.Benchmark -c Release -p:RunAnalyzers=false -v minimal

# Workstation GC: ten rounds, one launch per case and round.
OUTBOX_MICRO_ROUNDS=10 dotnet run -c Release --no-build --project Princz.Outbox.Benchmark -- \
  --filter '*.P09_*' --launchCount 1 --warmupCount 8 --iterationCount 16 --iterationTime 200 \
  --noOverheadEvaluation --buildTimeout 600 --artifacts results/p09 > results/p09.log 2>&1
python3 benchmarks/Outbox.Micro/micro.py report results/p09 results/p09-report.md --host-class dedicated

# Server GC, as production runs (decision C8).
OUTBOX_MICRO_ROUNDS=10 dotnet run -c Release --no-build --project Princz.Outbox.Benchmark -- \
  --filter '*.P09_*' --launchCount 1 --warmupCount 8 --iterationCount 16 --iterationTime 200 \
  --noOverheadEvaluation --envVars DOTNET_gcServer:1 --buildTimeout 600 --artifacts results/p09-servergc \
  > results/p09-servergc.log 2>&1
python3 benchmarks/Outbox.Micro/micro.py report results/p09-servergc results/p09-servergc-report.md --host-class dedicated
```

Read in the report: the P09 rows at `Threads=4` (`LinkedPool` and `LockStack` against `Control`), the calibration
section (the A/A arm's worst movement), and whether the 4-thread case is marked oversubscribed (then the host has too
few cores and the case says nothing). Optional: on a host with at least 17 physical cores, add `16` to
`[Params(1, 2, 4, 8)]` on `P09_IntrusivePool.Threads` for the `ConcurrentBatches` 16 regime.

For the end-to-end check (point 3 above), run lane B of `benchmarks/net11-runtime-async/matrix.py` on the quiet host
with the `n10-shared` arm at the highest offered rate the host sustains. Then sum
`boxPools.afterFinal.total.contended` and `.rented` over the result JSONs, as in the table above. The same lane B run
also measures the unmeasured `DeadlineWait` allocation saving (about 100 B per AMQP 1.0 message expected), so one
run answers both.

When the result is in, update `protopromise-adoption-candidates-2026-12-09.md` (table row 2 and question 2) and fix the
stale "the pool is unwired" sentence in the `P09_IntrusivePool` remarks. Both still say only `AsyncWakeEvent` uses
`LinkedPool`.
