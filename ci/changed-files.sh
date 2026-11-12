#!/usr/bin/env bash
# Prints the files this run changes, one per line: a pull request against the merge base with the branch it targets,
# a push against its first parent. Prints nothing on other events. Latchkey CI does not skip a job for `paths:`,
# so a workflow's decide job matches these against its own patterns.
set -euo pipefail

case "${LATCHKEY_CI_EVENT_CLASS:-}" in
  pr_update)
    if [ "$(git rev-parse --is-shallow-repository)" = true ]; then git fetch --quiet --no-tags --unshallow origin; fi
    git fetch --quiet --no-tags origin "+$LATCHKEY_CI_BASE_REF:refs/remotes/origin/ci-base"
    git diff --name-only "$(git merge-base refs/remotes/origin/ci-base HEAD)" HEAD ;;
  branch_push)
    git fetch --quiet --no-tags --deepen=1 origin "$LATCHKEY_CI_REF" 2> /dev/null || true
    if git rev-parse -q --verify HEAD^1 > /dev/null; then git diff --name-only HEAD^1 HEAD; else git ls-files; fi ;;
esac
