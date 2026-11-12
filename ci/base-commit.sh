#!/usr/bin/env bash
# Prints the commit a Latchkey CI run compares against, fetching it (and enough history) into the job's shallow clone.
#   pull request: the tip of the branch it targets (what GitHub called pull_request.base.sha)
#   otherwise:    the merge base of HEAD and the default branch (main)
set -euo pipefail

ref="${LATCHKEY_CI_BASE_REF:-refs/heads/main}"
if [ "$(git rev-parse --is-shallow-repository)" = true ]; then
  git fetch --quiet --no-tags --unshallow origin
fi
git fetch --quiet --no-tags origin "+$ref:refs/remotes/origin/ci-base"
if [ "${LATCHKEY_CI_EVENT_CLASS:-}" = pr_update ]; then
  git rev-parse refs/remotes/origin/ci-base
else
  git merge-base refs/remotes/origin/ci-base HEAD
fi
