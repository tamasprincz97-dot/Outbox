#!/usr/bin/env bash
# Prints gates=, bdn=, experiments=, runner= and e12= for the Decision gates workflow.
# By hand: gates, experiments and e12 from the inputs. On a pull request: the markers [benchmark-gates],
# [benchmark-experiments] and [benchmark-e12] (E12's partitioning preset, about 2.5 hours on a large runner) in a
# commit message of the pull request (Latchkey CI cannot read labels), or, for the gates job, a change to the gates
# themselves. A marker counts only on a line of its own, so a message that mentions one starts nothing. Either way the gates job is skipped while gates.py holds no step and no check.
set -euo pipefail

gates=false; experiments=false; e12=false
if [ "${LATCHKEY_CI_EVENT_CLASS:-}" = workflow_dispatch ]; then
  gates="${LATCHKEY_INPUT_GATES:-true}"; experiments="${LATCHKEY_INPUT_EXPERIMENTS:-false}"
  e12="${LATCHKEY_INPUT_E12:-false}"
else
  base=$(bash ci/base-commit.sh)
  messages=$(git log --format=%B "$(git merge-base "$base" HEAD)..HEAD")
  if grep -qxE '[[:space:]]*\[benchmark-gates\][[:space:]]*' <<< "$messages"; then gates=true; fi
  if grep -qxE '[[:space:]]*\[benchmark-experiments\][[:space:]]*' <<< "$messages"; then experiments=true; fi
  if grep -qxE '[[:space:]]*\[benchmark-e12\][[:space:]]*' <<< "$messages"; then e12=true; fi
  if [ "$gates" = false ] && bash ci/changed-files.sh | grep -qE '^(benchmarks/Outbox\.Gates/|\.latchkey/workflows/gates\.yml$)'; then
    gates=true
  fi
fi
# A manual run picks its items (empty: all) and its runner; an unknown item fails here, before a runner is paid for.
pending=$(python3 benchmarks/Outbox.Gates/gates.py pending --items "${LATCHKEY_INPUT_ITEMS:-}")
bdn=false
if grep -qx 'bdn=true' <<< "$pending"; then bdn=true; fi
if [ "$gates" = true ] && ! grep -qxE '(lanes|bdn)=true' <<< "$pending"; then
  gates=false
  echo "Nothing waits for a decision in gates.py, so the gates job is skipped." >&2
fi
# A manual run must be able to answer its items: T1 and B1 each against their own base commit (so not both in one run),
# C2 at a delay of 0.5 ms or more, D1 on 20 rounds. A wrong input would give a believable verdict on another question.
if [ "$gates" = true ] && [ "${LATCHKEY_CI_EVENT_CLASS:-}" = workflow_dispatch ]; then
  resolved=""
  if grep -qx 'base=true' <<< "$pending"; then resolved=$(bash ci/base-commit.sh); fi
  python3 benchmarks/Outbox.Gates/gates.py inputs --items "${LATCHKEY_INPUT_ITEMS:-}" --base "$resolved" \
    --delay-ms "${LATCHKEY_INPUT_DELAY_MS:-0.25}" --rounds "${LATCHKEY_INPUT_ROUNDS:-10}"
fi
runner="${LATCHKEY_INPUT_RUNNER:-small}"
case "$runner" in
  small | large | xlarge) ;;
  *) echo "runner must be small, large or xlarge, not $runner" >&2; exit 1 ;;
esac
if [ "${LATCHKEY_INPUT_HOST_CLASS:-shared}" = dedicated ] && [ "$runner" != xlarge ]; then
  echo "host_class dedicated needs the xlarge runner; the report will use shared." >&2
fi
printf 'gates=%s\nbdn=%s\nexperiments=%s\nrunner=%s\ne12=%s\n' "$gates" "$bdn" "$experiments" "$runner" "$e12"
