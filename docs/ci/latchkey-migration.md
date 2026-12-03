# Moving CI from GitHub Actions to Latchkey CI

Status on 2026-11-12: the workflow files are written and pass Latchkey's validator. None has run on a Latchkey runner.
Each step below says how to check it before going to the next.

## What was moved

| GitHub Actions file (removed) | Latchkey CI file | Helper scripts |
| --- | --- | --- |
| `.github/workflows/tests.yml` | `.latchkey/workflows/tests.yml` | `ci/tests-decide.sh`, `ci/changed-files.sh`, `ci/collect.sh` |
| `.github/workflows/benchmarks.yml` | `.latchkey/workflows/benchmarks.yml` | `ci/comparison-*.sh`, `ci/services.sh`, `ci/base-commit.sh` |
| `.github/workflows/gates.yml` | `.latchkey/workflows/gates.yml` | `ci/gates-*.sh`, `ci/services.sh`, `ci/base-commit.sh` |

The differences from GitHub Actions are listed in `docs/performance/release-notes.md` (Breaking (CI)). In short:
labels are commit-message markers (`[benchmark-base-broken]`, `[benchmark-gates]`, `[benchmark-experiments]`), a
`decide` job does what `paths:` did, reports are in the job log, artifacts last 7 days, and a new push no longer
cancels a running measurement.

## Step 1. Check the connection

1. In the Latchkey dashboard, confirm the GitHub app is installed on `tamasprincz97-dot/Outbox` and the repository
   is listed under Managing repositories.
2. Latchkey's migration PR #11 (tests only, against `main`) started no run within its first minutes. Find out why
   before relying on any check: the Runs page, or `list_runs` with `pr: 11`, shows whether a run was recorded and its
   reason (`no_workflow_file`, `no_workflow_matched`, a refusal on the `Latchkey / plan` check).
3. Done when a push to a pull request shows a `Latchkey / plan` check on GitHub.

## Step 2. Close the superseded migration PR

1. Close PR #11 without merging. This branch carries its file (`tests.yml`) plus the other two pipelines, and the
   two would conflict on `main`.
2. Do not run Latchkey's `apply_migration` again for this repository: the files here are written by hand.

## Step 3. Choose how the first runs count

This branch removes the GitHub Actions files, so on its commits nothing keeps the Latchkey pipelines on trial.

- **Safer:** under Migrate, choose **Move CI to Latchkey** to put the repository in advisory mode first. Every
  failure is then written as a neutral `Advisory: failed` check that blocks nothing, while the runs are checked.
- **Direct:** skip advisory mode; a failing Latchkey job fails its check at once.

Either way, do not make any Latchkey check required in branch protection yet (Latchkey's own advice: a check it
cannot write stays absent and blocks the merge).

## Step 4. Tell Latchkey which file replaces which

On Migrate → **Connect**, answer for each Latchkey file the GitHub Actions file it replaces, by the same name (table
above). Until this is answered, a commit that still holds a GitHub Actions file (`main`, until this branch merges)
runs the Latchkey pipelines on trial, and Switch to Latchkey CI waits.

## Step 5. Open the pull request and watch the first runs

Open a pull request from `perf/remaining-lanes` (or push to the one that is open). Expected on it:

| Workflow | Job | Expected | Check |
| --- | --- | --- | --- |
| tests | `decide` | `run=true` (the branch changes `.cs` files) | job log ends with `run=true` |
| tests | `tests(layout=SingleTable)`, `tests(layout=Split)` | pass, about 10 minutes each | Testcontainers reaches the runner's Docker; the `regression-results-*` artifact holds the `.trx` |
| tests | `benchmarks-dry` | pass | every BenchmarkDotNet benchmark runs once |
| benchmarks | `decide` | `run=true` | |
| benchmarks | `compare` | pass or a real allocation finding, up to 120 minutes | base measured into `baseline/`, report in the log, `comparison-results` artifact |
| gates | `decide` | `gates=false` (`gates.py` holds nothing), `experiments=false` | the gates and experiments jobs show skipped |

Follow them with `wait_run` / `get_run_status` (MCP) or the Runs page. A failure on Latchkey: `get_failure_bundle`
with the job's attempt id. Things most likely to need a fix, in order:

1. `ci/base-commit.sh` and `ci/changed-files.sh` (`git fetch --unshallow` with the job's read-only token).
2. `ci/services.sh` (`docker run` with `127.0.0.1` port bindings on the runner).
3. The NuGet cache steps (`latchkey/cache-restore`/`cache-save` into `~/.nuget/packages`).
4. Time: `compare` measures two commits on 2 vCPU; raise `runs-on` to `medium` if it nears 120 minutes.

## Step 6. Check the optional paths once

These do not run on an ordinary push, so start each once, with the owner's go-ahead (each is a long measurement):

1. Gates by hand: `run_workflow` with `workflow: gates.yml`, `ref: perf/remaining-lanes`, `inputs: {experiments: "true"}`.
   With `gates.py` empty only `experiments` runs (about 15 minutes of E3 plus builds). Check that Testcontainers can
   `docker pause` the broker and that `results/experiments.md` is in the log.
2. The waiver: a commit carrying `[benchmark-base-broken]` on a pull request whose base cannot be measured passes
   with the warning. Optional; it only matters when a base breaks.
3. The skip: a pull request that changes only docs shows `run=false` and skipped jobs in tests and benchmarks.

## Step 7. Compare cost and duration

`list_jobs` / `get_batch` give `cost_usd` per job. Validator ceilings per run: tests $0.25, benchmarks $0.32,
gates $0.62. Compare the durations with the last GitHub Actions runs; if a measurement is slower than on GitHub,
note it, because the allocation gate and the gate thresholds were tuned on GitHub's runner.

## Step 8. Merge and switch

1. Merge the pull request once Step 5 is green. From then on `main` holds no GitHub Actions file, so GitHub Actions
   runs nothing for this repository.
2. In the dashboard, **Switch to Latchkey CI** (leaves advisory mode, if Step 3 chose it). There is nothing left for
   its pull request to remove.
3. Check the first push to `main`: tests run, and benchmarks run only if the merge touched the library or the
   harness. The Monday 03:00 UTC schedule starts from `main` once the file is there; check the first one on the
   Runs page (a scheduled run writes no check on GitHub).

## Step 9. Branch protection (later)

After a week or so of runs without Latchkey's own faults, consider requiring `Latchkey / tests.yml / tests(layout=SingleTable)`
and `...(layout=Split)`. Latchkey advises against requiring its checks yet; read "The promise" in
https://latchkey.dev/documentation/workflow-files before you do.

## Rollback

Revert the migration commit on the branch, or on `main` after the merge: it restores `.github/workflows/*.yml`, and
GitHub Actions runs again on the next push. Deleting `.latchkey/workflows/` stops Latchkey CI
(`no_workflow_file`).

## What is not done

- Nothing has run on a Latchkey runner; Step 5 is the first real test.
- `ci/services.sh` and `reset-ci.sh` were checked locally (both containers healthy, reset works), on other ports
  because 55432 was in use; the decide scripts were checked in a local shallow clone. The rest was not run.
- The benchmark numbers from Latchkey's runner have not been compared with GitHub's; until they are, a gate decided
  there is a lead, not a finding ([benchmark-rules.md](../performance/benchmark-rules.md); then an earlier rules file, deleted in `c685dd8`).
