#!/usr/bin/env bash
# Prints run=true when this run should build the samples and run samples/smoke.sh: a pull request or a push that changes
# the samples, a library project, the central package versions or this check; and every manual run.
set -euo pipefail

run=true
case "${LATCHKEY_CI_EVENT_CLASS:-}" in
  pr_update | branch_push)
    files=$(bash ci/changed-files.sh)
    library='^Princz\.Outbox(\.(Abstractions|Persistence\.[^/]+|Transport\.[^/]+|Serialization\.[^/]+|Compression\.[^/]+))?/'
    grep -qE "^samples/|$library|^Directory\.Packages\.props$|^nuget\.config$|^\.latchkey/workflows/samples\.yml$|^ci/(samples-decide|changed-files)\.sh$" <<< "$files" || run=false ;;
esac
echo "run=$run"
