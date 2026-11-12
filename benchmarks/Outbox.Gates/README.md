# Decision gates

Measures the changes that are implemented but not yet decided, and says per plan item whether its gate was met. The
items and their gates come from `docs/superpowers/plans/2026-11-11-overtake-remaining-lanes.md`; the entries they
decide are under "Not yet measured" in `docs/performance/release-notes.md`.

CI runs it as the workflow **Decision gates** (`.github/workflows/gates.yml`) and writes the report to the run's
summary and to the `decision-gates-<run>` artifact.

## When it runs

- On a pull request that carries the label `benchmark-gates`, on every push. About 45 minutes: ten rounds of about two minutes, then the BenchmarkDotNet session of about twenty.
- On a pull request that changes this folder or the workflow, without a label.
- The long experiments (E12 fillfactor sweep for A2, E3 broker stall for C1) on the label `benchmark-experiments`. About 3 hours.
- A label keeps its runs going on every later push. Remove it once the report is in.
- By hand from the Actions tab (`workflow_dispatch`), once the workflow is on the default branch.

## What is measured

Each round runs every arm once, each in its own process, and the order of the arms turns with the round. Ten rounds by default.

| Item | A (control) | B (candidate) | Harness | Gate |
| --- | --- | --- | --- | --- |
| B1 window | base commit | pull request | `Outbox.Comparisons --process`, `--broker`; BenchmarkDotNet `DispatchBenchmarks` | Process lane at 512 B ahead of the base commit and past the Wolverine and Slim rows; allocation per batch not above; end to end not below; a publisher that completes later not slower |
| C1 batch publish (`OutboxOptions.BatchPublish`) | `RabbitMQ.Client-confirmed-raw-p64`, `-p16`, `PrinczDispatcher-p16`, `-p64` | `RabbitMQ.Client-confirmed-raw-batch-p16`, `PrinczDispatcher-p16-batch`, `-p64-batch` | `--publishers`, `--broker` | The batch path at 16 reaches the per-message rate at 64 with no more allocation than per message at 16; end to end not below its twin. E3 with `--batch-publish`: duplicates after a stall within `PublishParallelism` |
| C2 chained claim (`OutboxOptions.ClaimWithSave`) | `drain-unchained-cb1` | `drain-chained-cb1` | `Outbox.Tuning --stage chain` through `delay_proxy.py` | Drain rate at least 10% higher where a database round trip costs 0.5 ms or more |
| E1 inbox duplicate | `Wolverine-store`; base commit | `Princz-repository` | `--inbox` | Duplicate at or below Wolverine-store in the same round |
| A1 delete on complete | `Wolverine`, `EricksonLopez` | `Princz-delete` | `--storage` | Complete at 512 B x 100 at or below both |
| A2 fillfactor | `L1-U` | `L1-UF`, `L1-UF60`, `L1-UF70` | E12 | WAL per message at least 25% below at 256 B and 1 KiB, claim p99 at most 1.1x, size at the end at most 1.25x |
| D1 read split | | | `Outbox.Tuning --read-split` | No verdict: the split is printed, direct and through the delay |

Two gates differ from the plan's wording, both because the plan's numbers were read on another machine:

- B1's "at or above 1.1M msg/s" is judged as what it stood for, past the Wolverine and Slim rows of the same round.
- B1's end-to-end check uses parallelism 64, because the base commit has no parallelism-16 row. `PrinczDispatcher-p64` publishes message by message in both builds, so the pair prices the window alone. Until `BatchPublish` became an option on 2026-11-12, the pull request's per-message rows were named `-permessage` and its `-p16` and `-p64` rows ran the batch path; the write-ups of that day use those names.

The gates' other clauses are tests, not measurements (`OutboxChainedReadTests`, `InboxDuplicateRollbackTests`, `RabbitMqBatchPublishTests`), and run in the test workflow.

## How a difference is judged

Both arms of a lane check are measured in the same rounds, so each round gives one ratio of B to A, and the ratios are judged. A slow minute of the host lands on both arms of a round and leaves their ratio alone; it widens both arms' ranges, which is why the hosted runner (two logical CPUs shared with PostgreSQL and RabbitMQ) decided almost nothing on ranges.

- **Shown** means B is ahead in every round and the median of the per-round ratios is at least what the host class can show: 5% on shared vCPUs (`shared`, the hosted runner), 3% on dedicated cores (`dedicated`), 1% on tuned bare metal (`bare-metal`), or the gate's own figure where it has one (10% for C2).
- **B1's process-lane speed checks allow one round in ten behind** (`ahead_share` 0.9 on the check; nine of ten rounds, and still every round of five). On the hosted runner that lane lost one or two rounds in every run after the first while its median gain was 7% to 19%, and the owner keeps B1. The median must still reach the threshold. Every other check needs every round.
- **At least five rounds** that measured both arms. Ten by default.
- **Ratios, not absolute times.** The report prints the median of the per-round changes, their range, and in how many rounds B was ahead.
- **Arms that are not measured in pairs** keep the repository rule (ranges that do not overlap) with a noise floor on top: the larger spread of the two arms, `(max - min) / median`. That is the BenchmarkDotNet session, which runs every launch of one job before the other's, and E12's arms.
- **Allocation** compares the lowest sample of each arm, with 1% tolerance: a one-off buffer only ever pushes a sample up.

Results per check: **met**; **not shown** (B not ahead in enough rounds, or ahead but by less than is needed); **worse** (B behind in every round by more than the host class calls level); **unclear** (a "not slower" check where B is behind by more than that, but not in every round); **not measured**.

Verdict per item: **gate met** when every required check is met; **worse** when a required check lost; **gate not met** otherwise; **not measured** when a required measurement is missing or failed. Only "not measured" fails the workflow: a gate that is not met is a result.

The workflow measures; the owner decides. A verdict from a shared runner with steal above about 1% deserves a second run before a change is dropped.

## Keeping the noise down

| Step | What the workflow does | What it needs from you |
| --- | --- | --- |
| Hardware | Runs on `vars.BENCHMARK_RUNNER`, default the hosted `ubuntu-24.04`. Builds finish before the first measurement, and every build and measurement holds `flock /tmp/outbox-benchmarks.lock` | A self-hosted runner label in the repository variable `BENCHMARK_RUNNER`, and `BENCHMARK_HOST_CLASS` = `dedicated` or `bare-metal`. Wrap other jobs on that machine in the same lock |
| Measure the host | `host.sh check` before measuring (steal from `vmstat`, `mpstat` when installed, `/proc/pressure/cpu`); `gates.py` records steal and CPU pressure around every harness process and the report tabulates them | Read the "Host noise" section before trusting a verdict |
| Bare-metal tuning | `gates.py` pins the harness with `taskset` when `BENCHMARK_HARNESS_CPUS` is set | `sudo benchmarks/Outbox.Gates/host.sh tune` (performance governor, turbo off, SMT off); `isolcpus=... nohz_full=...` on the kernel command line; `docker update --cpuset-cpus` for the containers |
| Method | Old and new library in one BenchmarkDotNet session (`base` and `head` jobs), Ratio column, five launches, `MemoryDiagnoser`, Mann-Whitney column at 3% | Nothing |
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
OUTBOX_GATES_BASE_ROOT=../../../outbox-base OUTBOX_GATES_LAUNCHES=5 dotnet run -c Release -- --filter '*' --artifacts ../../artifacts/gates/results/bdn
cd ../..
python3 benchmarks/Outbox.Gates/gates.py report artifacts/gates/results artifacts/gates/results/report.md --host-class shared --bdn artifacts/gates/results/bdn
```

One round takes about two minutes; `--steps process,inbox` runs a part. `--rounds 1` proves the plumbing and decides nothing. A developer workstation decides nothing either.

`OUTBOX_GATES_JOB=dry` (or `short`) makes the BenchmarkDotNet session a dry run; `--job Dry` on the command line would add a third job instead of changing the two.

## Files

- `gates.py`: `run` (the rounds), `report` (the verdicts), `experiments` (A2 from E12's `runs.csv` and `wal_records.csv`, C1's stall clause from E3's `runs.csv`). The steps and checks are the two tables at its top.
- `test_gates.py`: `python3 benchmarks/Outbox.Gates/test_gates.py`.
- `delay_proxy.py`: adds a fixed delay per direction in front of PostgreSQL for the chain step (0.25 ms each way by default, `--delay-ms`). The proxy costs time of its own, so trust the round trip the report's D1 section measured through it, not the nominal value.
- `host.sh`: `check`, `tune`, `restore`.
- `Outbox.Gates.csproj`, `Program.cs`, `DispatchBenchmarks.cs`: the BenchmarkDotNet session. `OutboxLibraryRoot` selects the checkout whose library a job builds against, so the benchmark source must compile against both commits.

## When an item is decided

Remove its checks from `CHECKS` in `gates.py` (and its arms from `STEPS` when nothing else reads them), move its release-notes entry out of "Not yet measured" with the numbers, and record a rejected item with its reason in `docs/performance/remaining-ideas.md`. A new undecided change gets a control in the same build, an arm in `STEPS` and its checks in `CHECKS`.
