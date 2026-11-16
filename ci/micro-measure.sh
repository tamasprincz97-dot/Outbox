#!/usr/bin/env bash
# Runs every micro-optimization benchmark (Princz.Outbox.Benchmark/Benchmarks/Micro) for OUTBOX_MICRO_ROUNDS rounds into
# ./results/micro, then the dispatcher through the library before the audit and now (benchmarks/Outbox.Gates, base and
# head) into ./results/session. A benchmark that fails is the report's to say, with the other results beside it, so
# only a failed build fails this step. Rounds come from the manual run's input, else OUTBOX_MICRO_ROUNDS, else 5.
# MICRO_AFFINITY is a processor mask for the measured processes (12 is cores 2 and 3); see
# benchmarks/Outbox.Micro/dedicated-host.md.
set -uo pipefail

workspace=$PWD
export OUTBOX_MICRO_ROUNDS="${LATCHKEY_INPUT_ROUNDS:-${OUTBOX_MICRO_ROUNDS:-5}}"
affinity=${MICRO_AFFINITY:+--affinity $MICRO_AFFINITY}
mkdir -p results
# Every build finishes before the first measurement starts. -o keeps the lock in flock itself: MSBuild nodes and build
# servers outlive the build, and if they inherited the lock they would hold it until they exit.
flock -o "$BENCHMARK_LOCK" bash -euo pipefail -c '
  dotnet build Princz.Outbox.Benchmark -c Release -p:RunAnalyzers=false -v minimal
  dotnet build benchmarks/Outbox.Gates -c Release -v minimal' || exit 1
bash benchmarks/Outbox.Gates/host.sh check

# One launch per case and round; the rounds are the repetitions. A case is a loop of microseconds, so the cost of calling
# it is not measured apart, and six warm-up and twelve measured iterations of a quarter second each are enough.
flock -o "$BENCHMARK_LOCK" dotnet run -c Release --no-build --project Princz.Outbox.Benchmark -- \
  --filter 'Princz.Outbox.Benchmark.Micro.*' --launchCount 1 --warmupCount 6 --iterationCount 12 --iterationTime 250 \
  --noOverheadEvaluation --buildTimeout 600 $affinity --artifacts "$workspace/results/micro" > "$workspace/results/micro.log" 2>&1 \
  || echo "warning: a micro benchmark failed; see the report and results/micro.log."

if [ -n "${MICRO_BASE_COMMIT:-}" ]; then
  # Outside the repository folder: BenchmarkDotNet must not find two projects with one name.
  git worktree add "$HOME/outbox-micro-base" "$MICRO_BASE_COMMIT" || exit 1
  export OUTBOX_GATES_BASE_ROOT="$HOME/outbox-micro-base" OUTBOX_GATES_LAUNCHES=5
  (cd benchmarks/Outbox.Gates && flock -o "$BENCHMARK_LOCK" dotnet run -c Release --no-build -- --filter '*' --buildTimeout 600 $affinity \
    --artifacts "$workspace/results/session" > "$workspace/results/session.log" 2>&1) \
    || echo "warning: the dispatcher session failed; see the report and results/session.log."
fi
exit 0
