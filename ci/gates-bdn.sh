#!/usr/bin/env bash
# Old and new library in one BenchmarkDotNet session. A benchmark that fails is the report's to say, with the other
# results beside it, so this never fails the step.
set -uo pipefail

workspace=$PWD
export OUTBOX_GATES_BASE_ROOT="$HOME/outbox-base" OUTBOX_GATES_LAUNCHES=5
cd benchmarks/Outbox.Gates
flock -o "$BENCHMARK_LOCK" dotnet run -c Release --no-build -- --filter '*' --buildTimeout 600 --artifacts "$workspace/results/bdn" > "$workspace/results/bdn.log" 2>&1 \
  || echo "warning: a BenchmarkDotNet benchmark failed; see the report and results/bdn.log."
exit 0
