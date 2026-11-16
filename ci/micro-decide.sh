#!/usr/bin/env bash
# Prints run= for the Micro-optimization benchmarks workflow.
# By hand: always. On a pull request: the marker [benchmark-micro] in a commit message of the pull request (Latchkey CI
# cannot read labels), or a change to the benchmarks, their report script, these scripts or the workflow.
set -euo pipefail

run=false
if [ "${LATCHKEY_CI_EVENT_CLASS:-}" = workflow_dispatch ]; then
  run=true
else
  base=$(bash ci/base-commit.sh)
  messages=$(git log --format=%B "$(git merge-base "$base" HEAD)..HEAD")
  if grep -qF '[benchmark-micro]' <<< "$messages"; then run=true; fi
  files=$(bash ci/changed-files.sh)
  if grep -qE '^(Princz\.Outbox\.Benchmark/Benchmarks/Micro/|benchmarks/Outbox\.Micro/|ci/micro-|\.latchkey/workflows/micro\.yml$)' <<< "$files"; then run=true; fi
fi
echo "run=$run"
