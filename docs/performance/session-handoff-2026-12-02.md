# Session handoff, 2026-12-02

> **Superseded (note added 2026-12-02, evening).** The body below is kept as written; much of its state has changed:
>
> - The E2 work (`9da333c`) and the benchmark patch of section 6 (`c45c166`) reached `main` through PR #25, merged at
>   `7eca285`. PR #24 was not merged as such. v0.1.0 is tagged at `7eca285` and is on nuget.org.
> - CI is GitHub Actions (standard `ubuntu-24.04` runners) since `8c232e9`; Latchkey cannot run jobs. The Latchkey steps
>   in sections 1, 8 and 9 (`micro.yml` on `large`, `counters.yml` on `xlarge`, manual Latchkey runs) no longer apply.
> - The ProtoPromise results are on the branch stack of PRs #26 and #27, not only on `origin/protopromise-quiet-run`.
> - D6 (owner, 2026-12-02, `1315831`): production is mostly Linux, so a quiet Linux host decides questions of time and
>   the Windows workstation does not. Read section 9's "the decisive run is the owner's Windows workstation" in that light.
> - The two Windows-only files of section 2 (`benchmarks/desktop-host.ps1`, `remaining-runs-windows-guide.md`) are still
>   in no ref.
>
> Start from [handover-2026-12-02-continuation.md](../handover-2026-12-02-continuation.md) and
> [handover-2026-12-02-protopromise-desktop.md](../handover-2026-12-02-protopromise-desktop.md) instead.

Everything a later session needs from the cloud session of 2026-12-02 (branch `ccr-ad753e8f-o33xr5`, PR #24). That session took
over three earlier sessions, merged their work, and changed the library so a hung publish holds only its own lane (E2).
Later it collected every ProtoPromise measurement into one table and a dashboard, added a hardware-counter workflow, and
moved the micro workflow to a larger runner with an interleaved pass (section 9). Nothing below depends on the
conversation that produced it.

## 1. State at handoff

| What | State |
|---|---|
| `main` | `88d7bf1`: PR #23 (NATS test fix) and PR #22 (0.1.0, nuget.org only) merged |
| Branch `ccr-ad753e8f-o33xr5` | **PR #24** (https://github.com/tamasprincz97-dot/Outbox/pull/24), open, no reviews, no conflicts. History rewritten on 2026-12-02 into four commits by Tamas Princz: `e9f051d` E2 (library and tests), `80ec6c1` CI (micro workflow, interleaved pass, PMU probe), `a9fd2f9` ProtoPromise data, then this handoff. The old commits are on the local branch `backup-before-rewrite` of the session's container only |
| Latchkey CI on PR #24 | **no tests have run on any of its commits.** Before the rewrite: one head got "no workflow file matched the event" and a second attempt never reported; another was refused by the plan (`micro.yml` `timeout-minutes` above Latchkey's limit of 180, fixed in `80ec6c1`); the last four heads got no checks at all. Check the PR head's checks before merging |
| Full test suite on the E2 code (`e9f051d`, same tree as before the rewrite) | **1,467 of 1,467 pass** (12 min 8 s, Release, Docker). The first E2 version failed only `OutboxWorkerAllocationTests.WarmWakeAndDrain_StaysWithinTheCancelableWaitBudget` (3 cases, 233-242 B per wake), which the review fixes in the same commit address (section 4) |
| Targeted tests on `e9f051d` | 197 of 197 pass (drain, chained read, dispatcher, allocation, background service, notifier); the drain and allocation classes 10 of 10 repeats |
| Benchmark-only changes | not committed; in `git stash` on this container and in [session-handoff-2026-12-02-benchmark-dry-job.patch](session-handoff-2026-12-02-benchmark-dry-job.patch) (section 6) |

**Next steps, in order**

1. Subscribe to PR #24's activity (nobody is subscribed now). Get Latchkey CI to run on its head and pass: `tests.yml` (both layouts, `benchmarks-dry`, `masstransit-floor`),
   plus `micro.yml` (its commits carry `[benchmark-micro]`: about 2h30m on `large`) and `counters.yml` (the `xlarge` PMU
   probe). If CI still does not start, open the run from the PR's Latchkey check, or run the workflows by hand
   (`latchkey workflows run tests.yml --ref ccr-ad753e8f-o33xr5`). Then review and merge. The CI commits (section 9) are
   unrelated to E2: split `80ec6c1` and `a9fd2f9` into their own PR first if the PR should stay about E2.
2. In Latchkey: run **Publish to nuget.org** with version `0.1.0` (PR #22 is merged; the MassTransit floor job passed on
   merged `main`, section 3).
3. Decide on the benchmark patch (section 6) and the open items (section 8).

## 2. Sessions taken over

| Session | Where it ran | What was left | Done here |
|---|---|---|---|
| "Outbox integration in batchqr" | owner's Windows desktop (`C:\Users\TamásPrincz\source\repos\Outbox-perf`) | uncommitted NATS test fix; question: commit it on `fix/nats-listener-jetstream`? CI/benchmark/improvement reports from three subagents | fix rebuilt and verified here, PR #23, merged |
| "Outbox NuGet publication" | cloud | PR #22 waiting on CI; `masstransit-floor` failed (advisory) on `506c336` | floor reproduced on merged `main`: passed; PR #22 merged on the owner's request |
| "VPS benchmark guide and commands" | owner's Windows desktop | `benchmarks/desktop-host.ps1` and `docs/performance/remaining-runs-windows-guide.md`, **uncommitted** in the worktree `vps-benchmark-guide-773a20` under the owner's `C:\Users\tamas\source\repos\Outbox` checkout; question: commit and push? | **not done**: no cloud session can reach that folder, and messaging that session needs the owner's approval on a trusted device. The owner should open that session and answer "Commit and push" |

## 3. Merged to `main`

- **PR #23** (`abc1921`, merge `99fb29f`): `NatsWireFormatConsumerTests.WolverineNatsListener_ConsumesStoredJsonAndMetadata`
  listened with a core NATS subscription, which misses a message published before the server registered it (35 s
  `TaskCanceledException` on `tests(layout=SingleTable)`). Now `ListenToNatsSubject(subject).UseJetStream(streamName)
  .DeliverFrom(ConsumerConfigDeliverPolicy.All).ProcessInline()`. Verified: all 36 NATS tests pass against
  `nats:2.15.3-alpine`; the test passed 15 of 15 in a row.
- **PR #22** (merge `88d7bf1`): versions restart at 0.1.0, nuget.org is the only package source, the GitLab feed workflow
  `publish-packages.yml`, `ci/publish.nuget.config` and the secrets `OUTBOX_FEED_URL` / `OUTBOX_FEED_CREDENTIALS` are gone.
  Merged before CI had run on its head `3b65d7b`. Checked afterwards: `ci/test-masstransit-floor.sh` on merged `main`
  passed, 1,461 of 1,461 tests in 13 min 36 s (the advisory failure on `506c336` did not repeat).

## 4. E2: a hung publish holds only its own lane (`e9f051d`)

**Problem (R9, `docs/performance/unmeasured-items-results-2026-11-27.md` section 4.9).** `OutboxPipeline.Drain.RunAsync`
waited for all lanes; `OutboxBackgroundService` read the notifier again only after the drain ended; a drain started its
other lanes only after its first batch had published and saved. One hung batch held back every other row for up to
`PublishBatchTimeout` (R9 `--stall first`: 2,008 ms with a 2 s stall). The test
`ARowCommittedWhileOneLaneHangs_IsNotClaimedUntilTheHangEnds` pinned that, with the note "Task E2 flips this".

**Design, `ConcurrentBatches` above 1 only** (one lane, `OutboxPipeline.DrainAsync(CancellationToken)` and the public
`DispatchAsync` keep the old wave path, `RunWaveAsync`):

- `OutboxWakeRelay` (new, `Princz.Outbox/Outbox/BackgroundService/OutboxWakeRelay.cs`): the worker's only reader of
  `IOutboxNotifier`, one long-lived loop. A wake goes to the attached drain (`IOutboxWakeSink.OnWake`) or, with none, to
  the worker through a reused `IValueTaskSource`. `Attach` hands over a wake that arrived before the drain attached. It
  yields before its loop; a notifier failure is kept and rethrown by the worker's next wait.
- `Drain.RunRelayedAsync` (coordinator): each lane holds a slot only until it ends; slots are tracked in `_active`,
  `_ended`, `_running` under the drain's lock; the coordinator waits on a reused `ManualResetValueTaskSourceCore`
  (`_changed`, `_armed`), signalled by a lane ending, a fan-out, a wake or the grace timer.
- Full read: `OutboxDispatcher.DispatchAsync` takes an `IOutboxFullReadObserver`; a read that comes back full calls
  `OnFullRead` (inside the batch's `try`, before publishing), which fills every free slot. Not after a full batch that made
  no progress (`_fullWithoutProgress`, kept from drain to drain, cleared by a batch that acknowledged or retried
  something): otherwise rows of unknown types were read in a loop.
- Wake during a drain: the next lane that comes back partial reads once more (`TakeWaitingWake`, only while reads are
  allowed); if none does within `WakeGrace` (50 ms; one reused `Timer`, created without the drain's execution context), a
  free slot serves it. The drain ends when no lane runs; an unserved wake goes back to the worker as `MayHaveMore`, so
  drains are counted and logged as before and a drain's int totals stay bounded under steady traffic.
- Fan-out kept while a slot has ended but is not collected yet (`_running < count`), dropped when every lane runs.

**Tests** (`Princz.Outbox.Test/TestCases/OutboxDrainAndMetricsTests.cs`), each seen failing before its fix:
`ARowCommittedWhileOneLaneHangs_IsClaimedByAnIdleLane` (renamed and flipped), `AWakeDuringAHungFirstRead_StartsAnotherLane`,
`AFullFirstBatchThatHangs_DoesNotHoldBackTheRestOfTheBacklog`, `FullBatchesOfUnknownTypes_AreNotReadInALoop` (before the fix:
10,005 reads in 0.5 s with 4 lanes), `WakesCloseTogetherDuringAHang_ShareARead` (before the grace: 5 reads),
`AWakeWhileEveryLaneIsBusy_IsServedWhenALaneFrees`. Changed: `OutboxWorkerAllocationTests.Wake` expects `2 + lanes` reads per
busy wake with more than one lane (the store and publisher there complete at once, so the first lane reads every full batch
and one partial one; the old count included one empty read per other lane).

**Measurements.** `benchmarks/Outbox.Gates` stall arm (`dotnet Outbox.Gates.dll stall ...`, `ConcurrentBatches` 4, batch
100, 512 B, 2 s stall), PostgreSQL 17.11 in Docker, 2-vCPU cloud container, head against `88d7bf1` built from a second
worktree, builds alternated. Final code (`e9f051d`):

| Arm | `main` (`88d7bf1`) | E2 |
|---|---|---|
| `--stall first`: wake to first other batch confirmed, min / median / max of 5 | 2,008.9 / 2,012.3 / 2,012.8 ms | 6.0 / 6.2 / 9.1 ms |
| `--stall every --rate 2500 --every 10000`, batches without a stall, p50 (two runs each) | 124, 121 ms | 10, 10 ms |
| same, p99 | 1,974, 1,973 ms | 64, 64 ms |
| same, p99.9 / max | 2,007-2,006 / 2,014-2,015 ms | 138-132 / 164-154 ms |
| same, fresh reads per second | 210.4, 205.2 | 298.2, 299.9 |
| capacity without a stall (`--stall every`, no rate), three alternating pairs | 5,474 / 5,286 / 5,011 msg/s | 5,187 / 5,652 / 5,209 msg/s |

Capacity ratios head/base: 0.95, 1.07, 1.04, no consistent difference on that host. Intermediate versions, for the record:
without the grace, reads per second were 461-482 against 97-116 (4.5 times) and capacity ratios 0.929, 0.933, 0.931 (7% less);
with the grace but before the review fixes: first 7.7 ms median, every p50 10-11 ms, p99 63-66 ms, reads 259-277 against
178-180, capacity ratios 0.96, 1.12, 1.04. Before the full-read fan-out (first version), `--stall first` still gave 2,007 ms
median: the backlog is committed with one signal, so only a fan-out at read time helps.

**Review** (independent subagent, read-only; all taken except as noted): critical, unknown-type tight loop, fixed and
tested; important, a fan-out dropped when its slot had ended but was not collected, fixed; important, a relayed drain could
run for days under steady traffic (int totals, logging per drain), fixed by ending the drain when no lane runs; minor:
`TakeWaitingWake` after a stop, timer execution context, relay start on the host's thread, `OnFullRead` outside the `try`,
byte-order marks added by the edit script: all fixed. Not changed: `WakesCloseTogetherDuringAHang_ShareARead` depends on
20 ms gaps against the 50 ms grace (stable in all runs here; on a coarse-timer host consider wider margins); a notifier
failure now surfaces after the current drain ends rather than at once.

Docs updated: `docs/performance/options.md` (bounded overlapping dispatch batches), `docs/performance/release-notes.md`
(entry "Changed (worker, E2)" at the top of 0.1.0).

## 5. Findings from the earlier sessions' reports (CI and benchmarks)

What CI trusts: allocation numbers. What it does not: throughput (one 2-vCPU machine shared with PostgreSQL, RabbitMQ,
Kafka and NATS; relative throughput on identical code varied 0.13x to 7.6x).

| Pipeline | What it does | Last result known |
|---|---|---|
| `compare` (benchmarks.yml) | about 418 cells, 3 samples; fails only on allocation (+10% and +2 KB on the lowest sample, then a recheck) | failed twice on PR 16: `endtoend/PrinczDispatcher-p16` 8 KiB x 100, 83,885 to 95,384 B/op; the 8 KiB read cells flip between runs |
| `gates` | 10 rounds, paired, 5% threshold | job passed |
| `micro` | 5 rounds of the micro items | 41 faster, 8 no difference, 10 slower, 2 not judged; 5 rounds took 2 h 29 min against a 180 min limit (the comment estimating 158 min for 10 rounds is wrong) |
| `benchmarks-dry` | every benchmark once | about 21 min |

Results quoted there: save to the outbox about 2x Wolverine at batch 100 and 7% slower at batch 1; 1.4-1.9 KB per operation
against 0.7-3 MB per batch of 100 for Wolverine; end to end 101-194% faster than Wolverine's native outbox; complete 27-53%
behind Wolverine at 512 B (mark-processed mode on CI; the 10-round run has delete-on-complete level with Wolverine, 1.11x);
throughput at 512 B x 100: NATS about 10.7k msg/s, Kafka (Dekaf) 10.1k, Kafka (Confluent) 8.8k (2.2k with a 5 ms linger),
RabbitMQ 7.8k. Contradiction: the micro run marks M18 slower although `9ce11fa` applied it.

CI suggestions not done: fold the publish job into `tests.yml` (moot now that `publish-packages.yml` is deleted by PR #22);
a commit marker to accept a known allocation increase and warnings for the noisy 8 KiB cells; correct the `micro.yml` timeout
comment; run `benchmarks-dry` on PRs only when benchmark code changes; NuGet cache in `tests.yml`; timing assertions such as
`KafkaDekafOutboxPublisherTests.cs:292` (under 1 s) are a flake risk on shared runners.

## 6. Benchmark-only changes, not committed

[session-handoff-2026-12-02-benchmark-dry-job.patch](session-handoff-2026-12-02-benchmark-dry-job.patch), against `88d7bf1`
(`git apply docs/performance/session-handoff-2026-12-02-benchmark-dry-job.patch`). Also `stash@{0}` on the session's container.

- `--job Dry` was not dry for the database benchmarks: class attributes `[WarmupCount(3)]`, `[IterationCount(15)]` and
  `[InvocationCount(100)]` apply to every job, Dry included. The patch replaces them with `[MeasuredRun(...)]`
  (`Princz.Outbox.Benchmark/Benchmarks/MeasuredRunAttribute.cs`), an `IConfigSource` that adds nothing when the command line
  names the Dry job (`BenchmarkRun.Read(args)` in `Program.cs`). Verified: a Dry run of `*OutboxDatabase*` shows
  `Dry(IterationCount=1, LaunchCount=1, RunStrategy=ColdStart, UnrollFactor=1, WarmupCount=1)` and took 291 s including the
  build (the comparison run on `main` was stopped before it finished); a normal run still shows `InvocationCount=100,
  IterationCount=15, UnrollFactor=1, WarmupCount=3`.
- The benchmark project no longer references `Princz.Outbox.Test`; it references the six transport projects it uses
  (Kafka, KafkaDekaf, MassTransit, Nats, RabbitMq, RabbitMqAmqp10; all grant it `InternalsVisibleTo`), and the NewId alias
  target is gone (Wolverine's NewId package no longer comes in). Builds; the generated-project build timeout
  (`--buildTimeout 600`) was not re-measured.

## 7. Environment notes for a cloud session

- No .NET SDK in the image, and `builds.dotnet.microsoft.com` is blocked: `apt-get install -y dotnet-sdk-10.0` (Ubuntu 24.04,
  10.0.115) works. Docker is installed but not running: start `dockerd` in the background. Both are lost when the container
  restarts (the SDK from apt stayed after one restart here; Docker did not).
- Stall arm: `docker run -d --name bench-pg -e POSTGRES_PASSWORD=postgres -p 5432:5432 postgres:17.11-alpine`, then
  `CREATE DATABASE outbox_compare`, and
  `OUTBOX_COMPARISON_CONNECTION="Host=127.0.0.1;Port=5432;Database=outbox_compare;Username=postgres;Password=postgres"`.
  The database benchmarks connect to `outbox-mainflow-benchmark` on localhost:5432 with postgres/postgres.
- A base build for comparisons: `git worktree add --detach <dir> 88d7bf1`, then build `benchmarks/Outbox.Gates` there.

## 8. Open items

- PR #24: CI has not run yet (section 1). Whoever takes over subscribes to the PR's activity; this session unsubscribed
  and cancelled its check-in at handoff.
- Micro workflow (section 9): read the first run's two reports; check the time estimates (rounds about 23 min each,
  interleaved pass about 40 min) and correct the comments in `micro.yml` with measured numbers; the methodology review's
  fix 11 comparison of the old and new schedule is still not run.
- Counters probe (section 9): if `xlarge` shows `pmu=absent`, the workflow `counters.yml` can go, and instruction counts
  come only from the Windows workstation (command in section 9).
- ProtoPromise: the evaluation doc and its guide live only on unmerged branches (`origin/protopromise-quiet-run`, latest
  `23d66ab`), while `main` has the benchmark code that points at them: merge the docs. Decision still open; P06
  (`AsyncLock` for the RabbitMQ send lock) is the only low-risk candidate.

- Merge the E2 PR once its CI is green (section 1).
- Publish 0.1.0 to nuget.org from Latchkey.
- The VPS session's `desktop-host.ps1` and Windows guide are only on the owner's desktop (section 2).
- Benchmark patch (section 6): apply or drop.
- Leads, not decided: N09 (per-thread JSON writer, needs a two-serializer arm), E5 (autovacuum while a publish is stalled:
  measure dead rows and claim latency first), profile the complete path against Wolverine, the M18 contradiction, a
  quiet-host run of the gates.

## 9. ProtoPromise data, hardware counters and the micro workflow (later the same day)

**ProtoPromise status.** Not used by the library: `ProtoPromise` 3.5.2 is referenced only by `Princz.Outbox.Benchmark`
(`Directory.Packages.props`, P01 to P06 in `Benchmarks/Micro/ProtoPromiseBenchmarks.cs`). The library uses BCL
`Task`/`ValueTask`, `PoolingAsyncValueTaskMethodBuilder` and DotNext's `AsyncExclusiveLock` (`RabbitMqConfirmedChannel`,
the AMQP 1.0 publisher). Findings across all runs:

- P06, ProtoPromise `AsyncLock` against DotNext's lock: 0.47 to 0.60 of the time in every multi-round run, no allocation;
  0.57 to 0.58 in this container's interleaved check. Whether awaiting it from a BCL `async` method needs ProtoPromise's
  process-wide flowing switch is not checked.
- P02, ProtoPromise deadlines: 3.1 to 9.3 times slower. Allocation: promise arms remove 133-147 B (P01 at 16 and 64 in
  flight), 280 B (P03), 266 of 410 B (P05); nothing at one in flight.
- Where a call suspends, the hosts disagree: the EPYC reserved-cores run has the promise arms 13 to 47% faster with 7 to 33%
  fewer instructions; the Windows workstation has the same arms 11 to 37% slower. Instruction counts on Windows would
  decide which to believe.

**Data.** `docs/performance/data/protopromise/protopromise-all-runs.csv` (175 rows: run, item, case, arm, time ratio and
range, rounds ahead, verdict, bytes, EPYC instruction and counter-time ratios) and `protopromise-runs.csv` (each run's host,
rounds, threshold). `build.py` regenerates both (2026-11-27 rows from `micro-items.csv`, the rest transcribed from the
evaluation doc at `23d66ab`). A dashboard with the charts exists outside the repository, private to the owner
(link in the owner's artifact list, "ProtoPromise Evaluation Data"); the two CSVs are attached to it as files.

**Hardware counters.** No Latchkey runner exposes a CPU PMU as far as can be told: every size (`small` 2 vCPU, `medium` 4,
`large` 8, `xlarge` 16; $0.0025 to $0.02 a minute) is a slice of an AWS m6a-class host, and AWS gives a guest the vPMU only
on whole-socket or metal instances. The cloud container this session ran in has none either (no `cpu` event source, no
`arch_perfmon`). `counters.yml` with `ci/counters-decide.sh` and `ci/counters-measure.sh` probes the `xlarge` runner (marker
`[benchmark-counters]`) and, only if it finds a PMU, runs P01 to P06 in the counter runner, three launches normal and
three flowing. (Since retired: `counters.yml` and both scripts were removed with the move to GitHub Actions.) The decisive run is the owner's Windows workstation, from an administrator shell:
`MICRO_FILTER='Princz.Outbox.Benchmark.Micro.P0*' MICRO_COUNTERS=InstructionRetired+TotalCycles OUTBOX_MICRO_ROUNDS=5 bash ci/micro-measure.sh`.

**Micro workflow** (`80ec6c1`; details in `benchmarks/Outbox.Micro/README.md` and the release notes):

- `micro` job on `large` (8 vCPU) instead of `small`: P04 and N25 `Threads=2` need three or more cores. 8 warm-up and 16
  measured iterations of 200 ms (was 6 and 12 of 250 ms). Latchkey limits a job to 180 minutes, so six rounds fit and ten
  no longer do. Estimates, not measured.
- New `interleaved` job (`ci/micro-interleaved.sh`, its own `large` runner, 90 minutes): every micro class through
  `CounterRunner`, every arm of a case in one process in 40 shuffled blocks, two launches, flowing-context arms in their own
  process. The 2026-11-22 noise investigation found process speed modes are the noise on a shared VM and that pinning, more
  launches and `DOTNET_TieredPGO=0` do not remove them; interleaving makes them fall on every arm alike. Report:
  `counters.py` (time verdict: ahead or behind in 90% of blocks by at least 5% or twice the A/A arm's median distance from 1),
  artifact `micro-interleaved`.
- `CounterRunner`: `--time-only` for hosts without a PMU, and an invoker for every return type the micro classes use; all
  61 items run. `counters.py`: time verdict, `--threshold`, time-only reports; `test_counters.py`, 8 tests, red-green checked.
- Checked in this container: build without new warnings; `test_micro.py` and `test_counters.py` pass;
  `ci/micro-measure.sh` (P06, one round) and `ci/micro-interleaved.sh` (P06, one launch) end to end. Not run on Latchkey yet.

**`xlarge`, answered so far.** Latchkey's own pages say every size runs on m6a-class hosts, and none is a whole socket,
so a PMU is unlikely; the probe that settles it (`counters.yml`, job `counters` on `xlarge`) has not run yet, because
Latchkey has not run any workflow on the branch's recent heads. Its first log line says `pmu=present` or `pmu=absent`.
For time, `large` is enough: more cores do not make the host quieter, and the interleaved pass is what cancels its speed
modes.

**State at handoff.** No session is subscribed to PR #24 and no check-in is scheduled. `stash@{0}` (the benchmark
Dry-job change) and `backup-before-rewrite` exist only in the old session's container; the Dry-job change is also in the
patch file of section 6.
