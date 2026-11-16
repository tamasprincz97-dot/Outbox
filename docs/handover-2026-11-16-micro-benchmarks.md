# Handover 2026-11-16: micro-optimization benchmarks

The review of `docs/performance/micro-optimization-audit.md` and the benchmarks that decide it on CI. Nothing was measured when this was written, and no library source changed. The first CI run, its results and the actions that follow are in `docs/handover-2026-11-16-micro-results.md`.

## What exists now

- **Benchmarks:** `Princz.Outbox.Benchmark/Benchmarks/Micro`, 44 classes and 101 cases. One class is one item: `M01` to `M24` are the audit's ranks, `N01` to `N21` (no `N10`) are ideas found in the review. `Control` is the code before the change; every other method is a candidate.
- **Rounds:** `MicroBenchmark.Round` repeats every case `OUTBOX_MICRO_ROUNDS` times. BenchmarkDotNet runs the arms of one round next to each other, and the order turns with the round.
- **Report:** `benchmarks/Outbox.Micro/micro.py report` pairs the arms and judges the per-round ratios with `gates.judge` (imported from `benchmarks/Outbox.Gates/gates.py`). `test_micro.py` has 9 tests, one of which fails when a class has no line in `ITEMS`.
- **CI:** `.latchkey/workflows/micro.yml` with `ci/micro-decide.sh` and `ci/micro-measure.sh`. It runs on the commit-message marker `[benchmark-micro]`, on a change to the benchmarks, the script or the workflow, or by hand. After the rounds it runs `benchmarks/Outbox.Gates` with `6c89de5` (the commit before the audit) as base and the pull request as head.
- **Docs:** the section "Review of 2026-11-16" at the end of the audit (the table of classes, four refinements, twenty new ideas, eight leads without a benchmark), `benchmarks/Outbox.Micro/README.md`, one entry in `release-notes.md`, one line in `.claude/rules/benchmarks.md`.

## What was verified

- The solution builds with no error.
- All 101 cases executed once (`--job Dry`), exit 0. This found that BenchmarkDotNet's full JSON joins parameters with `&`, which the script now parses.
- `python benchmarks/Outbox.Micro/test_micro.py` passes.
- `benchmarks/Outbox.Gates` builds against a worktree of `6c89de5`.
- One smoke run of `N01` with five short rounds went through the whole path to a verdict. Its numbers are a lead and are in the audit under "Not done".

## What was not done

- **No CI run.** The workflow has never executed. The first run will show whether `flock`, the cache steps and the base worktree behave on the runner, and how long five rounds take (estimated at about an hour, not timed).
- **No library change.** N01 to N21 exist only as prototypes in the benchmarks.
- **No test run.** The test suite was not run, because only the benchmark project, scripts and docs changed.
- **`recommend` in `micro.py`** was a stub at commit `8c913ce` and is written since: keep or revert an applied item, apply or drop a candidate, reconsider a left-out one, and "owner decides" when time and memory disagree (`benchmarks/Outbox.Micro/README.md`).

## Next steps

1. Push the branch. The changed paths start the workflow; read the report in the job log or the `micro-optimization-benchmarks` artifact.
   Or measure on a machine with dedicated cores, where the report can trust 3% or 1% instead of 5%: `benchmarks/Outbox.Micro/dedicated-host.md`. `ci/micro-measure.sh` takes `OUTBOX_MICRO_ROUNDS` and `MICRO_AFFINITY` from the environment for that.
2. If a verdict comes from a runner with steal above about 1% (`host.sh check` prints it at the start of the measure step), run the workflow again before acting on it.
3. Decide each item from the report. Apply the candidates that earned their place, in this order of expected worth: N01 (ownership check without sorts), N04 (no row fetch in `Classify`), M23 with N02 (bulk ids), N19 (reset the bound inserts), N14 and N15 (state machines per publish). Revert an applied item that shows nothing only if its code is harder to read than what it replaced.
4. For each applied item: tests named in the audit's risk column, the release-notes entry moved out of "not measured" with the numbers, and a rejected item recorded in `docs/performance/remaining-ideas.md`.

## Noticed and left alone

- `docs/performance/release-notes.md` says the library is compiled with `[module: SkipLocalsInit]`. No project carries that attribute; only `NpgsqlOutboxReadBatch.RequireOwned` has it.
- `.claude/rules/library.md` says the three codec projects grant internals; they have no `Global.cs`.
- Skills: `egorbo/blazingfastdotnet@blazing-fast-dotnet` is installed at user level since. `dotnet/runtime@performance-benchmark` does not exist under that name; it is `dotnet/runtime@microbenchmark` now and is installed too. It compares two builds of the runtime itself and drives a bot that serves only `dotnet/runtime` pull requests, so little of it applies here.
- `benchmarks/Outbox.Gates/README.md` names the pinning variable `BENCHMARK_HARNESS_CPUS`; `gates.py` and `host.sh` read `GATES_HARNESS_CPUS`.
