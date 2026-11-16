#!/usr/bin/env bash
# Builds both commits, then measures the base ($HOME/outbox-base) and this build in turns into ./results.
# Rounds and delay come from the manual run's inputs, else 10 and 0.25.
set -euo pipefail

export BASE_ROOT="$HOME/outbox-base"
# Every build finishes before the first measurement starts. -o keeps the lock in flock itself: MSBuild nodes and build
# servers outlive the build, and if they inherited the lock they would hold it until they exit.
flock -o "$BENCHMARK_LOCK" bash -euo pipefail -c '
  dotnet build benchmarks/Outbox.Comparisons -c Release --artifacts-path artifacts/gates/head -p:RunAnalyzers=false -v minimal
  dotnet build benchmarks/Outbox.Tuning -c Release --artifacts-path artifacts/gates/tuning -p:RunAnalyzers=false -v minimal
  dotnet build "$BASE_ROOT/benchmarks/Outbox.Comparisons" -c Release --artifacts-path artifacts/gates/base -p:RunAnalyzers=false -v minimal
  dotnet build benchmarks/Outbox.Gates -c Release -v minimal'
bash benchmarks/Outbox.Gates/host.sh check
flock -o "$BENCHMARK_LOCK" python3 benchmarks/Outbox.Gates/gates.py run results \
  --rounds "${LATCHKEY_INPUT_ROUNDS:-10}" --delay-ms "${LATCHKEY_INPUT_DELAY_MS:-0.25}" \
  --head-comparisons artifacts/gates/head/bin/Outbox.Comparisons/release/Outbox.Comparisons.dll \
  --base-comparisons artifacts/gates/base/bin/Outbox.Comparisons/release/Outbox.Comparisons.dll \
  --head-tuning artifacts/gates/tuning/bin/Outbox.Tuning/release/Outbox.Tuning.dll
