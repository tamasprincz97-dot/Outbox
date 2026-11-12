#!/usr/bin/env bash
# Prints the commit a Latchkey CI run compares against, fetching it (and enough history) into the job's shallow clone.
#   pull request: the tip of the branch it targets (what GitHub called pull_request.base.sha)
#   otherwise:    the merge base of HEAD and the default branch (main)
#   a manual run with the input base: that commit (a full id, a tag or a branch of origin)
set -euo pipefail

ref="${LATCHKEY_CI_BASE_REF:-refs/heads/main}"
if [ "$(git rev-parse --is-shallow-repository)" = true ]; then
  git fetch --quiet --no-tags --unshallow origin
fi
if [ -n "${LATCHKEY_INPUT_BASE:-}" ]; then
  git fetch --quiet --no-tags origin "$LATCHKEY_INPUT_BASE" 2>/dev/null || true
  git rev-parse --verify --quiet "$LATCHKEY_INPUT_BASE^{commit}" \
    || git rev-parse --verify "origin/$LATCHKEY_INPUT_BASE^{commit}"
  exit 0
fi
git fetch --quiet --no-tags origin "+$ref:refs/remotes/origin/ci-base"
if [ "${LATCHKEY_CI_EVENT_CLASS:-}" = pr_update ]; then
  git rev-parse refs/remotes/origin/ci-base
else
  git merge-base refs/remotes/origin/ci-base HEAD
fi
