# Decision gates

Measures the changes that are implemented but not yet decided, and says per plan item whether its gate was met.

CI runs it as the Latchkey CI workflow **Decision gates** (`.latchkey/workflows/gates.yml`) and writes the report to the
job log and to the `decision-gates` artifact on the run page, kept 7 days.

## What waits for a decision

Two items from `docs/performance/not-measured-2026-11-12.md`, both started by hand because their base is not the merge base:

- **T1**, the reused time limits (`OutboxPhaseDeadline`, `f7613c2`): the process lane against the commit before the change. Run with the input `base` = `d7bc78e`.
- **C2** at a slower database (`OutboxOptions.ClaimWithSave`, off by default): the chain stage through `delay_proxy.py`. Run with `delay_ms` = `0.5` (a round trip about 1.8 ms with the proxy's own cost); it reads no base arm.

The stall comparison of `main` against the commit before PR #10 is a separate run: `gates` = `false`, `experiments` = `true`, `base` = `07a1aab`.

The items of `docs/superpowers/plans/2026-11-11-overtake-remaining-lanes.md` (B1, C1, C2, E1, A1, A2) were measured here
in five runs and decided by the owner on 2026-11-12. The runs, the numbers and the decisions are in
`docs/performance/decision-gates-2026-11-12.md`; what stayed unmeasured is in
`docs/performance/not-measured-2026-11-12.md`. Their steps and checks are in this file's history before that date.

One comparison still runs, on the marker `[benchmark-experiments]`: duplicates after a broker stall (E3), this build and
its batch path (`OutboxOptions.BatchPublish`) against the base commit. See "The stall comparison".

## Adding an undecided change

Give the change a control in the same build (`.claude/rules/benchmarks.md`), then in `gates.py`:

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
message of the pull request, each on a line of its own, read by `ci/gates-decide.sh`:

- On a pull request with a commit whose message carries `[benchmark-gates]`, on every push, while `gates.py` holds a step or a check. Ten rounds of about two minutes, then the BenchmarkDotNet session of about twenty when a check reads it.
- On a pull request that changes this folder or the workflow, without a marker, under the same condition.
- The stall comparison on the marker `[benchmark-experiments]`. About 15 minutes.
- E12's `partitioning` preset on the marker `[benchmark-e12]`. About 2.5 hours on a `large` runner; see "The E12 job".
- A marker keeps its runs going on every later push of the pull request. To stop them, start the workflow by hand instead (an empty commit `git commit --allow-empty -m "[benchmark-gates]"` adds one).
- By hand with **Run workflow** on the Latchkey **Runs** page, or `latchkey workflows run gates.yml --ref <branch>` (`workflow_dispatch`, inputs `rounds`, `delay_ms`, `experiments`, `gates`, `base`, and `e12` with the `e12_*` inputs). `gates` defaults to `true`, so an E12-only run sets `gates` = `false`, or it also starts the gates job of about 150 minutes.

## How a difference is judged

Both arms of a lane check are measured in the same rounds, so each round gives one ratio of B to A, and the ratios are judged. A slow minute of the host lands on both arms of a round and leaves their ratio alone; it widens both arms' ranges, which is why the hosted runner (two logical CPUs shared with PostgreSQL and RabbitMQ) decided almost nothing on ranges.

- **Shown** means B is ahead in every round and the median of the per-round ratios is at least what the host class can show: 5% on shared vCPUs (`shared`, the hosted runner), 3% on dedicated cores (`dedicated`), 1% on tuned bare metal (`bare-metal`), or the gate's own figure where it has one.
- **A check can allow one round in ten behind** (`ahead_share` 0.9; nine of ten rounds, and still every round of five). On the hosted runner B1's process lane lost one or two rounds in most runs while its median gain was 7% to 19%. The median must still reach the threshold.
- **At least five rounds** that measured both arms. Ten by default.
- **Ratios, not absolute times.** The report prints the median of the per-round changes, their range, and in how many rounds B was ahead.
- **Arms that are not measured in pairs** keep the repository rule (ranges that do not overlap) with a noise floor on top: the larger spread of the two arms, `(max - min) / median`. That is the BenchmarkDotNet session, which runs every launch of one job before the other's.
- **Allocation** compares the lowest sample of each arm, with 1% tolerance: a one-off buffer only ever pushes a sample up.

Results per check: **met**; **not shown** (B not ahead in enough rounds, or ahead but by less than is needed); **worse** (B behind in every round by more than the host class calls level); **unclear** (a "not slower" check where B is behind by more than that, but not in every round); **not measured**.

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

## The E12 job

The job `e12` runs E12 (`benchmarks/Experiments/e12-split-layout`) through `ci/gates-e12.sh` on a `large` runner
(8 vCPU, 30 GB): its own PostgreSQL, `outbox-e12-pg`, on two cores, the harness on the other two. It answers two open
questions, and the rules (applied in `results.md`) give the verdicts; the job measures, the owner decides. For A2,
`results.md` applies the plan's gate to ship (plan 2026-11-11 item A2: WAL/msg at least 25% below `L1-U` at 256 B and
1 KiB, claim p99 at most 1.1x, heap at the end at most 1.25x) to `L1-UF`, `L1-UF60`, `L1-UF70` and `S-UF`, per payload;
the gate needs 256 B and 1 KiB, which are separate runs, so the two `results.md` are read together by hand.
Each run is at most 180 minutes (Latchkey's limit), so the questions are cut into presets that fit. Start it by hand
with these inputs; leave the other `e12_*` inputs empty.

| question | inputs | E12's estimate |
|---|---|---|
| Partitioning (`docs/storage-layouts.md`, "Partitioning by id"), the partition cap, dead letters and L1-LP | `gates` = `false`, `e12` = `true`, `e12_preset` = `partitioning` | 29 cells, 87 runs, 2 h 09 min |
| A2: repeat the 660 s, five-minute-checkpoint row at 1 KiB, with fillfactor 50, 60 and 70 | `gates` = `false`, `e12` = `true`, `e12_preset` = `fillfactor` | 4 cells, 12 runs, 2 h 17 min |
| A2's gate at 256 B | as above, plus `e12_payloads` = `256` | 2 h 17 min |
| A2 at 4 KiB, profile M and 64 KiB | as above, plus `e12_payloads` = `4kj`, then `M`, then `64k` (one run each) | 2 h 17 min each |
| A2 on the Split layout (`S-UF` against `S-U`) | `e12_preset` = `fillfactor-split` (1k and M) | 4 cells, 12 runs, 2 h 17 min |
| A2 on PostgreSQL 18 (data checksums on) | any of the A2 rows plus `e12_postgres` = `postgres:18.6-alpine` | the same |
| Plumbing check | `e12_preset` = `smoke` | about a minute |

- **Results.** The artifact `decision-gate-e12` (7 days) holds `results/e12/<preset>-pg<major>/`; `results.md` is also in the job log.
- **One host per run.** Arms are interleaved within a run, so compare arms inside one `results.md`. Rows of separate runs (PostgreSQL 17 against 18, one payload against another) come from different VMs.
- **Cost.** About $1.40 to $1.55 per preset run at the `large` list rate ($0.01 a minute), up to $1.80 at the 180-minute limit.
- **Server.** `benchmarks/postgresql.conf` (`shared_buffers` 1GB, as on the server of the 2026-11-12 A2 lead), with E12's pins on the command line.
  With 30 s checkpoints `max_wal_size` and `wal_keep_size` are 4GB (the design's); with 5-minute checkpoints 8GB as the
  lead, 16GB at `16kj`, and 24GB / 32GB at `64k`, where WAL arrives at about 36 MB/s, so checkpoints stay timed and
  the window's WAL survives for `wal_records.csv`. The run is refused when the disk under Docker has less than
  `wal_keep_size` plus 10 GB free. `results.md`'s "Window conditions" names any run with a checkpoint requested by WAL
  volume or without its WAL record breakdown, and its Environment lists `shared_buffers`, `max_wal_size`,
  `wal_keep_size` and `data_checksums`.
- **Not like-for-like with the lead.** The settings match, the host does not: the lead ran on a 2-vCPU host that shared
  its cores with the harness and had a 2.5 GB memory limit. A CI row repeats the lead's method, not its machine.
- **Time limit.** E12 is stopped 12 minutes before the job's 180, counted from the script's start, which leaves the
  earlier steps, the kill grace and the upload their time; a cut run still uploads a partial `results.md`.
- **`custom`** narrows the standard profile with `e12_arms` and `e12_payloads`; a selection whose estimate does not fit 180 minutes is refused before anything starts.

## Keeping the noise down

| Step | What the workflow does | What it needs from you |
| --- | --- | --- |
| Hardware | Runs on a Latchkey `small` runner (2 vCPU VM, host class `shared`). Builds finish before the first measurement, and every build and measurement holds `flock /tmp/outbox-benchmarks.lock` | A larger or custom Latchkey runner in `runs-on:` and `HOST_CLASS` = `dedicated` or `bare-metal` in `.latchkey/workflows/gates.yml`. Latchkey CI has no repository variables |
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

With no step in `STEPS`, `run` measures nothing and `report` says that nothing waits. One round takes about two minutes; `--steps process,inbox` runs a part. `--rounds 1` proves the plumbing and decides nothing. A developer workstation decides nothing either. `--read-split 500` adds the read-split probe (`Outbox.Tuning --read-split`) after the rounds.

`OUTBOX_GATES_JOB=dry` (or `short`) makes the BenchmarkDotNet session a dry run; `--job Dry` on the command line would add a third job instead of changing the two.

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

## Files

- `gates.py`: `run` (the rounds), `report` (the verdicts), `experiments` (the stall comparison from E3's `runs.csv`), `pending` (whether there is anything to measure). The steps and checks are the two tables at its top.
- `test_gates.py`: `python3 benchmarks/Outbox.Gates/test_gates.py`. Its report tests carry their own sample checks, so they do not depend on what is pending.
- `delay_proxy.py`: adds a fixed delay per direction in front of PostgreSQL for a delayed step (0.25 ms each way by default, `--delay-ms`). The proxy costs time of its own: an empty round trip through it measured 0.76 ms at the default.
- `host.sh`: `check`, `tune`, `restore`.
- `Outbox.Gates.csproj`, `Program.cs`, `DispatchBenchmarks.cs`: the BenchmarkDotNet session. `OutboxLibraryRoot` selects the checkout whose library a job builds against, so the benchmark source must compile against both commits. The workflow runs it only while a check reads a `bdn` cell.

## When an item is decided

Remove its checks from `CHECKS` in `gates.py` (and its arms from `STEPS` when nothing else reads them), move its release-notes entry out of "Not yet measured" with the numbers, and record a rejected item with its reason in `docs/performance/remaining-ideas.md`. A new undecided change gets a control in the same build, an arm in `STEPS` and its checks in `CHECKS`.
