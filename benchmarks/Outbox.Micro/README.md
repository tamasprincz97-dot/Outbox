# Micro-optimization benchmarks

Decides the micro-optimization items listed in `ITEMS` of `micro.py`, because a developer workstation cannot: its timing
differs by a factor of two between identical runs, and these changes are worth nanoseconds. (Note of 2026-12-02: the
audit of 2026-11-16 that first listed the items, `docs/performance/micro-optimization-audit.md`, was removed in
`c685dd8`. Which items shipped is in `docs/performance/release-notes.md`, and `ITEMS` gives each one's status: applied,
left out, informational, or new.)

The benchmarks are BenchmarkDotNet classes in `Princz.Outbox.Benchmark/Benchmarks/Micro`. This folder holds the script
that judges their results (`micro.py`) and its tests. CI runs them as the Latchkey CI workflow **Micro-optimization
benchmarks** (`.latchkey/workflows/micro.yml`) and writes the report to the job log and to the
`micro-optimization-benchmarks` artifact on the run page, kept 7 days.

## How one item is measured

- **One class is one item.** Its name starts with the item's id: `M02_UuidTimestamp` is rank 2 of the audit, `N01_…`
  is an idea found after it, `P01_…`, `P03_…`, `P04_…` and `P06_…` are the ProtoPromise evaluation
  (protopromise-benchmarks-guide.md; P02 and P05 were removed on 2026-12-02). `ITEMS` in `micro.py` names each one; `test_micro.py` fails when a class has no entry.
- **`Control` is the code before the change. Every other method is a candidate**, so the control is in the same build
  and the same process image. Where the library already has the change, the candidate calls the library and the control
  is a copy of the old code; where it does not, the candidate is a prototype in the benchmark. A class may add a second
  control, `Control<Suffix>`: a candidate whose name ends in `<Suffix>` is judged against it, and the report names it
  (`N09`'s `ThreadSlotAlternating` against `ControlAlternating`, two serializer instances in turn on one thread).
- **One operation is one batch**, usually 1,024 rows, so a case takes microseconds. A single id read takes a nanosecond,
  which no timer resolves.
- **A copy fails when it stops being faithful.** The layout benchmarks check the byte sizes they claim in their setup
  (`Layout.Require`), and the readers check that every arm returns the same value.

Some candidates are copies of private code (the dispatcher's outcome slot, the batch descriptor, the save's ownership
check). A copy shows the mechanism, not the library. The dispatcher session below is the check through the real code.

## How a difference is judged

`OUTBOX_MICRO_ROUNDS` repeats every case (`MicroBenchmark.Round`). BenchmarkDotNet runs the arms of one round next to
each other, each in its own process, and the order of the arms turns with the round. So each round gives one ratio of a
candidate to its control, and a slow minute of the host lands on both. A process that lands in a speed mode of its own
does not: the mode belongs to one arm's process, not to the round, so it moves that round's ratio (see launch modes below).

The ratios are judged with the rule of `benchmarks/Outbox.Gates/gates.py`, which `micro.py` imports:

- **faster**: ahead in every round (nine of ten) and the median gain is at least what the host class can show: 5% on
  shared vCPUs, 3% on dedicated cores, 1% on tuned bare metal.
- **slower**: behind in every round (nine of ten) by at least that much.
- **no difference shown**: neither, on this host.
- **not measured**: fewer than five rounds measured both arms. This fails the workflow.

Allocation compares the lowest sample of each arm. An item with several arms or cases is **faster** when any arm was,
and **slower** only when every arm lost; the table below it lists each arm.

**Launch modes.** An arm whose processes are each steady (within-process CV below 2% in every round) but whose round
medians lie more than 15% apart, or with a round further than the threshold from the arm's median, landed in different
speed modes. It is flagged only when those modes can move the verdict: its per-round gains lie on both sides of the
threshold (or of minus it). A large gain that every round clears, such as M02's, is not flagged however much its absolute
times drift. The report lists its round medians under "Launch modes" and gives it, and every candidate of a flagged
Control, "launch modes: owner decides" instead of a recommendation. Investigate only those: more launches, the
disassembly, or a job with `DOTNET_TieredPGO=0`.

**Calibration (A/A).** A method named `ControlAgain` runs the same code as `Control`. It is never a candidate: the report
lists it under "Calibration (A/A)" with its per-round ratio range, median gain and ahead count, and suggests a threshold
for the host, the larger of the class's and twice the worst A/A median gain. The suggestion is advice; the verdicts use
the class's threshold. One rule does use it: a faster or slower arm whose case has a `ControlAgain` that, in some round,
lies further from `Control` than the arm's median does is "not judged: the A/A arm moves more than the candidate", and
does not count toward its item.

The report's header names the runtime and CPU (from the full JSON), the GC mode (from BenchmarkDotNet's log) and the
`DOTNET_` and `COMPlus_` variables `ci/micro-measure.sh` wrote to `environment.txt`.

The workflow measures; the owner decides. The last column is `recommend` in `micro.py`, a default the owner can overrule:

- **An applied item**: keep when it is faster or allocates less, revert when it is slower or allocates more, and "keep
  unless the old code reads better" when nothing was shown.
- **A follow-up or a new idea**: apply when it is faster or allocates less, drop when it is slower or allocates more, and
  "drop, or measure on a quieter host" when nothing was shown.
- **An item the audit left out**: reconsider when it is faster or allocates less; otherwise it stays left out.
- **An informational item** (N22, N26, N27): the verdict is shown, and the column says the owner's decision stands. N26
  measures the RabbitMQ send lock that D1 replaced (the owner's Linux run compares `Own` with `Semaphore`); N27 is
  measurement plan B10, whose own rule decides the wake relay's re-arm point.
- **Time against memory** (faster and allocates more, or slower and allocates less): "owner decides".

"Keep" and "reconsider" need ten rounds. Five rounds need every round on one side, so one process in another speed mode
decides them; below ten the column says "keep pending 10 rounds" or "reconsider pending 10 rounds".

An arm of an applied item that the library does not have (`REFINEMENTS`) is judged as a follow-up.

## The interleaved pass

Rounds pair a candidate with its control, but each arm still runs in a process of its own, and on a shared VM a process
can land in a speed mode of its own: the noise investigation of 2026-11-22 found launch medians of the same code 13 to 48%
apart, and that pinning, more launches and `DOTNET_TieredPGO=0` did not reduce it. So beside the rounds, a
second job of the workflow (`ci/micro-interleaved.sh`, on its own `large` runner) runs every class through the counter
runner (`Benchmarks/Micro/CounterRunner.cs`): every arm
of a case in one process, in 40 blocks of about 40 ms whose order is shuffled per block, so a process's speed mode and the
host's drift fall on every arm alike. Arms whose name contains `FlowingContext` set ProtoPromise's process-wide switch and
run in a process of their own with `Control`. Two launches (`INTERLEAVED_LAUNCHES`) show whether a result holds across
code layouts.

`counters.py` reports it (`results/interleaved-report.md`, in that job's log and its `micro-interleaved` artifact): per arm the median
of the per-block ratios to `Control` with the 10th to 90th percentile, and a time verdict. **faster** (or **slower**):
ahead (behind) in at least 90% of the blocks, by a median of at least 5% or twice the `ControlAgain` arm's median
distance from 1, whichever is larger; else **no difference shown**. On a host that exposes a CPU PMU the pass also
counts user-mode instructions, cycles and branch misses of the benchmark thread; Latchkey's runners expose none, so there
it times alone. The script first lets the runner open its counters on no class and times alone if that fails, since
a visible PMU can still refuse `perf_event_open`. A failed case or launch fails the job (logs and report are still
kept), and the report fails on CSVs with no row. The pass measures; `micro.py`'s verdicts and recommendations still come from the rounds. Where the two
disagree, the interleaved pass is the one a process's speed mode cannot move.

## The dispatcher session

After the rounds the workflow builds `benchmarks/Outbox.Gates` against the commit before the audit
(`MICRO_BASE_COMMIT` in the workflow) and against the pull request, and runs both as jobs of one BenchmarkDotNet
session: one batch of 100 through the real dispatcher with a memory store. It covers the dispatcher's applied items
together (4, 6, 7 and 10). `ci/micro-measure.sh` sets `OUTBOX_GATES_ROUNDS` to the micro rounds and one launch per
case: each round runs base and head of a benchmark next to each other, the job that goes first flips every round, and
the per-round ratios are judged with the rule above. A session without rounds (launches only) is not paired; its ranges
are judged, and a difference is shown when they are apart by at least the threshold.

## When it runs

- On a pull request with a commit whose message carries `[benchmark-micro]`, on every push.
- On a pull request that changes `Princz.Outbox.Benchmark/Benchmarks/Micro/`, this folder, `ci/micro-*.sh` or the workflow.
- By hand with **Run workflow** on the Latchkey **Runs** page, or `latchkey workflows run micro.yml --ref <branch>`
  (input `rounds`, default 5).

Five rounds of 101 cases took 58 minutes on the `small` runner and the dispatcher session 9 more (first run,
2026-11-16). Since 2026-12-02 the job runs on `large` (8 vCPU) with 8 warm-up and 16 measured iterations of 200 ms
instead of 6 and 12 of 250 ms, so a round of today's 193 cases is estimated (not measured) at about 23 minutes and five
rounds with the session at about 2h30m. Latchkey limits a job to 180 minutes: six rounds fit, seven do not. Ten rounds,
which keep and reconsider need, need a quiet host (below). The interleaved pass runs beside them as a job of its own,
about 40 minutes for two launches. The tests workflow's
`benchmarks-dry` job also executes every case once, so a broken benchmark fails there.

## Run it on a quiet host

A Linux machine with dedicated cores can show 3%, and tuned bare metal 1%, where the hosted runner shows 5%.
[dedicated-host.md](dedicated-host.md) is the step-by-step guide: quiet the machine, check it, run
`ci/micro-measure.sh`, report with the host class it earned. On a Windows workstation,
[windows-host.md](windows-host.md) runs the same script and earns at most 3%.

## Run it locally

A workstation decides nothing; this proves the plumbing.

```bash
dotnet run -c Release --project Princz.Outbox.Benchmark -- --job Dry --filter 'Princz.Outbox.Benchmark.Micro.*'
```

One class, measured, with BenchmarkDotNet's own ratio column:

```bash
dotnet run -c Release --project Princz.Outbox.Benchmark -- --filter '*N01_*'
```

The rounds and the report, as CI runs them:

```bash
OUTBOX_MICRO_ROUNDS=5 dotnet run -c Release --project Princz.Outbox.Benchmark -- --filter 'Princz.Outbox.Benchmark.Micro.*' --launchCount 1 --warmupCount 8 --iterationCount 16 --iterationTime 200 --noOverheadEvaluation --artifacts artifacts/micro
python benchmarks/Outbox.Micro/micro.py report artifacts/micro artifacts/micro/report.md --host-class shared
```

The interleaved pass, as CI runs it: `bash ci/micro-interleaved.sh` (`INTERLEAVED_FILTER=P06` narrows it). For one class
by hand (add `--flowing` for its FlowingContext arms; drop `--time-only` on a host with a PMU):

```bash
dotnet run -c Release --project Princz.Outbox.Benchmark -- counters --filter P06 --time-only > p06.csv
python benchmarks/Outbox.Micro/counters.py report p06.csv p06.md
```

## Adding an item

Add a class named `<id>_<What>` that derives from `MicroBenchmark`, with a `Control` method marked
`[Benchmark(Baseline = true)]` and one method per candidate, then its line in `ITEMS`. Return a value from every method,
keep inputs in fields, and loop over enough rows that one operation takes at least a microsecond.

## When an item is decided

Apply or revert the change in the library, move its release-notes entry out of "Not yet measured" with the numbers, and
record a rejected item with its reason in `docs/performance/remaining-ideas.md`. Keep the class while its control still
describes code someone might return to; delete it with its `ITEMS` line otherwise.

## Files

- `micro.py`: `report`. `ITEMS` at its top names every benchmark class.
- `test_micro.py`: `python benchmarks/Outbox.Micro/test_micro.py`.
- `counters.py`: `report` for the interleaved pass and the hardware counters, with a time verdict per arm.
- `test_counters.py`: `python benchmarks/Outbox.Micro/test_counters.py`.
- `dedicated-host.md`: the run on a machine with dedicated cores.
- `windows-host.md` and `windows-host.ps1`: the run on a Windows workstation, and its host check, tuning and load
  recording.
