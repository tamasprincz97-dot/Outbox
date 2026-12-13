# .NET 11 runtime async against the Stage 1 shared pool: benchmark plan (2026-12-09, revised after review)

## Question and the corrected premise

Stage 1 put `SharedPoolValueTaskMethodBuilder<>` on three publisher methods. The first draft of this plan assumed that a
method with `[AsyncMethodBuilder]` keeps the classic state machine when a project turns on runtime async. **That is
false.** A probe on SDK 11.0.100 (2026-12-09, `~/ra-probe-*` on WSL2) compiled three `ValueTask<int>` methods:

| Method | `runtime-async` off | `runtime-async=on` |
| --- | --- | --- |
| No attribute | state machine | runtime async (`MethodImplAttributes.Async`) |
| `[AsyncMethodBuilder(PoolingAsyncValueTaskMethodBuilder<>)]` | state machine | **runtime async: the builder is ignored** |
| The same plus `[RuntimeAsyncMethodGeneration(false)]` | state machine | state machine (pooling kept) |

Roslyn decides runtime async from `[RuntimeAsyncMethodGeneration]`, the feature flag and the return type only; the BCL
keeps its pooled methods classic by pairing the builder with `[RuntimeAsyncMethodGeneration(false)]` by hand. So
turning on runtime async silently removes every builder attribute in the library (79 in the library projects at the time, 78 at HEAD after 155fb1f
removed the builder from `OutboxNotifier.WaitAsync`; 138 in the repository), the Stage 1 pool included, unless each one is opted out. On .NET 11 with runtime async off (the
default for user code), the attributes work as on .NET 10.

The plan answers:

1. **Does Stage 1 still pay on .NET 11 without runtime async?** Shared pool against the BCL pooling builder on
   `net11.0`.
2. **What does turning on runtime async cost or gain, and in which form?** Three forms of a .NET 11 move: everything
   runtime async (the plain switch), every pooled method kept classic (the BCL's own pattern), and every pooled method
   kept classic except the three publishers. The last against the second decides whether the shared pool is still
   worth keeping on the publishers under runtime async.

Production hosts are Linux, so every run is on WSL2 (`Ubuntu-24.04`), with the services and settings of the Stage 1
gates.

## Arms

One source tree, branch `perf/net11-runtime-async` from `perf/protopromise-stage1` at `7345cbb`. Build properties, set
in `Directory.Build.props` (appended to `DefineConstants` and `Features`, never replacing them), so the library, the
tests and both harness hosts (`Outbox.Comparisons`, `Outbox.EndToEnd`, not in the solution) get the same setting:

- `OutboxPublisherBuilder` = `Bcl` | `Shared` (default): the builder on the three publisher methods.
- `OutboxRuntimeAsync` = `off` (default) | `all` | `keepPooled` | `keepPooledButPublishers`. Every method that has an
  `[AsyncMethodBuilder]` attribute gets `[RuntimeAsyncMethodGeneration(OutboxAsyncLowering.PooledRuntimeAsync)]` (or
  `...PublisherRuntimeAsync` on the three publishers), with the constants set per mode in one file and an internal
  polyfill attribute. **[Changed 2026-12-09, implementation (I1, I2)]:** the constants are named after the attribute's
  argument, `runtimeAsync` (`false` = classic state machine, builder kept), and one pair of files
  (`Princz.Outbox/Threading/OutboxAsyncLowering.cs` and `RuntimeAsyncMethodGenerationAttribute.cs`) serves every assembly (I3). With the argument `false` the attribute
  has no effect when runtime async is off; with `true` it makes the method runtime async even with the feature off, so
  `off` sets both constants to `false`.
- **[Added 2026-12-09, implementation (I4)]** `OutboxTargetFramework` = `net10.0` (default) | `net11.0`: the
  `TargetFramework` of every project in the graph of the hosts, the tests and `Princz.Outbox.Benchmark`. A global
  `-p:TargetFramework=net11.0` does not reach single-target project references (the build fails with NETSDK1005), so the
  projects read this property instead.

| Arm | TFM | Runtime async | Pooled methods | Three publishers |
| --- | --- | --- | --- | --- |
| `n10-bcl` | net10.0 | off | classic, pooled | BCL pooling |
| `n10-shared` (reference) | net10.0 | off | classic, pooled | shared pool |
| `n11-bcl` | net11.0 | off | classic, pooled | BCL pooling |
| `n11-shared` | net11.0 | off | classic, pooled | shared pool |
| `ra-all` | net11.0 | on | runtime async | runtime async |
| `ra-keep` | net11.0 | on | classic, pooled | shared pool, classic |
| `ra-keep-pubra` | net11.0 | on | classic, pooled | runtime async |

Third-party clients (NATS, Dekaf, RabbitMQ AMQP 1.0, Npgsql) stay classic in every arm; `Microsoft.Extensions.*` stays
at 10.0.0. (Corrected 2026-12-09, review B9: false for Dekaf. Dekaf 1.29.0 ships a `lib/net11.0` asset compiled with
runtime async, 599 runtime-async methods and 20 state machines against 619 state machines in `lib/net10.0`, and the
net11.0 arms load it, so every Dekaf cross-TFM comparison also compares two client builds. NATS.Client.Core 3.3.2 has
no net11.0 asset; RabbitMQ.AMQP.Client 1.4.1 ships net8.0 and netstandard2.0 only.) All arms build with SDK 11.0.100, each into its own `--artifacts-path` with its own restore, so no arm reuses
another arm's `obj` (the probe showed an incremental build keeping the old lowering after the feature changed).

**Arm check.** Each run records `RuntimeInformation.FrameworkDescription` and, by reflection over the loaded
`Princz.*` assemblies, the lowering of every method that has an `AsyncMethodBuilderAttribute` (state machine attribute
or `MethodImplAttributes.Async`), plus the transport's publisher method and `OutboxDispatcher`'s publish method by name.
The driver checks them against the arm's row above before the run counts; a mismatch stops the session.

## Lanes

Transports and rates are the Stage 1 ones: RabbitMQ AMQP 1.0 and NATS JetStream at 3,000 messages/s, Dekaf at 1,500.

| Lane | Tool | Measures | Per run |
| --- | --- | --- | --- |
| A. Publisher | `benchmarks/Outbox.Comparisons`, the `-confirmed-raw-p16` row, 8,192-byte payload, batch 100, 5 samples x 20 iterations | Allocated bytes per message, publisher throughput, CPU per message (new) | ~11 s |
| B. Paced end to end | `benchmarks/Outbox.EndToEnd`, the Stage 1 command (20,000 messages, 4 producers, publish parallelism 16) | p99 commit-to-handler, gen0/1/2, GC pause, screen, pool counters, CPU and allocated bytes per message (new, whole process) | ~11 s |
| C. Micro | BenchmarkDotNet `RuntimeAsyncBenchmarks` (below), in-process emit toolchain on every arm | ns/op, B/op | minutes |

Unpaced end-to-end throughput is not a lane: it is bound by PostgreSQL commits (about 2 ms per message), so the
publisher's lowering cannot move it. Lane A's publisher throughput replaces it.

**New harness fields.** `RunSnapshot` gains `Process.TotalProcessorTime` and `GC.GetTotalAllocatedBytes(true)`, taken
at the existing after-warm-up and final points; the report gives their deltas per admitted message. They cover the
whole process (producers, Npgsql, inbox, consumers), so the three methods' share is diluted; that dilution is the
detection floor and is stated with the results. Lane A gets the same two figures over its measured iterations.
**[Changed 2026-12-09: I8]**

**Micro cases (lane C).** Each case is a `ValueTask<T>` method shaped like a publisher, awaiting an acknowledgement.
The benchmark method runs N = 1,000 awaits of the case inside one async loop (`OperationsPerInvoke = 1000`), so under
runtime async the case is awaited by a runtime-async caller, and the boundary into BenchmarkDotNet is paid once per
invoke. The micro project is built per arm like the rest, so each case's lowering follows the arm; `GlobalSetup`
records it. **[Changed 2026-12-09: I5, I6, I7]**

| Case | Shape | Why |
| --- | --- | --- |
| M1 | Awaits an already completed `ValueTask<T>` | Synchronous completion |
| M2 | Awaits an `IValueTaskSource<T>` completed by a dedicated thread (the existing `DeliverySource` completer) | The publisher's real shape |
| M3 | M2 through two and through four awaited `async ValueTask<T>` layers | Await fusion across a chain |
| M4 | 16 calls started, their `ValueTask`s stored, then awaited | Publish parallelism 16: stored `ValueTask`s |
| M5 | M2 that throws after resuming, caught by the caller | Exception path |
| M6 | M2 with an `AsyncLocal<T>` set before and read after the resume, and `Activity.Current` the same | Context flow: assertion plus cost |

## Procedure

- **Build first**, all seven arms, then run only built binaries. No other `dotnet` process runs during the session.
- **Warm-up.** One discarded run per lane and transport before the A/A pairs. **[Changed 2026-12-09: I9]**
- **A/A.** For each compared pair below, an A/A pair of the arm the comparison is read against.
- **Order.** Seven rounds per lane and transport; each round runs all seven arms once, in an independent random
  permutation (seed recorded in the log), so no arm has a fixed predecessor. A `CHECKPOINT` and a 5-second idle gap
  separate end-to-end runs.
- **Disturbed runs.** A lane B run with `CheckpointsInWindow > 0` or `Disturbed = true` is rerun (at most three
  attempts; a third failure marks the cell inconclusive).
- **Screen.** Every lane B run must pass the screen. If the reference arm fails it in a round, that transport steps
  down by 500 messages/s and starts again, as in Stage 1; a failing other arm counts as a screen failure for that arm. **[Changed 2026-12-09: I9]**
  A rate the reference stepped down from is never analysed. If no rate survives down to the 500 messages/s floor, or
  the session stops before the next rate's first round, lane B has no decision rate and Q1/Q2 are inconclusive. A run
  whose workload deadline expires with messages unfinished after some settled is overload: it counts as a screen
  failure for its arm and as a reference failure for the step-down. An unattributable timeout withholds a positive
  verdict. A crash or broker error is a missing run. **[Changed 2026-12-13: PR 40 review P1a/P1b]**
- **Services.** The `outbox-comparisons-*` containers as in Stage 1.

## Analysis (fixed before the runs)

Per transport, metric and comparison, the effect is the median over seven rounds of (arm minus comparison arm), paired
by round. The noise is the larger of the comparison arm's A/A difference and half the larger of the two arms' ranges.

Comparisons:

| # | Arm against | Question |
| --- | --- | --- |
| C1 | `n11-shared` against `n11-bcl` | Q1: Stage 1 on .NET 11 without runtime async |
| C2 | `n11-shared` against `n10-shared` | What the .NET 11 runtime alone changes |
| C3 | `ra-keep` against `n11-shared` | Cost of turning runtime async on with pools kept |
| C4 | `ra-all` against `n11-shared` | Cost of the plain switch (all pools lost) |
| C5 | `ra-keep-pubra` against `ra-keep` | Q2: shared pool against runtime async on the publishers |

- **Regression or improvement** (all comparisons): allocation per message (lane A) is the primary metric; lane A CPU and
  throughput and lane B p99, gen0, pause, CPU and screen failures are guard rails. A metric moves when its median effect
  exceeds the noise and at least 6 of 7 paired effects share the sign (the 6-of-7 part alone is 12.5% per test, two-sided, under no effect; corrected 2026-12-09, review B9: was "about
  6%").
- **Q1 adopt rule** stays the Stage 1 rule: saving at least 50 B/message and above the noise, no guard rail regresses.
  **[Changed 2026-12-09: I10]**
- **Q2 equivalence rule**, per transport: runtime async on the publishers is **at least as good** only when lane A's
  allocation is no more than 25 B/message higher in at least 6 of 7 pairs, lane A CPU and lane B CPU per message are no
  more than 3% higher, lane B p99 is no more than 10% higher, and no guard rail regresses. **Worse** when any metric
  regresses by the rule above. Otherwise **undecided**. The pool code goes at a .NET 11 move only if all three
  transports are at least as good; otherwise the publishers keep the pool with
  `[RuntimeAsyncMethodGeneration(false)]`. **[Changed 2026-12-09: I11]**
- The micro lane explains the end-to-end results; it decides nothing.

## Implementation notes (added 2026-12-09)

Changes against the plan above, each marked where it applies. The driver is `benchmarks/net11-runtime-async/matrix.py`,
the analysis `benchmarks/net11-runtime-async/analyze.py`, the arm check `benchmarks/net11-runtime-async/ArmCheck.cs`.

| # | Change | Why |
| --- | --- | --- |
| I1 | Constants `OutboxAsyncLowering.PooledRuntimeAsync` and `PublisherRuntimeAsync` instead of `KeepPooled` and `PublisherClassic` | The attribute's argument is `runtimeAsync`; a constant named `KeepPooled` would have to be `false` to keep the pool |
| I2 | `off` passes `false` to every method | A probe on SDK 11.0.100 (2026-12-09): `[RuntimeAsyncMethodGeneration(true)]` lowers the method as runtime async even without `runtime-async=on`; a `const bool` argument works, and so does an attribute type seen through `InternalsVisibleTo` |
| I3 | One polyfill file and one constants file (`Princz.Outbox/Threading`), compiled into `Princz.Outbox` and linked into `Princz.Outbox.Abstractions` and `Outbox.Comparisons`; the other assemblies see `Princz.Outbox`'s copy through `InternalsVisibleTo` | A copy per assembly would give CS0436 (or CS0433 in the test project) wherever an assembly sees another's internals |
| I4 | `OutboxTargetFramework` property; the switches are turned into constants and the feature in `Directory.Build.targets`, the defaults stay in `Directory.Build.props` | `-p:TargetFramework` does not reach project references; `TargetFramework` is not yet set when `Directory.Build.props` is read. Each assembly also records its switches as `AssemblyMetadata`, which the arm check compares |
| I5 | Lane C: `Bcl` and `Shared` case variants carry the publishers' constant (`PublisherRuntimeAsync`), `Plain` variants and the benchmark methods no attribute | So per arm a case is lowered as the arm lowers the three publishers, and `Plain` shows what runtime async does with no builder |
| I6 | Lane C: an own acknowledgement source with a completer thread (P04's spin handshake); its flag goes up in `OnCompleted`, so every await suspends | `DeliverySource` has no completer thread and cannot tell when its continuation is registered. The completer resumes inline, so after the first resume the loop runs on the completer thread |
| I7 | Lane C filter: `RuntimeAsyncBenchmarks`, the `ControlGeneric` and `SharedPoolGeneric` arms of P01 and P04, all of P07 | P01 and P04 have 54 and 16 cases in all; their Stage 1 arms are the ones this plan reads |
| I8 | Lane A CPU: `Environment.CpuUsage.TotalTime` (process CPU) around each measured iteration, reported as `CpuMicrosecondsPerOperation` in samples.json; the lowering in arm.json next to it | `Environment.CpuUsage` allocates nothing, so the allocation figure of the same window stays clean. Lane B uses `Process.TotalProcessorTime` as planned (`report.cpu`, `report.arm`) |
| I9 | Warm-up runs the reference arm `n10-shared`. The screen step-down applies when the reference arm fails the screen in an A/A or round run; the floor is 500 messages/s | The plan names neither; Stage 1 started every transport at 3,000 with a floor of 1,500, which leaves Dekaf (1,500) no step |
| I10 | Q1: also at least 6 of 7 pairs save (the general rule; Stage 1 required all 5) | The Stage 1 rule had five pairs |
| I11 | Q2: "no more than 3% (10%) higher" is the median of the paired relative differences. "Worse" for allocation means it regresses by the rule and its median effect exceeds 25 B/message; for the guard rails, any regression | A regression inside the 25 B margin is what the margin allows |
| I12 | Each arm builds with `-p:UseSharedCompilation=false -nodeReuse:false` and the driver shuts the build server down, so no `dotnet` process lingers into the runs | The procedure allows no other `dotnet` process during the session |

## Risks

| Risk | Handling |
| --- | --- |
| Third-party clients stay classic (corrected 2026-12-09, review B9: not Dekaf, whose net11.0 asset is runtime async) | Stated in the result; in production a net11.0 app loads the same Dekaf net11.0 asset, even with today's net10.0 package |
| Whole-process CPU and allocation dilute the three methods' effect | Lane A isolates the publisher; lane B is the guard |
| Multi-second stalls seen in 60,000-message runs | 20,000-message runs, disturbed-run rule, screen recorded |
| SDK 11 builds the net10 arms too | Same compiler everywhere; Stage 1's numbers (SDK 10.0.404) are not compared directly |
| BenchmarkDotNet 0.15.8 has no .NET 11 moniker | In-process emit toolchain on every arm |
| Session length | About 7 arms x 3 transports x 2 lanes x (7 rounds + A/A + warm-up) x ~11 s, plus gaps: about 1.5 h, plus lane C about 1 h |
