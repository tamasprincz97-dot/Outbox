#!/usr/bin/env bash
# Builds what the selected items need, then measures them in turns into ./results: this build, and the base commit
# ($HOME/outbox-base) only when an item reads it. Items, rounds and delays come from the manual run's inputs
# (items: empty for all; rounds 10; delay_ms and broker_delay_ms 0.25).
# With GATES_PIN=true the harness runs on the cores ci/services.sh left free, and the delay proxies beside the services.
set -euo pipefail

export BASE_ROOT="$HOME/outbox-base"
items="${LATCHKEY_INPUT_ITEMS:-}"
needs_base=false
if python3 benchmarks/Outbox.Gates/gates.py pending --items "$items" | grep -qx 'base=true'; then needs_base=true; fi
export needs_base
# Every build finishes before the first measurement starts.
flock "$BENCHMARK_LOCK" bash -euo pipefail -c '
  dotnet build benchmarks/Outbox.Comparisons -c Release --artifacts-path artifacts/gates/head -p:RunAnalyzers=false -v minimal
  dotnet build benchmarks/Outbox.Tuning -c Release --artifacts-path artifacts/gates/tuning -p:RunAnalyzers=false -v minimal
  if [ "$needs_base" = true ]; then
    dotnet build "$BASE_ROOT/benchmarks/Outbox.Comparisons" -c Release --artifacts-path artifacts/gates/base -p:RunAnalyzers=false -v minimal
  fi
  dotnet build benchmarks/Outbox.Gates -c Release -v minimal'

if [ "${GATES_PIN:-false}" = true ]; then
  eval "$(bash ci/gates-cpus.sh)"
  export GATES_HARNESS_CPUS GATES_SERVICES_CPUS GATES_PROXY_CPUS="$GATES_SERVICES_CPUS"
  echo "harness on CPUs $GATES_HARNESS_CPUS, services and proxies on CPUs $GATES_SERVICES_CPUS"
fi
bash benchmarks/Outbox.Gates/host.sh check

base=()
if [ "$needs_base" = true ]; then
  base=(--base-comparisons artifacts/gates/base/bin/Outbox.Comparisons/release/Outbox.Comparisons.dll)
fi
flock "$BENCHMARK_LOCK" python3 benchmarks/Outbox.Gates/gates.py run results --items "$items" \
  --rounds "${LATCHKEY_INPUT_ROUNDS:-10}" --delay-ms "${LATCHKEY_INPUT_DELAY_MS:-0.25}" \
  --broker-delay-ms "${LATCHKEY_INPUT_BROKER_DELAY_MS:-0.25}" \
  --head-comparisons artifacts/gates/head/bin/Outbox.Comparisons/release/Outbox.Comparisons.dll \
  --head-tuning artifacts/gates/tuning/bin/Outbox.Tuning/release/Outbox.Tuning.dll \
  "${base[@]}"
