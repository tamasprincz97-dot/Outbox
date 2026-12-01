#!/usr/bin/env bash
# Builds the comparison and measures every lane into $1: saving, reading, completing, per-message work,
# publishing, reading through to the consumer, and the inbox.
# Expects the disposable PostgreSQL and RabbitMQ containers described in README.md.
set -euo pipefail

results=$(realpath -m "${1:?usage: run-ci.sh <results-directory>}")
repository=$(realpath "$(dirname "$0")/../..")
artifacts="${COMPARISON_ARTIFACTS:-$repository/artifacts/comparisons}"
samples="${COMPARISON_SAMPLES:-3}"

dotnet build "$repository/benchmarks/Outbox.Comparisons" -c Release --artifacts-path "$artifacts" -p:RunAnalyzers=false -v minimal
comparison="$artifacts/bin/Outbox.Comparisons/release/Outbox.Comparisons.dll"

mkdir -p "$results"
{
  git -C "$repository" rev-parse HEAD
  git -C "$repository" status --short
  dotnet --info
  lscpu || true # Git Bash on Windows has none
  docker ps --format '{{.Names}} {{.Image}}'
} > "$results/environment.txt" 2>&1

# A failed lane is recorded and the next lane still runs: one slow broker acknowledgement must not cost the others.
rm -f "$results/failed-lanes.txt"
lane() {
  local name=$1
  shift
  if ! dotnet "$comparison" "$@"; then
    echo "$name" >> "$results/failed-lanes.txt"
    echo "lane $name failed, continuing" >&2
  fi
}

lane producer --samples "$samples" --iterations 20 --output "$results/producer"
lane storage --storage --samples "$samples" --iterations 10 --output "$results"
lane process --process --samples "$samples" --iterations 40 --output "$results/process"
lane publishers --publishers --samples "$samples" --iterations 10 --output "$results/publishers"
lane endtoend --broker --samples "$samples" --iterations 10 --output "$results/endtoend"
lane inbox --inbox --samples "$samples" --iterations 20 --output "$results"
[ ! -s "$results/failed-lanes.txt" ]
