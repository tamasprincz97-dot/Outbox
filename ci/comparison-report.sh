#!/usr/bin/env bash
# Compares ./results with ./baseline and prints the report (Latchkey CI has no step summary; it is also in the artifact).
# A failure has to reproduce, because one cell jumps on identical code. Both commits are measured again and each side
# keeps its lower reading, so the second chance favours neither. See compare_results.py.
# A known, intended allocation increase must not block its pull request. Latchkey CI cannot read labels, so the
# acceptance is the marker [benchmark-allocation-accepted] in a commit message of the pull request: allocation
# regressions are then reported as warnings and this step passes (as ci/comparison-base.sh does with
# [benchmark-base-broken]).
set -euo pipefail

reset() { bash benchmarks/Outbox.Comparisons/reset-ci.sh outbox-postgres outbox-rabbitmq; }
accepted=()
# The marker is searched in the commits after the base commit. Latchkey CI looks only on a pull request update.
# GitHub Actions runs .github/workflows/benchmark-allocations.yml by hand on a branch, and the base is the commit
# that workflow checked out at $HOME/outbox-base and measured.
base=
if [ "${LATCHKEY_CI_EVENT_CLASS:-}" = pr_update ]; then
  base=$(bash ci/base-commit.sh)
elif [ "${GITHUB_ACTIONS:-}" = true ]; then
  base=$(git -C "$HOME/outbox-base" rev-parse HEAD)
fi
# grep reads to the end (no -q): an early exit makes git log die of SIGPIPE, which pipefail turns into "no marker".
if [ -n "$base" ] &&
   git log --format=%B "$base..HEAD" | grep -F '[benchmark-allocation-accepted]' >/dev/null; then
  accepted=(--allocation-accepted)
  echo "notice: [benchmark-allocation-accepted] is in a commit message, so allocation regressions are warnings."
fi
status=0
python3 benchmarks/Outbox.Comparisons/compare_results.py results results/report.md --baseline baseline ${accepted[@]+"${accepted[@]}"} || status=$?
if [ "$status" = 1 ]; then
  status=0
  reset
  bash "$HOME/outbox-base/benchmarks/Outbox.Comparisons/run-ci.sh" "$PWD/baseline-recheck" > base-recheck.log 2>&1 || { tail -100 base-recheck.log; exit 1; }
  reset
  bash benchmarks/Outbox.Comparisons/run-ci.sh recheck > recheck.log 2>&1 || { tail -100 recheck.log; exit 1; }
  python3 benchmarks/Outbox.Comparisons/compare_results.py results results/report.md --baseline baseline --recheck recheck --baseline-recheck baseline-recheck || status=$?
fi
if [ -f results/report.md ]; then cat results/report.md; fi
exit "$status"
