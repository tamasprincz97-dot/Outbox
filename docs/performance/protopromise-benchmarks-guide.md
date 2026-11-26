# Running the ProtoPromise benchmarks on another machine

How to measure items P01 to P06 (ProtoPromise against `Task` and `ValueTask`) on a machine other than the developer
workstation, and how to read what comes out. The evaluation they serve, with its hazards and the leads so far, is
[protopromise-evaluation-2026-11-22.md](protopromise-evaluation-2026-11-22.md).

The items are ordinary micro A/B classes (`Princz.Outbox.Benchmark/Benchmarks/Micro/ProtoPromiseBenchmarks.cs`), so
everything in [benchmarks/Outbox.Micro/README.md](../../benchmarks/Outbox.Micro/README.md) applies: one class per item,
`Control` is the library's code today, every other method is a candidate, `ControlAgain` is the A/A arm, rounds are the
repetitions and `micro.py` judges the per-round ratios. This guide adds what is particular to these six items.

## What each item measures

One operation is one message (P01, P03, P04), one delivery (P05), one deadline (P02) or one queue of lock holders (P06).
Every arm checks in its `GlobalCleanup` that it wrote the same outcomes as `Control`; an arm that skipped work fails its
case instead of winning it.

| Item | Library code it stands for | Parameters | Arms besides `Control` |
| --- | --- | --- | --- |
| P01 `PublishStateMachine` | `OutboxDispatcher.PublishAtAsync`: await the publisher, classify, store | `InFlight` 1, 16, 64; `Pending` true, false | `ControlAgain`, `DefaultValueTask`, `PlainTask`, `AsyncPromise`, `PromiseFlowingContext`, `PromiseAsValueTask` |
| P02 `PhaseDeadline` | `OutboxPhaseDeadline` (read, publish and save deadlines) | none | `ControlAgain`, `CancelationSourceToBcl`, `ProtoTokenOnly` |
| P03 `PublisherLayers` | RabbitMQ slow path: `RabbitMqOutboxPublisher.SendAsync` over `RabbitMqConfirmedChannel.SendAsync` | `LockPending` false, true | `ControlAgain`, `PromiseLayers`, `PromiseFlowingContext`, `PromiseInnerLayer` |
| P04 `CrossThreadCompletion` | P01 with the confirms completed on another thread (RabbitMQ reader, Kafka delivery handler, NATS acks) | `InFlight` 1, 16 | `ControlAgain`, `PlainTask`, `AsyncPromise`, `PromiseFlowingContext`, `PromiseAsValueTask` |
| P05 `InboxDelivery` | `InboxConsumer<T>.Consume` over `BeginProcessingAsync` and `CommitAsync` | `Deliveries` 1, 16 | `ControlAgain`, `PromiseAsValueTask`, `PromiseFlowingContext` |
| P06 `SendLock` | `RabbitMqConfirmedChannel`'s DotNext `AsyncExclusiveLock` | `Waiters` 0, 15 | `ControlAgain`, `ProtoPromiseAsyncLock`, `Semaphore` |

What the arm names mean:

- `AsyncPromise`, `PromiseLayers`: ProtoPromise used inside the library only, awaited by the library's own code.
- `PromiseAsValueTask`: the public-API use. A public interface (`IOutboxPublisher`, `IInboxRepository`) still returns
  `ValueTask`, and the promise is handed out through `AsValueTask()`. A pending promise then takes a second pooled object.
- `PromiseFlowingContext`: the same as the promise arm, with `Promise.Config.AsyncFlowExecutionContextEnabled` on. The
  library would need that switch, because `Activity.Current` and logger scopes are AsyncLocals. **This is the arm that
  stands for a real adoption**; the arm without the switch is a lower bound that the library could not ship.
- `PromiseInnerLayer` (P03): only the internal channel layer is a promise; the publisher stays a pooled `ValueTask`.

Why P04 exists: the BCL's pooling builder caches one box per thread and one per core, with no setting to enlarge it
(checked in `PoolingAsyncValueTaskMethodBuilderT.cs` of dotnet/runtime on 2026-11-22). A box is returned on the thread
that reads its result. P01 completes everything on one thread, which is kind to that cache; P04 shows what it does when
completions arrive on another thread, as they do in production.

Case count: P01 42, P02 4, P03 10, P04 12, P05 8, P06 8, so **84 cases per round**.

## What the machine needs

- Windows 10 or 11, or Linux, on x86-64, with at least 4 cores. **P04 keeps two cores busy** (the benchmark thread and
  its completer spin), so a processor mask must hold at least two logical processors on two different physical cores.
- The .NET 10 SDK, `git`, Python 3 (standard library only). On Windows, Git for Windows for its Git Bash.
- Network access for the first build only: NuGet restores `ProtoPromise` 3.5.2 and the other packages. No Docker,
  database or broker: every item runs in memory.
- The ProtoPromise repository does not need to be cloned to run anything. It is only needed to read its source.

## Step 1: get the code and build it

```bash
git clone https://github.com/tamasprincz97-dot/Outbox.git outbox
cd outbox
git checkout perf/protopromise-evaluation
dotnet build Princz.Outbox.Benchmark -c Release -p:RunAnalyzers=false -v minimal
```

Remove any git worktree inside the repository folder first (`git worktree list`): a nested one gives BenchmarkDotNet
two projects with one name, and every case fails to build.

## Step 2: check that every case runs

The dry job runs each case once, without measuring. It takes a few minutes, because each case is its own process.

```bash
dotnet run -c Release --no-build --project Princz.Outbox.Benchmark -- --filter '*.P0*' --job Dry --buildTimeout 600 --artifacts artifacts/pp-dry
```

Expect 84 cases and no `Exception` in the log. A case that throws "The arm skipped work" in its cleanup is a broken arm,
not a slow one: stop and report it.

Do not use `--inProcess` for anything here. The flowing-context switch is process-wide and cannot be turned off, so an
in-process run leaves it on for every case after the first `PromiseFlowingContext`.

## Step 3: quiet the machine

Follow the host guides of the micro benchmarks; nothing here differs except the two-core need of P04:

- Linux: [dedicated-host.md](../../benchmarks/Outbox.Micro/dedicated-host.md), steps 2 to 4. With `isolcpus=2,3` the
  mask is 12, which gives P04 its two cores.
- Windows: [windows-host.md](../../benchmarks/Outbox.Micro/windows-host.md), steps 2 to 4. Its reservation of logical
  processors 14 to 17 and the mask 81920 (processors 14 and 16, two physical cores) suit P04.
- Without isolated cores, leave the mask out. Do not pin to a single logical processor: P04's two spinning threads would
  share it and measure the scheduler.

Claim the host class the host guide allows (`shared` 5%, `dedicated` 3%, `bare-metal` 1%), never a better one.

## Step 4: measure

The rounds, as CI runs them, restricted to the ProtoPromise items with `MICRO_FILTER`. From Git Bash on Windows, or a
shell on Linux, in the repository folder:

```bash
MICRO_FILTER='Princz.Outbox.Benchmark.Micro.P0*' OUTBOX_MICRO_ROUNDS=10 bash ci/micro-measure.sh
```

- Add `MICRO_AFFINITY=12` (Linux, cores 2 and 3) or `MICRO_AFFINITY=81920` (Windows, step 4 of its guide) in front when
  the host has reserved cores.
- Leave `MICRO_BASE_COMMIT` unset: the dispatcher session compares the library before and after the micro audit, which
  says nothing about ProtoPromise, and skipping it saves its build and its rounds.
- Ten rounds, because `keep` and `reconsider` need ten; five only show a direction.
- **Time, estimated (not measured):** about 10 to 15 seconds per case with the micro schedule (6 warm-up and 12
  measured iterations of 250 ms, one launch), so 15 to 20 minutes per round and 2.5 to 3.5 hours for ten. One round at
  BenchmarkDotNet's default job took 22 seconds per case on the developer workstation.
- Run it inside `tmux` or `screen` on Linux. On Windows start it from a plain terminal, not from an agent session, and
  record the load beside it with `powershell -File benchmarks/Outbox.Micro/windows-host.ps1 record results-host.csv`.
- Leave the source alone while it runs: BenchmarkDotNet rebuilds from it.

Results land in `results/micro` (the full JSON per class), `results/micro.log` and `results/micro/environment.txt`.

### Optional: the production GC

The micro schedule runs under the workstation GC, which is what a generic host gets by default. A worker on the server
GC (`<ServerGarbageCollector>true</ServerGarbageCollector>`, the ASP.NET Core default) pays for the 133 to 152 B per
message differently. When the allocation difference is the decision, repeat P01 and P04 under it:

```bash
dotnet run -c Release --no-build --project Princz.Outbox.Benchmark -- --filter '*.P01_*' '*.P04_*' --launchCount 1 --warmupCount 6 --iterationCount 12 --iterationTime 250 --envVars DOTNET_gcServer:1 --buildTimeout 600 --artifacts results/micro-servergc
```

### Optional: hardware counters, arms interleaved (Linux)

BenchmarkDotNet's hardware counters need Windows (ETW). There, run Step 3 from an administrator Git Bash with
`MICRO_COUNTERS='InstructionRetired+TotalCycles+BranchMispredictions'`; `wpr -pmcsources` lists what the CPU exposes, and
the counts land in the `*-report-full.json` files. On Linux, where `perf stat -e instructions:u -- true` prints a
count (`benchmarks/Outbox.Gates/host.sh check` says "available"), the benchmark executable has a second mode that runs
every arm of a case in **one process**, in alternating blocks with the order shuffled per block, and reads user-mode
instructions retired, cycles and branch misses of the benchmark thread through `perf_event_open`:

```bash
cd Princz.Outbox.Benchmark/bin/Release/net10.0
dotnet Princz.Outbox.Benchmark.dll counters --filter P0 --blocks 40 --block-ms 40 > counters.csv
dotnet Princz.Outbox.Benchmark.dll counters --filter P0 --blocks 40 --block-ms 40 --flowing > counters-flowing.csv
python ../../../../benchmarks/Outbox.Micro/counters.py report counters.csv counters-flowing.csv counters.md
```

- The interleaving cancels the process's speed mode and the host's drift; instructions barely move with host noise at
  all. Both answer what the BenchmarkDotNet rounds cannot on a shared host. Run it in three or more launches and check
  that the instruction ratios agree between them.
- `--flowing` runs only `Control` and the `PromiseFlowingContext` arms, with the switch on for the whole process (it is
  one-way), so `Control` there also shows what the switch costs the BCL code beside it.
- The counters follow the benchmark thread only. In P04 the methods resume on the completer thread, so P04's
  instruction counts leave out the completer's share. P04 is set up and cleaned up around each arm's turn, so only one
  completer thread spins at a time. With every arm set up at once, the idle arms' completers took the cores and P04
  read 74 µs per operation instead of about 0.7 µs.
- In the normal process, P03's instruction counts include gen0 GC work done on the benchmark thread, and they swing
  between launches (its A/A arm read 1.02 to 1.21). Read P03 from the `--flowing` process, where the A/A arm is not
  available but `Control` is steady, and from BenchmarkDotNet.
- It needs `perf_event_paranoid` at 2 or less, or root. Run it on reserved cores like the rest.

## Step 5: report

```bash
python benchmarks/Outbox.Micro/micro.py report results/micro results/micro-report.md --host-class shared
```

Use the host class step 3 earned. `micro.py` exits with code 2 here even when everything ran: the other items of `ITEMS`
were filtered out and count as not measured. Read only the `P0n` rows; the others say "not measured" by design.

To bring the results back, keep `results/micro-report.md`, `results/micro/environment.txt`, `results/micro.log`, every
`results/micro/results/*P0*-report-full.json`, and, on Windows, `results-host.csv`.

## Step 6: read the results

The decision is the owner's. These are the questions each item answers, and what would favour ProtoPromise:

- **P01**: does `PromiseFlowingContext` beat `Control` at `InFlight` 16 and 64 with `Pending` true, with 0 B against
  `Control`'s 133 B or so, and lose nothing at `InFlight` 1? `AsyncPromise` without the switch only shows the ceiling.
- **P02**: decided in direction by the leads (4 to 9 times slower, allocating). A quiet run only confirms it.
- **P03**: does `PromiseLayers` (flowing or not) beat two pooled layers when the lock is pending, despite its
  `AsValueTask()` per message? `PromiseInnerLayer` shows whether promises are worth it where no public boundary is crossed.
- **P04**: does `Control` allocate more here than in P01 (the cache on the wrong thread)? If it does and the promise arms
  stay at 0 B, this is ProtoPromise's strongest case.
- **P05**: does `PromiseAsValueTask` remove the inbox's per-delivery state machines without costing time? The consumer's
  own `Task` is in every arm.
- **P06**: is `ProtoPromiseAsyncLock` faster than DotNext's lock uncontended (`Waiters` 0, the usual case) and when
  sixteen queue (`Waiters` 15)?

Read the A/A rows (`ControlAgain`) first: their spread is what the host can show, and any candidate gain inside it is no
difference. An arm under "Launch modes" is not decided by more rounds of the same kind; rerun it with more launches
(`--launchCount 3`) or a job with `DOTNET_TieredPGO=0`, and read its disassembly (`--disasm`) before believing it.

Even a clear win in time or memory is weighed against the hazards in the evaluation: the one-way, process-wide
ExecutionContext switch the library would set in its host, the package dependency for every implementer of the public
interfaces, and pools that never shrink.

## What these benchmarks do not cover

- The real publishers, stores and inbox against real brokers and PostgreSQL. A favourable micro result needs a
  comparison row or an experiment arm (`benchmarks/Outbox.Comparisons`, `benchmarks/Experiments`) before the library
  changes.
- More than two threads. ProtoPromise's pool is one spin-locked stack per type; contention at 24 threads, which
  `ConcurrentBatches` 16 could reach, is not measured.
- The pool's growth over time. `Promise.Manager.ClearObjectPool()` and the memory a long-running worker keeps are not
  measured.
- The Debug build of ProtoPromise. Its NuGet package switches to a Debug dll in Debug builds (causality traces), so only
  Release numbers mean anything.
