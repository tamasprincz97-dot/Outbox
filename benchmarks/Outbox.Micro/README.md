# Micro-optimization benchmarks

Decides the items of `docs/performance/micro-optimization-audit.md` on CI, because a developer workstation cannot:
its timing differs by a factor of two between identical runs, and these changes are worth nanoseconds.

The benchmarks are BenchmarkDotNet classes in `Princz.Outbox.Benchmark/Benchmarks/Micro`. This folder holds the script
that judges their results (`micro.py`) and its tests. CI runs them as the Latchkey CI workflow **Micro-optimization
benchmarks** (`.latchkey/workflows/micro.yml`) and writes the report to the job log and to the
`micro-optimization-benchmarks` artifact on the run page, kept 7 days.

## How one item is measured

- **One class is one item.** Its name starts with the item's id: `M02_UuidTimestamp` is rank 2 of the audit, `N01_…`
  is an idea found after it. `ITEMS` in `micro.py` names each one; `test_micro.py` fails when a class has no entry.
- **`Control` is the code before the change. Every other method is a candidate**, so the control is in the same build
  and the same process image. Where the library already has the change, the candidate calls the library and the control
  is a copy of the old code; where it does not, the candidate is a prototype in the benchmark.
- **One operation is one batch**, usually 1,024 rows, so a case takes microseconds. A single id read takes a nanosecond,
  which no timer resolves.
- **A copy fails when it stops being faithful.** The layout benchmarks check the byte sizes they claim in their setup
  (`Layout.Require`), and the readers check that every arm returns the same value.

Some candidates are copies of private code (the dispatcher's outcome slot, the batch descriptor, the save's ownership
check). A copy shows the mechanism, not the library. The dispatcher session below is the check through the real code.

## How a difference is judged

`OUTBOX_MICRO_ROUNDS` repeats every case (`MicroBenchmark.Round`). BenchmarkDotNet runs the arms of one round next to
each other, each in its own process, and the order of the arms turns with the round. So each round gives one ratio of a
candidate to its control, and a slow minute of the host lands on both.

The ratios are judged with the rule of `benchmarks/Outbox.Gates/gates.py`, which `micro.py` imports:

- **faster**: ahead in every round (nine of ten) and the median gain is at least what the host class can show: 5% on
  shared vCPUs, 3% on dedicated cores, 1% on tuned bare metal.
- **slower**: behind in every round by at least that much.
- **no difference shown**: neither, on this host.
- **not measured**: fewer than five rounds measured both arms. This fails the workflow.

Allocation compares the lowest sample of each arm. An item with several arms or cases is **faster** when any arm was,
and **slower** only when every arm lost; the table below it lists each arm.

The workflow measures; the owner decides. The last column is `recommend` in `micro.py`, a default the owner can overrule:

- **An applied item**: keep when it is faster or allocates less, revert when it is slower or allocates more, and "keep
  unless the old code reads better" when nothing was shown.
- **A follow-up or a new idea**: apply when it is faster or allocates less, drop when it is slower or allocates more, and
  "drop, or measure on a quieter host" when nothing was shown.
- **An item the audit left out**: reconsider when it is faster or allocates less; otherwise it stays left out.
- **Time against memory** (faster and allocates more, or slower and allocates less): "owner decides".

An arm of an applied item that the library does not have (`REFINEMENTS`) is judged as a follow-up.

## The dispatcher session

After the rounds the workflow builds `benchmarks/Outbox.Gates` against the commit before the audit
(`MICRO_BASE_COMMIT` in the workflow) and against the pull request, and runs both as jobs of one BenchmarkDotNet
session: one batch of 100 through the real dispatcher with a memory store. It covers the dispatcher's applied items
together (4, 6, 7 and 10). Its launches are not paired, so its ranges are judged, with five launches per job.

## When it runs

- On a pull request with a commit whose message carries `[benchmark-micro]`, on every push.
- On a pull request that changes `Princz.Outbox.Benchmark/Benchmarks/Micro/`, this folder, `ci/micro-*.sh` or the workflow.
- By hand with **Run workflow** on the Latchkey **Runs** page, or `latchkey workflows run micro.yml --ref <branch>`
  (input `rounds`, default 5).

Five rounds of 101 cases took 58 minutes on the hosted runner and the dispatcher session 9 more (first run, 2026-11-16). The tests workflow's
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
OUTBOX_MICRO_ROUNDS=5 dotnet run -c Release --project Princz.Outbox.Benchmark -- --filter 'Princz.Outbox.Benchmark.Micro.*' --launchCount 1 --warmupCount 6 --iterationCount 12 --iterationTime 250 --noOverheadEvaluation --artifacts artifacts/micro
python benchmarks/Outbox.Micro/micro.py report artifacts/micro artifacts/micro/report.md --host-class shared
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
- `dedicated-host.md`: the run on a machine with dedicated cores.
- `windows-host.md` and `windows-host.ps1`: the run on a Windows workstation, and its host check, tuning and load
  recording.
