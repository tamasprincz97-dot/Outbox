# Decision gates

Measures the changes that are implemented but not yet decided, and says per plan item whether its gate was met.

CI runs it as the Latchkey CI workflow **Decision gates** (`.latchkey/workflows/gates.yml`) and writes the report to the
job log and to the `decision-gates` artifact on the run page, kept 7 days.

## What waits for a decision

Whether each default Princz row has overtaken the Wolverine rows that keep the same guarantees (decision O-3,
`benchmarks/Outbox.Comparisons/README.md`, "What counts as overtaken"). Every arm runs this build, one row per process, and
each check is `faster` with the Wolverine row as A, the Princz row as B and nine rounds of ten ahead:

| Item | Step and arms | Required checks |
| --- | --- | --- |
| `O3-producer` | `producer`: `PrinczArray`, `Princz`, `Wolverine`, `Wolverine-native-publish`, `Wolverine-native-publish-batched` | `PrinczArray`, the default writer, past each Wolverine row in all four cells; the Batch writer (row `Princz`) against `Wolverine` supports |
| `O3-read` | `storage`: `Princz`, `Princz-delete`, `Princz-deleteinline`, `Princz-readbuffer`, `Wolverine` | `Princz` past `Wolverine` in all four cells of the read lane; `Princz-readbuffer` at 8 KiB supports |
| `O3-complete` | the `storage` arms above | `Princz` (`MarkProcessed`, the default) past `Wolverine` in all four cells of the complete lane; `Princz-delete` (`DeleteMessage`, the opt-in) against `Wolverine` supports |
| `O3-endtoend` | `endtoend`: `PrinczDispatcher-p16-delete`, `PrinczDispatcher-p16`, `Wolverine-native-pass` | `PrinczDispatcher-p16` (the shipped defaults: parallelism 16, four channels, `MarkProcessed`) past `Wolverine-native-pass` in all four cells; `PrinczDispatcher-p16-delete` (`DeleteMessage`, the opt-in) supports |
| `O3-inbox` | `inbox`, through `delay_proxy.py`: `Princz-repository`, `Wolverine-store` | first delivery and duplicate |
| `O1` | the `storage` arms above | `Princz-deleteinline` past `Wolverine` at 512 B and 8 KiB, batch sizes 1 and 100; `Princz-deleteinline` faster than `Princz` (the default) at 8 KiB, batch sizes 1 and 100, supports |
| `R3` | the `storage` arms above | `Princz-readbuffer` (Read Buffer Size 64 KiB on the dispatch source) faster than `Princz` at 8 KB, and not slower at 512 B; allocation at 8 KB supports. O-5 also requires a separate 128 KiB memory check before adopting a default |

The rows that give up a guarantee (every `*-asynccommit` row, `Wolverine-native-store-batch`, and end to end at batch 1 against
`Wolverine-native`, `-native-asynccommit` and `-native-confirmed`) are by design, not targets, so no arm measures them.
Use ten quiet-host rounds for O-1. `DeleteMessage` was the default in 0.1.0 only; `MarkProcessed` is the default again
since 0.1.1, because the library targets 4-8 KB messages, where marking completes about 1.5x faster than deleting (1.765
against 2.635 ms per batch of 100 at 8 KB). `DeleteMessage` stays an opt-in through
`AddOutboxCompletion(OutboxCompletion.DeleteMessage)` and is faster at 512 B. The run that decides whether `DeleteInline`
should replace the default is still owed (measurement plan A1).

The required `O3-complete` and `O3-endtoend` checks judge the default completion mode, `MarkProcessed` (rows `Princz` and
`PrinczDispatcher-p16`). The `Princz-delete` and `PrinczDispatcher-p16-delete` arms pin `DeleteMessage`, the opt-in: they
are still measured and their checks are supporting, so they no longer decide the items. From 2026-12-02 until 0.1.1 the
required checks judged the delete rows. `Princz` is also the required `O3-read` row. On the quiet KVM host (2 vCPU EPYC
9645, Linux 6.12, 2026-11-12, `docs/performance/experiments-2026-11-12-pr10.md`) the complete lane with delete at 512 B x
100 took 1.067 ms per operation against 1.222 ms for Wolverine, ahead in 7 of 10 rounds where the check needs 9, and at
8 KiB x 100 2.635 ms against 2.910 ms with overlapping ranges. Marking at 8 KiB x 100 took 1.765 ms. The supporting O1
check at 8 KiB asks whether `DeleteInline`, which marks rows above 2,000 stored bytes processed, is faster there than the
default row `Princz`; it should tie, because both mark at that size.

The items B1, C1, C2, E1, A1 and A2 were measured here
in five runs and decided by the owner on 2026-11-12. The runs, the numbers and the decisions are in
`docs/performance/decision-gates-2026-11-12.md`; what stayed unmeasured is in
`docs/performance/not-measured-2026-11-12.md`. Their steps and checks are in this file's history before that date.

One comparison still runs, on the marker `[benchmark-experiments]`: duplicates after a broker stall (E3), this build and
its batch path (`OutboxOptions.BatchPublish`) against the base commit. See "The stall comparison".

## Adding an undecided change

Give the change a control in the same build ([benchmark-rules.md](../../docs/performance/benchmark-rules.md); then the earlier benchmark rules file, deleted in `c685dd8`), then in `gates.py`:

- its item in `ITEMS`: `"B1": "The dispatcher's own in-flight window instead of Parallel.ForAsync"`;
- one `Step` per harness run in `STEPS`, with an arm per process:
  `Step("process", "comparisons", ["--process", "--iterations", "40"], "process", [Arm("base", None), Arm("head", None)])`.
  `Arm("head", "PrinczDispatcher-p64")` filters a lane to one row; `delayed=True` runs the step through `delay_proxy.py`;
- its checks in `CHECKS`, each naming cell A (the control) and cell B (the candidate):
  `Check("B1", "Process lane, 512 B: this build against the base commit", "rate", "faster", ("process", "base", "process", "Princz", 512, 100), ("process", "head", "process", "Princz", 512, 100))`.
  A cell is (step, build, lane, row, payload bytes, batch); a BenchmarkDotNet cell is `("bdn", job, method)`.

Rules are `faster`, `not_slower` and `alloc_not_above`. `required=False` makes a check supporting; `min_gain` is the
gate's own figure; `ahead_share=0.9` allows one round in ten behind.

## When it runs

Latchkey CI cannot read pull request labels and does not run on `labeled`, so the opt-ins are markers in a commit
message of the pull request, read by `ci/gates-decide.sh`:

- On a pull request with a commit whose message carries `[benchmark-gates]`, on every push, while `gates.py` holds a step or a check. Ten rounds (about two minutes each for the steps of 2026-11-11; the O-3 steps are not timed yet), then the BenchmarkDotNet session of about twenty when a check reads it.
- On a pull request that changes this folder or the workflow, without a marker, under the same condition.
- The stall comparison on the marker `[benchmark-experiments]`. About 15 minutes.
- A marker keeps its runs going on every later push of the pull request. To stop them, start the workflow by hand instead (an empty commit `git commit --allow-empty -m "[benchmark-gates]"` adds one).
- By hand with **Run workflow** on the Latchkey **Runs** page, or `latchkey workflows run gates.yml --ref <branch>` (`workflow_dispatch`, inputs `rounds`, `delay_ms`, `experiments`).

## How a difference is judged

Both arms of a lane check are measured in the same rounds, so each round gives one ratio of B to A, and the ratios are judged. A slow minute of the host lands on both arms of a round and leaves their ratio alone; it widens both arms' ranges, which is why the hosted runner (two logical CPUs shared with PostgreSQL and RabbitMQ) decided almost nothing on ranges.

- **Shown** means B is ahead in every round and the median of the per-round ratios is at least what the host class can show: 5% on shared vCPUs (`shared`, the hosted runner), 3% on dedicated cores (`dedicated`), 1% on tuned bare metal (`bare-metal`), or the gate's own figure where it has one.
- **A check can allow one round in ten behind** (`ahead_share` 0.9; nine of ten rounds, and still every round of five). On the hosted runner B1's process lane lost one or two rounds in most runs while its median gain was 7% to 19%. The median must still reach the threshold.
- **At least five rounds** that measured both arms. Ten by default.
- **Ratios, not absolute times.** The report prints the median of the per-round changes, their range, and in how many rounds B was ahead.
- **Arms that are not measured in pairs** keep the repository rule (ranges that do not overlap) and are decided on the gap between the nearest samples of the two arms (`min(base)/max(head) - 1` for times), which must reach at least `max(threshold, min_gain)`; the width of the ranges is not counted again as a floor. That is the BenchmarkDotNet session with `OUTBOX_GATES_ROUNDS` at 1, which runs every launch of one job before the other's. With more rounds the session runs one launch per case and puts base and head of one benchmark and round next to each other, base first in odd rounds and head first in even ones, and the report judges its per-round ratios like a lane's.
- **Allocation** compares the lowest sample of each arm, with 1% tolerance: a one-off buffer only ever pushes a sample up.

Results per check: **met**; **not shown** (B not ahead in enough rounds, or ahead but by less than is needed); **worse** (B behind in enough rounds, every round or nine of ten where the check allows it, by more than the host class calls level); **unclear** (a "not slower" check where B is behind by more than that, but not in enough rounds); **not measured**.

Verdict per item: **gate met** when every required check is met; **worse** when a required check lost; **gate not met** otherwise; **not measured** when a required measurement is missing or failed. Only "not measured" fails the workflow: a gate that is not met is a result.

The workflow measures; the owner decides. A verdict from a shared runner with steal above about 1% deserves a second run before a change is dropped.

## The stall comparison

E3 (`benchmarks/Experiments/e3-parallelism`) pauses its own RabbitMQ during a batch and counts the messages that arrive twice. The job runs it three times, five repetitions each at `PublishParallelism` 16 and 64: the base commit, this build, and this build with `--batch-publish`.

- A stall leaves the messages in flight to be sent again, so a run gives `PublishParallelism` duplicates. When the stalled batch already had a confirmed publish, each of them is also charged a retry, and the run gives twice that. Both builds do this.
- **met**: the build's highest count is not above the base commit's.
- **unclear**: above the base commit's highest but within twice the parallelism. Five runs can miss the charged case, so the base commit's runs did not reach it.
- **worse**: above the base commit's highest and above twice the parallelism.
- **not measured**: a build has fewer than five runs at a parallelism. This fails the job.

The report lists every run's count and in how many runs retries were charged, so a build that reaches the charged case more often shows, although no rule judges how often.

## Keeping the noise down

| Step | What the workflow does | What it needs from you |
| --- | --- | --- |
| Hardware | Runs on a Latchkey `small` runner (2 vCPU VM, host class `shared`). Builds finish before the first measurement, and every build and measurement holds `flock /tmp/outbox-benchmarks.lock` | A larger or custom Latchkey runner in `runs-on:` and `HOST_CLASS` = `dedicated` or `bare-metal` in `.latchkey/workflows/gates.yml`. Latchkey CI has no repository variables |
| Measure the host | `host.sh check` before measuring (steal from `vmstat`, `mpstat` when installed, `/proc/pressure/cpu`); `gates.py` records steal and CPU pressure around every harness process and the report tabulates them | Read the "Host noise" section before trusting a verdict |
| Bare-metal tuning | `gates.py` pins the harness with `taskset` when `GATES_HARNESS_CPUS` is set | `sudo benchmarks/Outbox.Gates/host.sh tune` (performance governor, turbo off, SMT off); `isolcpus=... nohz_full=...` on the kernel command line; `docker update --cpuset-cpus` for the containers |
| Method | Old and new library in one BenchmarkDotNet session (`base` and `head` jobs), Ratio column, interleaved rounds (`OUTBOX_GATES_ROUNDS`, one launch per case) or launches (`OUTBOX_GATES_LAUNCHES`), `MemoryDiagnoser`, Mann-Whitney column at 3% | Nothing |
| CI gate | Base and pull request measured in turns on one machine; `gates.py report` compares their per-round ratios at the threshold of the host class | Nothing. `gates.py` does here what ResultsComparer does for BenchmarkDotNet files: the lane harnesses do not write that format |
| Instruction counts | Every harness process runs under `perf stat -e instructions:u` when the host exposes the counter, and the report lists the counts | Bare metal or a VM with a virtual PMU; `perf` installed |

## Run it locally

Disposable PostgreSQL and RabbitMQ as in `benchmarks/Outbox.Comparisons/README.md` (the harnesses truncate the outbox schema), and a checkout of the base commit outside the repository folder:

```bash
git worktree add ../outbox-base main
dotnet build benchmarks/Outbox.Comparisons -c Release --artifacts-path artifacts/gates/head -p:RunAnalyzers=false
dotnet build benchmarks/Outbox.Tuning -c Release --artifacts-path artifacts/gates/tuning -p:RunAnalyzers=false
dotnet build ../outbox-base/benchmarks/Outbox.Comparisons -c Release --artifacts-path artifacts/gates/base -p:RunAnalyzers=false

python3 benchmarks/Outbox.Gates/gates.py run artifacts/gates/results --rounds 10 \
  --head-comparisons artifacts/gates/head/bin/Outbox.Comparisons/release/Outbox.Comparisons.dll \
  --base-comparisons artifacts/gates/base/bin/Outbox.Comparisons/release/Outbox.Comparisons.dll \
  --head-tuning artifacts/gates/tuning/bin/Outbox.Tuning/release/Outbox.Tuning.dll

cd benchmarks/Outbox.Gates
OUTBOX_GATES_BASE_ROOT=../../../outbox-base OUTBOX_GATES_ROUNDS=5 dotnet run -c Release -- --filter '*' --artifacts ../../artifacts/gates/results/bdn
cd ../..
python3 benchmarks/Outbox.Gates/gates.py report artifacts/gates/results artifacts/gates/results/report.md --host-class shared --bdn artifacts/gates/results/bdn
```

With no step in `STEPS`, `run` measures nothing and `report` says that nothing waits. The steps of O-3 measure only this build, but `run` still takes `--base-comparisons`. One round runs twelve harness processes (not timed yet); `--steps storage,inbox` runs a part. `--rounds 1` proves the plumbing and decides nothing. A developer workstation decides nothing either. `--read-split 500` adds the read-split probe (`Outbox.Tuning --read-split`) after the rounds.

`OUTBOX_GATES_JOB=dry` (or `short`) makes the BenchmarkDotNet session a dry run; `--job Dry` on the command line would add a third job instead of changing the two. `OUTBOX_GATES_ROUNDS` (default 1) repeats every case as the `Round` parameter; above 1 and with `OUTBOX_GATES_BASE_ROOT` set, each case runs one launch, `OUTBOX_GATES_LAUNCHES` is ignored, and the log's `// Benchmark:` lines show base and head alternating within each round.

The stall comparison, with the same PostgreSQL (E3 starts its own RabbitMQ):

```bash
dotnet build benchmarks/Experiments/e3-parallelism -c Release --artifacts-path artifacts/gates/e3
dotnet build ../outbox-base/benchmarks/Experiments/e3-parallelism -c Release --artifacts-path artifacts/gates/e3-base
e3=bin/e3-parallelism/release/e3-parallelism.dll
dotnet artifacts/gates/e3-base/$e3 --arms 16,64 --reps 5 --output "$PWD/artifacts/gates/results/e3-base"
dotnet artifacts/gates/e3/$e3 --arms 16,64 --reps 5 --output "$PWD/artifacts/gates/results/e3"
dotnet artifacts/gates/e3/$e3 --batch-publish --arms 16,64 --reps 5 --output "$PWD/artifacts/gates/results/e3-batch"
python3 benchmarks/Outbox.Gates/gates.py experiments artifacts/gates/results/experiments.md \
  --e3-base artifacts/gates/results/e3-base --e3 artifacts/gates/results/e3 --e3-batch artifacts/gates/results/e3-batch
```

## The single-lane stall arm

Plan 2026-11-22, Task D3, the measurement for Tasks E2 and E3 (M8). Not in `STEPS` or `CHECKS`, so CI does not run it.
The real worker, pipeline and Npgsql store (`ConcurrentBatches` 4 by default, batch 100, about 512 B payloads) with a stub publisher
that completes at once except for the publishes it stalls. Same PostgreSQL as above (`OUTBOX_COMPARISON_CONNECTION`); it
migrates the schema and truncates `outbox.outbox_messages`.

```bash
dotnet build benchmarks/Outbox.Gates -c Release
dll=benchmarks/Outbox.Gates/bin/Release/net10.0/Outbox.Gates.dll
dotnet $dll stall --stall every --out artifacts/stall/capacity.json             # capacity only, about 10 s
dotnet $dll stall --stall every --rate 2500 --every 10000 --out artifacts/stall/every.json   # about 40 s
dotnet $dll stall --stall first --out artifacts/stall/first.json               # about 20 s
```

Warm-up and tiered compilation: the stall arm warms up by time (`--warmup 5` seconds, open loop) before it measures, which
is longer than tier-1 promotion of the dispatch path takes (about 1.5 s for Npgsql's paths in the inbox test). The gate
spawns no child processes, so it sets no `DOTNET_TC_CallCountingDelayMs`; keep `--warmup` at 2 s or more.

- `--stall every`: every N-th publish (`--every 1000`) waits `--stall-ms 2000` (the run refuses settings that keep the
  worker stalled more than half of the time, `--rate` x stall seconds / `--every` > 0.5, because a stall stops new claims
  until its drain ends; an overloaded run is invalid; noted 2026-12-02: since `9da333c` one hung
  publish holds only its own lane when `ConcurrentBatches` is above 1, so a stall no longer stops new claims for the
  whole worker and this rationale is out of date, see `docs/performance/session-handoff-2026-12-02.md` section 4), with an open-loop producer at `--rate`
  msg/s for `--warmup 5` plus `--duration 30` seconds. Without `--rate` it only measures capacity (closed loop of 64
  single-message producers, nothing stalled, `--capacity-seconds 10`) and prints it with `--load 0.5` of it as a
  suggested rate (`capacityRate` and `suggestedRate` in the JSON), and measures nothing else: a rate calibrated per
  build differs between the builds, so a comparison passes one `--rate` to both. Each message's id carries its scheduled time,
  so the age counts from the schedule. Reports `outbox.message_age_at_publish` p50, p99, p99.9 and max for batches
  without a stall and for batches with one, over the messages scheduled in the measured window, and fresh reads per second
  (empty reads included). A run that does not drain prints no percentiles and is invalid (`valid` false, exit code 2), as
  is a capacity phase that does not drain. It prints the offered and the confirmed rate (confirmations during the window,
  shown only) and OVERLOADED (`overloaded` in the JSON, exit code 2) when a message scheduled in the window is confirmed
  after the window's end plus one stall plus `--slack-ms 1000` (`lateInWindow` counts them). A build that keeps up
  confirms each message within about one stall of its schedule, whatever the stall's phase at the window edges; a backlog
  that grows pushes the window's last messages past that point.
- `--stall first`: waits until the worker is idle (waiting on its notifier, no row pending; a rep that is not idle within
  `--drain-timeout 60` seconds is invalid and ends the run), then `--idle-ms 1000` more, commits `--backlog 10` batches in one
  transaction and stalls the batch claimed first: the one that holds the backlog's lowest id, because the claim orders by
  id. Reports the time from the commit's notifier signal (the wake, timed by a wrapper around the in-process notifier)
  to the first confirmed message of any other batch, `--reps 5` after one warm-up rep that is printed and not counted. A rep
  in which the worker's poll woke it between the commit and the signal is invalid (the poll may have claimed first).
- `--stall batch` (added 2026-12-02 for B9 of `docs/performance/measurement-plan-2026-12-02.md`): the open loop of
  `--stall every`, but a stall is one claimed batch. After `--every` publishes counted since the previous stall ended, the
  batch whose first publish comes next hangs: each of its publishes waits until `--stall-ms` after the stall's start or until
  the batch's publish limit cancels it, while the other lanes' publishes complete. With `--publish-timeout` below
  `--stall-ms` the batch reaches the limit with nothing published, which the library counts as a broker outage: the drain
  stops reading on every lane and the worker backs off (1 s, doubling). Stalls never overlap, so the 50% refusal does not
  apply; `stalledShare` reports the hang (the shorter of `--stall-ms` and `--publish-timeout`) over the cycle (`--stall-ms`
  plus `--every` publishes at `--rate`; 3 s over 9 s = 0.33 for the example below). The JSON adds, per stall (`perStall`)
  and as medians, the time from the stall's start to the first confirmed message of another batch (`stallToFirstOtherConfirmMedianMs`) and to the
  first confirmed message scheduled after the start (`stallToFirstNewConfirmMedianMs`), and the age of the messages
  scheduled during a stall (`scheduledDuringStalls`). Example (B9):
  `stall --stall batch --stall-ms 5000 --publish-timeout 3 --concurrent-batches 4 --rate 2500 --every 10000`, against the
  same with `--concurrent-batches 1`.
- Every mode takes `--concurrent-batches` (default 4), `--publish-timeout` in seconds (default: the library's 30 s) and
  `--completion mark|delete|inline` (default `mark`, as every run before 2026-12-02), and its JSON reports
  `publisherOutages` and `messagesRetried` (the `outbox.publisher_outages` and `outbox.messages_retried` meters, from the
  start of the measured phase to the end of the drain) and `backoffMs` and `backoffs`: the time from each "Broker
  unavailable" warning of the fresh worker to its next fresh read, which is the worker's outage pause.
- The library records the age per batch when its save returns, so a stalled message's batch mates wait for it as well.
  The arm tells the batches apart through the batch span, which it samples: both builds of a comparison pay that span.
- The control: build the same arm against the other checkout,
  `dotnet build benchmarks/Outbox.Gates -c Release -p:OutboxLibraryRoot=$PWD/../outbox-base/ --artifacts-path artifacts/stall/base` (its dll is `artifacts/stall/base/bin/Outbox.Gates/release/Outbox.Gates.dll`),
  and run the two builds in turns, at least five runs each, on a quiet host.

## Files

- `gates.py`: `run` (the rounds), `report` (the verdicts), `experiments` (the stall comparison from E3's `runs.csv`), `pending` (whether there is anything to measure). The steps and checks are the two tables at its top.
- `test_gates.py`: `python3 benchmarks/Outbox.Gates/test_gates.py`. Its report tests carry their own sample checks, so they do not depend on what is pending.
- `delay_proxy.py`: adds a fixed delay per direction in front of PostgreSQL for a delayed step (0.25 ms each way by default, `--delay-ms`). The proxy costs time of its own: an empty round trip through it measured 0.76 ms at the default.
- `host.sh`: `check`, `tune`, `restore`.
- `Outbox.Gates.csproj`, `Program.cs`, `DispatchBenchmarks.cs`: the BenchmarkDotNet session. `OutboxLibraryRoot` selects the checkout whose library a job builds against, so the benchmark source must compile against both commits. The workflow runs it only while a check reads a `bdn` cell.

## When an item is decided

Remove its checks from `CHECKS` in `gates.py` (and its arms from `STEPS` when nothing else reads them), move its release-notes entry out of "Not yet measured" with the numbers, and record a rejected item with its reason in `docs/performance/remaining-ideas.md`. A new undecided change gets a control in the same build, an arm in `STEPS` and its checks in `CHECKS`.
