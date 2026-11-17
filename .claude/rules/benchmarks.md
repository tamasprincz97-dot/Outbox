---
paths:
  - "benchmarks/**"
  - "Princz.Outbox.Benchmark/**"
  - "docs/performance/**"
---

# Benchmarks and experiments

## Who measures

The owner runs the benchmarks on a quiet machine and decides from them what stays. Your part is to make a change measurable: implement it, test it, add the row, arm or probe that measures it, and build the harness. A smoke run of under a minute that proves a probe works is fine.

A developer workstation is too noisy to decide a gate: identical configurations have differed by a factor of two there. A gate is decided on the CI runner or a quiet Linux host, with A and B interleaved, at least five samples, and ranges that do not overlap.

## Safety

- The harnesses truncate the outbox schema. Point them only at a disposable database.
- Leave the library source alone while a BenchmarkDotNet run is going. It rebuilds from source, and an edit breaks the run.
- Before a BenchmarkDotNet run, remove any git worktree inside the repository folder (`git worktree remove`). A nested one, such as the `artifacts/leased-baseline` that `benchmarks/LeasedBaseline.props` asks for, gives BenchmarkDotNet two projects with one name.
- Start a long run from the main session. A run that a subagent started in the background ends when the subagent ends.

## Making a change measurable

- Give every performance change a control in the same build. Prefer a wrapper in the harness that hides the new path to a switch in the library. Where the owner made the new path an option (`OutboxOptions.BatchPublish`, `ClaimWithSave`), the row with the option off is the control.
- `Outbox.Comparisons` keeps one dispatcher per row and batch size, as a worker does.
- A new comparison row needs four things: the row in its lane file, the lane's `Limitations` text, the row list in `benchmarks/Outbox.Comparisons/README.md`, and a passing `python benchmarks/Outbox.Comparisons/test_compare_results.py`.
- A removed or renamed row goes into `RETIRED_LEASE_ROWS` in `compare_results.py`, or the report warns that a row was lost.

## What runs where

- `benchmarks/compose.yml`: the benchmark database and broker, with the settings of `benchmarks/postgresql.conf`. `PG_CHECKPOINT_TIMEOUT=30s` (or `5min`) gives E12 its checkpoint interval on the same database.
- `benchmarks/Outbox.Comparisons`: this library against others, in lanes (producer, read, complete, process, publishers, endtoend, inbox). `run-ci.sh` runs them all. The CI workflow measures the base commit and the pull request and applies an allocation gate through `compare_results.py`.
- `benchmarks/Outbox.Gates`: the changes that wait for a decision. The Latchkey CI workflow `.latchkey/workflows/gates.yml` measures the base commit and the pull request in turns (commit-message marker `[benchmark-gates]`; `[benchmark-experiments]` for the E3 stall comparison against the base commit) and reports per plan item whether its gate was met. It judges the per-round ratio of B to A (ahead in every round, or nine of ten where a check allows it; median above what the host can show), because the hosted runner's ranges are too wide to decide on. An undecided change needs an arm in `STEPS` and its checks in `CHECKS` of `gates.py`; a decided one leaves both. Both are empty since the items of plan 2026-11-11 were decided on 2026-11-12, and the gates job is skipped while they are.
- `Princz.Outbox.Benchmark/Benchmarks/Micro`: one A/B class per micro-optimization (`Control` against candidates, one process). The Latchkey CI workflow `.latchkey/workflows/micro.yml` runs them in interleaved rounds (commit-message marker `[benchmark-micro]`) and `benchmarks/Outbox.Micro/micro.py` judges the per-round ratios with the rule of `gates.py`. A new class needs its line in `ITEMS` of `micro.py`.
- `benchmarks/Outbox.Tuning`: this library against itself, in stages (`--stage`), plus `--read-split`.
- `benchmarks/Experiments/eN-*`: one harness per experiment. Results folders are git-ignored; the write-ups are `docs/performance/experiments-*.md`.
- `Princz.Outbox.Benchmark`: BenchmarkDotNet micro-benchmarks. CI runs each once as a dry job.
- The CommandPool adapter (`COMMAND_POOL_CANDIDATE`) and `benchmarks/LeasedBaseline.props` (the frozen lease-era baseline) are measurement controls. Leave them as they are.

## E12 (table layouts and WAL)

Its PostgreSQL container needs `wal_keep_size=4GB` or more (`benchmarks/postgresql.conf` has 8GB). Without it a checkpoint removes the measured window's WAL before `pg_get_wal_stats` reads it, and `wal_records.csv` stays empty (SQLSTATE 58P01).

## Write-ups

State the host, the sample count and what was not measured. Record a rejected idea with its reason, so it is not tried again. Call a single run a lead, and keep it apart from findings.
