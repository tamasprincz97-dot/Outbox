#!/usr/bin/env bash
# Compares ./results with ./baseline and prints the report (Latchkey CI has no step summary; it is also in the artifact).
# A failure has to reproduce, because one cell jumps on identical code. Both commits are measured again and each side
# keeps its lower reading, so the second chance favours neither. See compare_results.py.
set -euo pipefail

reset() { bash benchmarks/Outbox.Comparisons/reset-ci.sh outbox-postgres outbox-rabbitmq; }
status=0
python3 benchmarks/Outbox.Comparisons/compare_results.py results results/report.md --baseline baseline || status=$?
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
