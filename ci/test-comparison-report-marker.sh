#!/usr/bin/env bash
# Checks that ci/comparison-report.sh honours [benchmark-allocation-accepted] only in commits after the base commit,
# under Latchkey CI (LATCHKEY_CI_EVENT_CLASS=pr_update) and under GitHub Actions (GITHUB_ACTIONS=true), and never
# elsewhere. It runs in temporary git repositories with python3 replaced by a stub, so nothing is built or measured.
set -euo pipefail

src=$(cd "$(dirname "$0")/.." && pwd)
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
g() { git -c user.name=test -c user.email=test@example.invalid -c init.defaultBranch=main "$@"; }

# The stub records the arguments compare_results.py would get and passes.
mkdir -p "$tmp/bin"
printf '#!/usr/bin/env bash\necho "$*" > "$ARGS_FILE"\n' > "$tmp/bin/python3"
chmod +x "$tmp/bin/python3"

# origin: main holds the scripts and a marker that is older than the base, so it must never count.
g init -q "$tmp/origin"
mkdir -p "$tmp/origin/ci"
cp "$src/ci/comparison-report.sh" "$src/ci/base-commit.sh" "$tmp/origin/ci/"
g -C "$tmp/origin" add ci
g -C "$tmp/origin" commit -q -m 'before the base [benchmark-allocation-accepted]'
g clone -q "$tmp/origin" "$tmp/work"
g -C "$tmp/work" checkout -q -b feature
g -C "$tmp/work" worktree add -q --detach "$tmp/home/outbox-base" main

failures=0
# check <expected: yes|no> <label> [VAR=value...]: runs the report in the work clone with only the given CI variables.
check() {
  local expected=$1 label=$2 got=no
  shift 2
  (cd "$tmp/work" && env -u LATCHKEY_CI_EVENT_CLASS -u GITHUB_ACTIONS HOME="$tmp/home" PATH="$tmp/bin:$PATH" \
    ARGS_FILE="$tmp/args" LATCHKEY_CI_BASE_REF=refs/heads/main "$@" bash ci/comparison-report.sh > /dev/null)
  if grep -qF -- --allocation-accepted "$tmp/args"; then got=yes; fi
  if [ "$got" = "$expected" ]; then echo "ok: $label"; else echo "FAIL: $label (accepted: $got)"; failures=$((failures + 1)); fi
}

g -C "$tmp/work" commit -q --allow-empty -m 'a change without the marker'
check no 'GitHub Actions, marker only before the base' GITHUB_ACTIONS=true
check no 'Latchkey pr_update, marker only before the base' LATCHKEY_CI_EVENT_CLASS=pr_update
g -C "$tmp/work" commit -q --allow-empty -m 'an intended increase [benchmark-allocation-accepted]'
check yes 'GitHub Actions, marker after the base' GITHUB_ACTIONS=true
check yes 'Latchkey pr_update, marker after the base' LATCHKEY_CI_EVENT_CLASS=pr_update
check no 'Latchkey branch_push ignores the marker' LATCHKEY_CI_EVENT_CLASS=branch_push
check no 'no CI ignores the marker'

[ "$failures" = 0 ] || { echo "$failures check(s) failed." >&2; exit 1; }
echo "All marker checks passed."
