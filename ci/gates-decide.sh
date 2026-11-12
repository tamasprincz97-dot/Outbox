#!/usr/bin/env bash
# Prints gates=, bdn= and experiments= for the Decision gates workflow.
# By hand: gates and experiments from the inputs. On a pull request: the markers [benchmark-gates] and
# [benchmark-experiments] in a commit message of the pull request (Latchkey CI cannot read labels), or a change to
# the gates themselves. A marker counts only on a line of its own, so a message that mentions one starts nothing. Either way the gates job is skipped while gates.py holds no step and no check.
set -euo pipefail

gates=false; experiments=false
if [ "${LATCHKEY_CI_EVENT_CLASS:-}" = workflow_dispatch ]; then
  gates="${LATCHKEY_INPUT_GATES:-true}"; experiments="${LATCHKEY_INPUT_EXPERIMENTS:-false}"
else
  base=$(bash ci/base-commit.sh)
  messages=$(git log --format=%B "$(git merge-base "$base" HEAD)..HEAD")
  if grep -qxE '[[:space:]]*\[benchmark-gates\][[:space:]]*' <<< "$messages"; then gates=true; fi
  if grep -qxE '[[:space:]]*\[benchmark-experiments\][[:space:]]*' <<< "$messages"; then experiments=true; fi
  if [ "$gates" = false ] && bash ci/changed-files.sh | grep -qE '^(benchmarks/Outbox\.Gates/|\.latchkey/workflows/gates\.yml$)'; then
    gates=true
  fi
fi
pending=$(python3 benchmarks/Outbox.Gates/gates.py pending)
bdn=false
if grep -qx 'bdn=true' <<< "$pending"; then bdn=true; fi
if [ "$gates" = true ] && ! grep -q '=true' <<< "$pending"; then
  gates=false
  echo "Nothing waits for a decision in gates.py, so the gates job is skipped." >&2
fi
printf 'gates=%s\nbdn=%s\nexperiments=%s\n' "$gates" "$bdn" "$experiments"
