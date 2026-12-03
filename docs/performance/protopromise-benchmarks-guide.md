# Running the ProtoPromise benchmarks on another machine

How to measure items P01, P03, P04 and P06 (ProtoPromise against `Task` and `ValueTask`) on a quiet machine, and how to read what
comes out. For the owner's Windows desktop, [the short path](#the-short-path-on-the-windows-desktop) below lists the
runs that are still owed and their commands. The evaluation they serve, with its hazards and the leads so far, is
[protopromise-evaluation-2026-11-22.md](protopromise-evaluation-2026-11-22.md).

P02 (phase deadline) and P05 (inbox delivery) were dropped on 2026-12-02 by decisions D2 and D5 of
[protopromise-results-2026-12-02.md](protopromise-results-2026-12-02.md); their classes are removed and the
numbers of their earlier runs stay in that page and in `data/protopromise`.

The items are ordinary micro A/B classes (`Princz.Outbox.Benchmark/Benchmarks/Micro/ProtoPromiseBenchmarks.cs`), so
everything in [benchmarks/Outbox.Micro/README.md](../../benchmarks/Outbox.Micro/README.md) applies: one class per item,
`Control` is the library's code today, every other method is a candidate, `ControlAgain` is the A/A arm, rounds are the
repetitions and `micro.py` judges the per-round ratios. This guide adds what is particular to these four items.

## The short path on the Windows desktop

Written on 2026-12-02 for the Ryzen 9 9900X desktop with the reservation of
[windows-host.md](../../benchmarks/Outbox.Micro/windows-host.md) (steps 2 to 4 done, Docker Desktop quit and
`wsl --shutdown` run). Every measurement so far is in
[data/protopromise/protopromise-all-runs.csv](data/protopromise/protopromise-all-runs.csv). What they leave open: the
reserved-cores Linux run shows the promise arms of P01, P03 and P05 (P05 since dropped) 22 to 47% faster where a call
suspends, this desktop shows them equal or slower, and its ten rounds of 2026-11-27 could not resolve P01 at all (the A/A
arm moved from 0.57 to 1.44). P06 agreed on every host and needs no further run (P02, which also agreed, was dropped by D2).

Get the branch and build it (steps 1 and 2 below have the details):

```bash
git fetch origin && git checkout bench/protopromise-guide
git worktree list    # only the main folder may be listed
dotnet build Princz.Outbox.Benchmark -c Release -p:RunAnalyzers=false -v minimal
```

Then the runs, in this order. Each writes to `./results`, so set the folder aside after each one
(`mv results results-interleaved`, and so on).

1. **The interleaved pass, time only (15 to 20 minutes; one launch took 6 minutes on a 4-vCPU cloud VM).** Every arm of a case runs in one process in shuffled blocks,
   so a process's speed mode falls on every arm alike. That is the noise that made P01 unreadable here.

   ```bash
   INTERLEAVED_FILTER=P0 INTERLEAVED_LAUNCHES=3 bash ci/micro-interleaved.sh
   python benchmarks/Outbox.Micro/counters.py report results/interleaved/launch-*.csv results/interleaved-report.md
   ```

   On Windows the pass times alone: its instruction counts need Linux. The runner does not pin itself; run it unpinned
   first, since the interleaving is what removes the drift. To pin it as well, start the Git Bash it runs in from `cmd`
   with `start /affinity 14000 "" "%ProgramFiles%\Git\git-bash.exe"` (logical processors 14 and 16), and do not read
   P04 from that run: its two spinning threads then fill the mask (evaluation, workstation run). If a launch fails,
   its log is `results/interleaved/launch-N.log`.

   Limit (2026-12-02, decision D7 of the results page, section 4.2): in the desktop run the interleaved `Control` of
   P03, P04 at 16 in flight and P05 read 1.7 to 3.3 times BenchmarkDotNet's time, so the interleaved time of those
   classes is not comparable with BenchmarkDotNet; read it only for arms that allocate as `Control` does (P01, P06).
   The cause is not checked. Fix it or rule it out before the next Linux counter run.

2. **Instruction counts through ETW (three rounds, about 45 minutes).** They say whether the promise arms do more work
   on Windows or the same work more slowly, which decides which host to believe. From an **administrator** Git Bash;
   `wpr -pmcsources` must list `InstructionRetired`, `TotalCycles` and `BranchMispredictions`.

   ```bash
   MICRO_FILTER='Princz.Outbox.Benchmark.Micro.P0*' OUTBOX_MICRO_ROUNDS=3 MICRO_AFFINITY=81920 \
     MICRO_COUNTERS='InstructionRetired+TotalCycles+BranchMispredictions' bash ci/micro-measure.sh
   ```

   The counts are in `results/micro/results/*P0*-report-full.json`; `micro.py` does not read them. Read the times of
   this run only beside the counts: the ETW session costs time of its own.

3. **Optional: ten timed rounds again (about 2.5 hours).** Only worth it if run 1 shows a difference that the rounds of
   2026-11-27 did not: `bash benchmarks/remaining-runs.sh protopromise`, from a plain (unpinned) Git Bash. It writes to
   `~/results/remaining/protopromise` with its report.

4. **Optional: where the time goes, with the Ultra profiler.** Not a measurement of time. It names the functions and
   the code versions behind a difference that runs 1 to 3 show:
   [Where the time goes: Ultra](#optional-where-the-time-goes-ultra).

What to bring back: `results/interleaved` and `results/interleaved-report.md` of run 1, the full JSON files,
`results/micro.log` and `results/micro/environment.txt` of run 2, `results-host.csv` if the load was recorded
(step 4), and the `json.gz` profiles of run 4.

## What each item measures

One operation is one message (P01, P03, P04) or one queue of lock holders (P06). P06's queue is `Waiters + 1`
acquires, so at `Waiters` 15 divide its time and bytes by 16 for a figure per send: on the desktop (2026-12-02, run 3)
`Control` 1,061 ns per operation is 66 ns per acquire, and `Semaphore`'s 1,321 B is about 83 B per acquire.
Every arm checks in its `GlobalCleanup` that it wrote the same outcomes as `Control`; an arm that skipped work fails its
case instead of winning it.

| Item | Library code it stands for | Parameters | Arms besides `Control` |
| --- | --- | --- | --- |
| P01 `PublishStateMachine` | `OutboxDispatcher.PublishAtAsync`: await the publisher, classify, store | `InFlight` 1, 16, 64; `Pending` true, false | `ControlAgain`, `DefaultValueTask`, `PlainTask`, `AsyncPromise`, `PromiseFlowingContext`, `PromiseAsValueTask` |
| P03 `PublisherLayers` | RabbitMQ slow path: `RabbitMqOutboxPublisher.SendAsync` over `RabbitMqConfirmedChannel.SendAsync` | `LockPending` false, true | `ControlAgain`, `PromiseLayers`, `PromiseFlowingContext`, `PromiseInnerLayer` |
| P04 `CrossThreadCompletion` | P01 with the confirms completed on another thread (RabbitMQ reader, Kafka delivery handler, NATS acks) | `InFlight` 1, 16 | `ControlAgain`, `PlainTask`, `AsyncPromise`, `PromiseFlowingContext`, `PromiseAsValueTask` |
| P06 `SendLock` | `RabbitMqConfirmedChannel`'s DotNext `AsyncExclusiveLock` | `Waiters` 0, 15 | `ControlAgain`, `ProtoPromiseAsyncLock`, `Semaphore` |

What the arm names mean:

- `AsyncPromise`, `PromiseLayers`: ProtoPromise used inside the library only, awaited by the library's own code.
- `PromiseAsValueTask`: the public-API use. A public interface (`IOutboxPublisher`) still returns
  `ValueTask`, and the promise is handed out through `AsValueTask()`. A pending promise then takes a second pooled object.
- `PromiseFlowingContext`: the same as the promise arm, with `Promise.Config.AsyncFlowExecutionContextEnabled` on. The
  library would need that switch, because `Activity.Current` and logger scopes are AsyncLocals. **This is the arm that
  stands for a real adoption**; the arm without the switch is a lower bound that the library could not ship.
- `PromiseInnerLayer` (P03): only the internal channel layer is a promise; the publisher stays a pooled `ValueTask`.

Why P04 exists: the BCL's pooling builder caches one box per thread and one per core, with no setting to enlarge it
(checked in `PoolingAsyncValueTaskMethodBuilderT.cs` of dotnet/runtime on 2026-11-22). A box is returned on the thread
that reads its result. P01 completes everything on one thread, which is kind to that cache; P04 shows what it does when
completions arrive on another thread, as they do in production.

Case count: P01 42, P03 10, P04 12, P06 8, so **72 cases per round**.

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
git checkout bench/protopromise-guide
dotnet build Princz.Outbox.Benchmark -c Release -p:RunAnalyzers=false -v minimal
```

Remove any git worktree inside the repository folder first (`git worktree list`): a nested one gives BenchmarkDotNet
two projects with one name, and every case fails to build.

## Step 2: check that every case runs

The dry job runs each case once, without measuring. It takes a few minutes, because each case is its own process.

```bash
dotnet run -c Release --no-build --project Princz.Outbox.Benchmark -- --filter '*.P0*' --job Dry --buildTimeout 600 --artifacts artifacts/pp-dry
```

Expect 72 cases and no `Exception` in the log. A case that throws "The arm skipped work" in its cleanup is a broken arm,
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
MICRO_FILTER='Princz.Outbox.Benchmark.Micro.P0*' OUTBOX_MICRO_ROUNDS=10 MICRO_MAX_ROUNDS=10 bash ci/micro-measure.sh
```

- `MICRO_MAX_ROUNDS=10` lifts the script's limit of 6 rounds, which exists for the CI job's timeout.
- Add `MICRO_AFFINITY=12` (Linux, cores 2 and 3) or `MICRO_AFFINITY=81920` (Windows, step 4 of its guide) in front when
  the host has reserved cores.
- Leave `MICRO_BASE_COMMIT` unset: the dispatcher session compares the library before and after the micro audit, which
  says nothing about ProtoPromise, and skipping it saves its build and its rounds.
- Ten rounds, because `keep` and `reconsider` need ten; five only show a direction.
- **Time, estimated (not measured):** about 10 to 15 seconds per case with the micro schedule (8 warm-up and 16
  measured iterations of 200 ms, one launch), so 15 to 20 minutes per round and 2.5 to 3.5 hours for ten. One round at
  BenchmarkDotNet's default job took 22 seconds per case on the developer workstation.
- Run it inside `tmux` or `screen` on Linux. On Windows start it from a plain terminal with nothing else running, and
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

### Optional: hardware counters, and the arms interleaved

BenchmarkDotNet's hardware counters need Windows (ETW). There, run step 4 from an administrator Git Bash with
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
- Since 2026-12-02 (decision D7) the runner collects fully before every block, outside the measured window, as
  BenchmarkDotNet does before each iteration, and writes the gen0, gen1 and gen2 collections and the GC pause inside each
  block (`gen0` to `gc_pause_us`; `counters.py` shows gen0 per block). Without it, one class that leaves much promoted
  garbage behind (P02's token conversion, 85 to 190 MB) made every later gen0 collection 35 to 60 times as long, and
  only the arms that allocate paid: that was the 1.7 to 3.3 times slower `Control` of P03, P04 at 16 and P05 in run 1 of
  2026-12-02. `--no-collect` brings the old behaviour back. The columns count each generation alone.
  With a large default gen0 (the Linux VM's is about 150 MB) a 40 ms block starts from an empty gen0 and may contain
  no collection at all, so the time leaves out allocation's GC cost: read that from the bytes per operation or from
  BenchmarkDotNet. Times in CSVs from before the fix are readable only for arms
  that allocate nothing, or for classes measured before any class that allocates heavily.
- It needs `perf_event_paranoid` at 2 or less, or root. Run it on reserved cores like the rest.
- `--time-only` leaves the counters out and keeps the interleaving, for a host without them (a VM with no PMU, or
  Windows). `ci/micro-interleaved.sh` picks it by itself, runs `INTERLEAVED_LAUNCHES` launches (default 2) of both
  processes and writes `results/interleaved`; `INTERLEAVED_FILTER=P0` narrows it to these items.

### Optional: where the time goes, Ultra

[Ultra](https://github.com/xoofx/ultra) (4.4.1 of 2026-11-25, a dotnet global tool) is a sampling profiler over ETW on
Windows and perf events on Linux. Three things it gives that the runs above do not:

- the functions an arm spends its time in (a call tree per arm), so a slower promise arm shows whether the time is in
  ProtoPromise's pool, in the execution-context capture or in the benchmark's own code;
- with `--pmc`, the instructions, cycles and branch misses per function, from the same ETW sources as `MICRO_COUNTERS`;
- with `ultra report --offsets`, the code version each hot method ran in (`Tier0`, `OSR`, `Tier1`). A launch whose hot
  method stayed in `Tier0` or `OSR` is one explanation of a process's speed mode.

It does not measure time: 8,190 samples per second and the counter interrupts slow the process, so read shares, never
nanoseconds per operation, from a profiled run. BenchmarkDotNet starts a process per case, so profile the interleaved
runner, where one process holds every arm of a case:

```bash
dotnet tool install -g Ultra
ultra profile --pmc list     # the counters this machine has
cd Princz.Outbox.Benchmark/bin/Release/net10.0
ultra profile --elevate --duration 600 --pmc InstructionRetired,TotalCycles,BranchMispredictions -o p01 \
  -- dotnet Princz.Outbox.Benchmark.dll counters --filter P01 --time-only
ultra profile --elevate --duration 600 --pmc InstructionRetired,TotalCycles,BranchMispredictions -o p01-flowing \
  -- dotnet Princz.Outbox.Benchmark.dll counters --filter P01 --time-only --flowing
ultra report --compact --offsets p01.json.gz
ultra report --compact --focus 'P01_PublishStateMachine+<AsyncPromise>' p01.json.gz
```

- On Windows, name the program as a path that ends in `.exe` (`"C:\Program Files\dotnet\dotnet.exe"`): with plain
  `dotnet` Ultra 4.4.1 stops with "Executable path dotnet must end with .exe" (desktop run of 2026-12-02). Ultra writes
  its own log as `<output>.log`, so do not redirect the runner's output to that name.
- `--duration` is the longest the profile may take; its default of 120 seconds would cut a class short. The profile
  ends when the runner exits.
- `--elevate` asks for administrator rights with a UAC prompt; the runner itself is not elevated. From an
  administrator terminal leave it out.
- `--focus` takes part of a function's name. An arm is the state machine `P0n_Class+<Arm>d__N.MoveNext`, so
  `'P06_SendLock+<Control>'` gives the callers and callees of that arm.
- Without `--pmc-stacks` a counter sample is the function where the counter fired, without its callers, so an arm's
  count leaves out what its callees did. `--pmc-stacks` records the callers too and costs most of the trace.
- The hardware counters use the one `NT Kernel Logger` session of the machine, as `MICRO_COUNTERS` does: run one of
  them at a time. Ultra's guide says `DcacheMisses` and `CacheMisses` give no samples on a Zen 5 under Hyper-V.
- The profile opens in <https://profiler.firefox.com/>, which reads the file in the browser without uploading it.

Checked on 2026-12-02 on Linux (4-vCPU cloud VM, no PMU): profile, report, `--focus` and `--offsets` against P06 on the
runner in time-only mode. Not checked: Windows, and `--pmc` on any host.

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
- **P03**: does `PromiseLayers` (flowing or not) beat two pooled layers when the lock is pending, despite its
  `AsValueTask()` per message? `PromiseInnerLayer` shows whether promises are worth it where no public boundary is crossed.
- **P04**: does `Control` allocate more here than in P01 (the cache on the wrong thread)? If it does and the promise arms
  stay at 0 B, this is ProtoPromise's strongest case.
- **P06**: is `ProtoPromiseAsyncLock` faster than DotNext's lock uncontended (`Waiters` 0, the usual case) and when
  sixteen queue (`Waiters` 15)? Read `Waiters` 15 per acquire (divide by 16), and read it beside N26
  (`RabbitMqSendLockBenchmarks`, `Hold=Yield`), which holds the lock across an await: there `SemaphoreSlim` was slower
  than DotNext's lock on the desktop.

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
