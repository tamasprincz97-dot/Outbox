#!/usr/bin/env bash
# Duplicates after a broker stall (E3): the base commit ($HOME/outbox-base), this build, and this build's batch path
# (OutboxOptions.BatchPublish). Each run starts its own RabbitMQ and pauses it; five repetitions per arm.
set -euo pipefail

export BASE_ROOT="$HOME/outbox-base"
flock -o "$BENCHMARK_LOCK" bash -euo pipefail -c '
  dotnet build benchmarks/Experiments/e3-parallelism -c Release --artifacts-path artifacts/gates/e3 -v minimal
  dotnet build "$BASE_ROOT/benchmarks/Experiments/e3-parallelism" -c Release --artifacts-path artifacts/gates/e3-base -v minimal'
bash benchmarks/Outbox.Gates/host.sh check
mkdir -p results
e3() { # name, assembly, extra arguments
  flock -o "$BENCHMARK_LOCK" dotnet "$2" "${@:3}" --arms 16,64 --reps 5 --budget-minutes 20 --output "$PWD/results/$1" > "results/$1.log" 2>&1 \
    || { tail -100 "results/$1.log"; exit 1; }
}
e3 e3-base artifacts/gates/e3-base/bin/e3-parallelism/release/e3-parallelism.dll
e3 e3 artifacts/gates/e3/bin/e3-parallelism/release/e3-parallelism.dll
e3 e3-batch artifacts/gates/e3/bin/e3-parallelism/release/e3-parallelism.dll --batch-publish
