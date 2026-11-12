#!/usr/bin/env bash
# Pull requests only: checks out the base commit at $HOME/outbox-base and measures it into ./baseline.
# Measured here rather than downloaded: another runner's CPU moves timings and allocations on identical code.
# A broken base must not block the pull request that fixes it. Latchkey CI cannot read labels, so the waiver is the
# marker [benchmark-base-broken] on a line of its own in a commit message of the pull request.
set -euo pipefail

base=$(bash ci/base-commit.sh)
git worktree add "$HOME/outbox-base" "$base"
waived=false
if git log --format=%B "$base..HEAD" | grep -qxE '[[:space:]]*\[benchmark-base-broken\][[:space:]]*'; then waived=true; fi
script="$HOME/outbox-base/benchmarks/Outbox.Comparisons/run-ci.sh"
if [ ! -f "$script" ]; then
  echo "notice: the base commit has no comparison script, so nothing will be compared."
  exit 0
fi
if ! bash "$script" "$PWD/baseline" > base.log 2>&1; then
  tail -100 base.log
  rm -rf baseline
  if [ "$waived" != true ]; then
    echo "error: the base commit could not be measured, so the allocation gate cannot run. Put [benchmark-base-broken] on a line of its own in a commit message of the pull request to waive it."
    exit 1
  fi
  echo "warning: the base commit could not be measured (waived by [benchmark-base-broken]), so the allocation gate was not applied."
fi
