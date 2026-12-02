#!/usr/bin/env bash
# Prints run= for the hardware-counter workflow (counters.yml).
# By hand: always. On a pull request: the marker [benchmark-counters] in a commit message of the pull request, or a
# change to the counter runner, its report script, these scripts or the workflow.
set -euo pipefail

run=false
if [ "${LATCHKEY_CI_EVENT_CLASS:-}" = workflow_dispatch ]; then
  run=true
else
  base=$(bash ci/base-commit.sh)
  messages=$(git log --format=%B "$(git merge-base "$base" HEAD)..HEAD")
  if grep -qF '[benchmark-counters]' <<< "$messages"; then run=true; fi
  files=$(bash ci/changed-files.sh)
  if grep -qE '^(Princz\.Outbox\.Benchmark/Benchmarks/Micro/CounterRunner\.cs|benchmarks/Outbox\.Micro/counters\.py|ci/counters-|\.latchkey/workflows/counters\.yml$)' <<< "$files"; then run=true; fi
fi
echo "run=$run"
