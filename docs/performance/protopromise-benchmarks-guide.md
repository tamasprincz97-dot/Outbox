# Running the ProtoPromise benchmarks on another machine

How to measure items P01, P03, P04 and P06 (ProtoPromise against `Task` and `ValueTask`) on a quiet machine, and how to read what
comes out. [The Windows desktop section](#the-short-path-on-the-windows-desktop) records the historical run sequence.
The evaluation they serve, with its hazards and the leads so far, is
[protopromise-evaluation-2026-11-22.md](protopromise-evaluation-2026-11-22.md).

For the [internal-copy plan](protopromise-vendoring-plan-2026-12-06.md), start with [Step 0 on WSL2](#step-0-profile-the-shipped-publishers-on-wsl2).
The Windows short path and micro commands below describe the earlier ProtoPromise evaluation.

P02 (phase deadline) and P05 (inbox delivery) were dropped on 2026-12-02 by decisions D2 and D5 of
[protopromise-results-2026-12-02.md](protopromise-results-2026-12-02.md); their classes are removed and the
numbers of their earlier runs stay in that page and in `data/protopromise`.

The items are ordinary micro A/B classes (`Princz.Outbox.Benchmark/Benchmarks/Micro/ProtoPromiseBenchmarks.cs`), so
everything in [benchmarks/Outbox.Micro/README.md](../../benchmarks/Outbox.Micro/README.md) applies: one class per item,
`Control` is the library's code today, every other method is a candidate, `ControlAgain` is the A/A arm, rounds are the
repetitions and `micro.py` judges the per-round ratios. This guide adds what is particular to these four items.

## Step 0 profile the shipped publishers on WSL2

The owner starts these runs. Finish Ubuntu's first-start setup, install the .NET 10 SDK and
[`dotnet-trace`](https://learn.microsoft.com/dotnet/core/diagnostics/dotnet-trace), and check out
`docs/protopromise-vendoring-plan` in the Ubuntu filesystem. Before building, check for active `dotnet` processes
running `Outbox.EndToEnd`, `testhost`, or `Outbox.Benchmark`. Use the local disposable benchmark services.

### Set the detection limit

Record the commit, SDK and runtime, GC mode, broker, payload, offered rate, and dispatcher settings. Choose the smallest
allocation saving that would justify Stage 1, expressed in **box bytes per completed message**, before profiling.
Start with the five default publisher and dispatcher configurations below. If a distinct production configuration
matters to the decision, record and measure it as a separate cell.

Calibrate allocation tracing with P01's pending `Control` at 16 in flight. Its boxed `PooledAt` state machine should
appear with a resolved type and a managed allocation stack. For a profiler smoke pass, the built benchmark can run
in one process using this command from the repo root after a Release build. The runner visits several P01 cases and
arms, including the pending `Control`. Identify its box type so that allocations from the other arms stay out of the
positive control.

```bash
mkdir -p artifacts
pp_results=$(mktemp -d "$PWD/artifacts/step0.XXXXXX")
dotnet build Princz.Outbox.Benchmark -c Release -p:RunAnalyzers=false
dotnet-trace collect --profile gc-verbose --output "$pp_results/p01.nettrace" --show-child-io -- \
  dotnet Princz.Outbox.Benchmark/bin/Release/net10.0/Princz.Outbox.Benchmark.dll \
  counters --filter P01 --time-only --blocks 3 --block-ms 40
```

`gc-verbose` uses sampled allocation events. The [E15 profile](experiments-2026-11-11-e15.md#what-is-left-and-why)
sampled roughly every 100 kB. Use the sampling scale on the current tool and runtime to size each workload. For example,
a threshold of 10 B/message over 200,000 completed messages represents about 2 MB of box allocations, or about twenty
100 kB intervals as a sizing check. Establish sensitivity at the chosen scale with a known allocation signal in the
same capture setup and comparable background allocation, or a direct type-specific allocation measurement. A strong
P01 signal confirms the type is visible. Detection at a much smaller rate needs its own evidence.

### Capture and read the allocation profiles

From the Ubuntu checkout, start the services and build the end-to-end harness in Release. The following example
uses the `pp_results` directory created above. Set the message count and timeout to the planned workload size and
duration before collecting. Each invocation writes its own trace and report.

```bash
docker compose -f benchmarks/compose.yml up -d --wait pg rabbit kafka nats
dotnet build benchmarks/Outbox.EndToEnd -c Release
pp_e2e_dll="$PWD/benchmarks/Outbox.EndToEnd/bin/Release/net10.0/Outbox.EndToEnd.dll"
pp_messages=200000
pp_timeout=1800

for pp_broker in rabbitmq rabbitmq-amqp10 kafka kafka-dekaf jetstream; do
  dotnet-trace collect --profile gc-verbose --output "$pp_results/$pp_broker.nettrace" --show-child-io -- \
    dotnet "$pp_e2e_dll" --broker "$pp_broker" --messages "$pp_messages" --warmup 500 \
    --publish-parallelism 16 --batch-size 100 --batch-publish 0 --offered-rate 0 \
    --dispatch-trace-every 1000000 --run-timeout-seconds "$pp_timeout" --drain-timeout-seconds "$pp_timeout" \
    --output "$pp_results/$pp_broker.json" || break
done
```

Set `--drain-timeout-seconds` as well as the run timeout. Its 60-second default stops the run with exit 134 when the
inbox cannot settle the cohort in time. On the 2026-12-07 WSL2 run the profiled inbox settled 218 to 279 messages/s,
so 200,000 messages needed 12 to 15 minutes ([results](protopromise-step0-results-2026-12-07.md)).

This example uses one concurrent dispatch batch and the harness's closed-loop workload. Change the workload explicitly
if the owner is screening a different operating point. The sparse dispatcher trace provides the UTC measurement start
after warm-up. In the report use `dispatchTrace.measurementStartedUtc` and the measured cohort's final
`results[].acknowledgedAtMs` to delimit the main allocation window. Check reconciliation and trace health, including
dropped events and stack resolution. Examine allocations around the end of the window separately if sends extend into
drain. Collect performance verdicts in the unprofiled pairs.

For each covered cell, save the raw trace and report. The `.nettrace` files can be opened in
[PerfView](https://github.com/microsoft/perfview) on Windows. Use the allocated box type and its allocation stack to map
the generated state machine to the production builder-annotated method. Record sampled hits, estimated box bytes by
method, and their sum per completed message using `report.firstBusinessHandlerEntries` from the matched, reconciled
cohort. Keep startup, warm-up, and shutdown out of the estimate. The profile samples cache misses. If the decision
needs a suspension rate that includes box reuse, measure incomplete awaits separately with benchmark-only diagnostic
instrumentation.

Treat a trace with no hits as a non-detection. Record the demonstrated detection limit and classify the cell as
inconclusive if the limit or measurement uncertainty leaves the chosen minimum unresolved. Increase the volume or
use a direct measurement before closing the copy work. A repeatable allocation at or above the chosen minimum
identifies a workload for Stage 1. List the methods responsible for its box allocations in the allowlist. The result
applies to the measured configurations of the five publishers. [Plan and decision rules](protopromise-vendoring-plan-2026-12-06.md#3-step-0-measure-the-shipped-paths-misses-no-new-library-code) ·
[End-to-end harness](../../benchmarks/Outbox.EndToEnd/README.md#interpret-the-results)

## Stage 1 measure the shipped-path pairs

After the correctness and micro gates, the owner runs the same baseline and candidate builds through two comparisons
on WSL2. Start each comparison with an A/A pair, then run five baseline/candidate pairs with alternating order.
Set the per-cell margins and paired verdict rules before running. Use the same broker, workload and runtime settings
for both builds.

| Metric | Run and output |
| --- | --- |
| First business handler entries per second and commit-to-first-handler p99 | Run the actual publisher through `Outbox.EndToEnd`, with profiling off. Read `report.firstBusinessHandlerMessagesPerSecond` and `report.producerCommitToFirstHandlerMs.p99` from reconciled reports at matched offered rates. Use the harness's offered-rate screen if comparing maximum sustainable throughput. |
| Managed bytes per message | Run the shipped publisher through the matching `Outbox.Comparisons --publishers` row. Divide `AllocatedBytesPerOperation` by `BatchSize` in each `samples.json` cell and compare matched payloads and batch sizes. The allocation boundary includes managed work on both publisher and consumer threads. |

Use the following publisher row names in `OUTBOX_COMPARISON_PUBLISHERS`, one row per invocation, with the
`--samples 5 --iterations 20 --output <fresh-directory>` pairing recipe. Keep the layered RabbitMQ row for diagnosis.

| `Outbox.EndToEnd --broker` | `OUTBOX_COMPARISON_PUBLISHERS` |
| --- | --- |
| `rabbitmq` | `RabbitMQ.Client-confirmed-raw-p16` |
| `rabbitmq-amqp10` | `RabbitMQ.AMQP.Client-confirmed-raw-p16` |
| `kafka` | `Confluent.Kafka-confirmed-raw-p16` |
| `kafka-dekaf` | `Dekaf-confirmed-raw-p16` |
| `jetstream` | `NATS.JetStream-confirmed-raw-p16` |

Hardware counters are optional and serve the later instruction report. On WSL2, `counters --filter P06` can check whether
the host exposes them. For the Stage 1 comparison, the planned runner change puts `PooledBox`, `PromiseFlowingContext`,
`Control` and `ControlAgain` together in flowing mode. The unmodified runner currently selects only `Control` and
`PromiseFlowingContext` in that mode. Report unavailable PMU counts as unavailable and judge P04 on time and allocation.
[Publisher lane](../../benchmarks/Outbox.Comparisons/README.md#the-protopromise-pair-decision-d4) ·
[End-to-end metrics](../../benchmarks/Outbox.EndToEnd/README.md#interpret-the-results)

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

- `AsyncPromise`: an internal promise awaited directly.
- `PromiseLayers` (P03): both publisher layers are promises and the outer promise is converted with `AsValueTask()`.
- `PromiseAsValueTask`: the public-API use. A public interface (`IOutboxPublisher`) still returns
  `ValueTask`, and the promise is handed out through `AsValueTask()`. A pending promise then takes a second pooled object.
- `PromiseFlowingContext`: the same as the promise arm, with `Promise.Config.AsyncFlowExecutionContextEnabled` on. The
  library would need that switch, because `Activity.Current` and logger scopes are AsyncLocals. **This is the arm that
  stands for a real adoption**; the arm without the switch is a lower bound that the library could not ship.
- `PromiseInnerLayer` (P03): the pooled `ValueTask` publisher directly awaits the channel promise. Use P03's
  `PromiseFlowingContext` to measure the two promise layers with flow enabled and the public bridge in place.

Why P04 exists: the BCL's pooling builder caches one box per thread and one per core, with no setting to enlarge it
(checked in `PoolingAsyncValueTaskMethodBuilderT.cs` of dotnet/runtime on 2026-11-22). A box is returned on the thread
that reads its result. P01 completes everything on one thread, which is kind to that cache; P04 shows what it does when
  completions arrive on another thread, as they do in production. P04 consumes the results on the initiating thread,
  which returns the boxes to that thread's cache.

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
- **P04**: does cross-thread completion change the time or allocation comparison at matched in-flight counts?
  The initiating thread consumes the completed results in both P01 and P04.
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
