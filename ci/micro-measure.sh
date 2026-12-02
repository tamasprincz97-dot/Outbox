#!/usr/bin/env bash
# Runs every micro-optimization benchmark (Princz.Outbox.Benchmark/Benchmarks/Micro) for OUTBOX_MICRO_ROUNDS rounds into
# ./results/micro, then the dispatcher through the library before the audit and now (benchmarks/Outbox.Gates, base and
# head, interleaved in the same number of rounds) into ./results/session. A benchmark that fails is the report's to say,
# with the other results beside it, so only a failed build fails this step. Rounds come from the manual run's input, else
# OUTBOX_MICRO_ROUNDS, else 5. MICRO_AFFINITY is a processor mask for the measured processes (12 is cores 2 and 3); see
# benchmarks/Outbox.Micro/dedicated-host.md. MICRO_WARMUP, MICRO_ITERATIONS and MICRO_ITERATION_TIME (milliseconds) set
# the schedule within a process, so a shorter one can be compared with the default (methodology review, fix 11).
# The schedule's defaults (8 warm-up and 16 measured iterations of 200 ms; 6 and 12 of 250 ms before 2026-12-02) narrow
# each process's median; they cannot remove a process's speed mode, which only rounds and the interleaved pass
# (ci/micro-interleaved.sh, a job of its own) address.
# MICRO_FILTER narrows the cases (default every micro class), e.g. 'Princz.Outbox.Benchmark.Micro.P0*' for the ProtoPromise
# items of docs/performance/protopromise-benchmarks-guide.md. MICRO_COUNTERS adds BenchmarkDotNet's hardware counters
# (--counters, e.g. 'InstructionRetired+TotalCycles'); Windows with an administrator shell only; the counts are in the full JSON reports, micro.py does not read them.
set -uo pipefail

workspace=$PWD
export OUTBOX_MICRO_ROUNDS="${LATCHKEY_INPUT_ROUNDS:-${OUTBOX_MICRO_ROUNDS:-5}}"
# The CI job's fixed timeout of 180 minutes fits at most 6 rounds (measured: 5 took 2 h 29 min, micro.yml), so more are
# refused before anything builds. A host without that limit raises it with MICRO_MAX_ROUNDS (e.g. 10).
max_rounds=${MICRO_MAX_ROUNDS:-6}
[[ "$OUTBOX_MICRO_ROUNDS" =~ ^[1-9][0-9]*$ ]] ||
  { echo "rounds must be a positive whole number, got '$OUTBOX_MICRO_ROUNDS'" >&2; exit 2; }
(( OUTBOX_MICRO_ROUNDS <= max_rounds )) || {
  echo "refusing $OUTBOX_MICRO_ROUNDS rounds: at most $max_rounds fit the CI job's 180 minutes (about 27 min per round" \
    "with the fixed part); set MICRO_MAX_ROUNDS on a host without that limit" >&2
  exit 2
}
affinity=${MICRO_AFFINITY:+--affinity $MICRO_AFFINITY}
counters=${MICRO_COUNTERS:+--counters $MICRO_COUNTERS}
warmup=${MICRO_WARMUP:-8}
iterations=${MICRO_ITERATIONS:-16}
iteration_time=${MICRO_ITERATION_TIME:-200}
mkdir -p results/micro

# One lock for everything that builds or measures. Git Bash on Windows has no flock; there the command runs unlocked.
# -o keeps the lock in flock itself: MSBuild nodes and build servers outlive the build, and if they inherited the lock
# they would hold it until they exit.
locked() {
  if command -v flock > /dev/null 2>&1; then flock -o "$BENCHMARK_LOCK" "$@"; else "$@"; fi
}

# Every build finishes before the first measurement starts.
locked bash -euo pipefail -c '
  dotnet build Princz.Outbox.Benchmark -c Release -p:RunAnalyzers=false -v minimal
  dotnet build benchmarks/Outbox.Gates -c Release -v minimal' || exit 1
bash benchmarks/Outbox.Gates/host.sh check

# Every measured process inherits these; the report prints them beside the GC mode.
env | grep -E '^(DOTNET|COMPlus)_' > results/micro/environment.txt || true

# One launch per case and round; the rounds are the repetitions. Every case is a loop (the nanosecond classes loop over
# rows), so BenchmarkDotNet's cost of calling it, under 1 ns per operation, is not measured apart: evaluating it would
# add variance.
locked dotnet run -c Release --no-build --project Princz.Outbox.Benchmark -- \
  --filter "${MICRO_FILTER:-Princz.Outbox.Benchmark.Micro.*}" --launchCount 1 --warmupCount "$warmup" --iterationCount "$iterations" \
  --iterationTime "$iteration_time" --noOverheadEvaluation --buildTimeout 600 $affinity $counters \
  --artifacts "$workspace/results/micro" > "$workspace/results/micro.log" 2>&1 \
  || echo "warning: a micro benchmark failed; see the report and results/micro.log."

if [ -n "${MICRO_BASE_COMMIT:-}" ]; then
  # Outside the repository folder: BenchmarkDotNet must not find two projects with one name.
  git worktree add "$HOME/outbox-micro-base" "$MICRO_BASE_COMMIT" || exit 1
  # One launch per job and round; base and head run next to each other in each round, and the report pairs them.
  export OUTBOX_GATES_BASE_ROOT="$HOME/outbox-micro-base" OUTBOX_GATES_ROUNDS="$OUTBOX_MICRO_ROUNDS" OUTBOX_GATES_LAUNCHES=1
  (cd benchmarks/Outbox.Gates && locked dotnet run -c Release --no-build -- --filter '*' --buildTimeout 600 $affinity \
    --artifacts "$workspace/results/session" > "$workspace/results/session.log" 2>&1) \
    || echo "warning: the dispatcher session failed; see the report and results/session.log."
fi
exit 0
