#!/usr/bin/env bash
# Prints run=true when this run should build and test: every push to main, and a pull request that changes code,
# projects, SQL or the test settings (the `paths:` GitHub Actions filtered on).
set -euo pipefail

run=true
if [ "${LATCHKEY_CI_EVENT_CLASS:-}" = pr_update ]; then
  # The samples have their own workflow (samples.yml); a change only there cannot affect the library tests.
  files=$(bash ci/changed-files.sh | grep -vE '^samples/|^ci/samples-decide\.sh$|^\.latchkey/workflows/samples\.yml$' || true)
  grep -qE '\.(cs|csproj|props|sln|sql)$|(^|/)xunit\.runner\.json$|^nuget\.config$|^ci/|^\.latchkey/workflows/tests\.yml$' <<< "$files" || run=false
fi
echo "run=$run"
