#!/usr/bin/env bash
# Prints run=true when this run should build and test: every push to main, and a pull request that changes code,
# projects, SQL or the test settings (the `paths:` GitHub Actions filtered on).
# Prints benchmarks=true when this run should execute every benchmark once (benchmarks-dry): every push to main, and a
# pull request that changes the benchmark project, Directory.Packages.props, benchmarks/ or this workflow.
set -euo pipefail

run=true
benchmarks=true
if [ "${LATCHKEY_CI_EVENT_CLASS:-}" = pr_update ]; then
  # The samples have their own workflow (samples.yml); a change only there cannot affect the library tests.
  # Two steps: a failed listing must fail this check, not read as "nothing changed". grep's 1 means every file was a
  # sample file; any other failure stops the check.
  files=$(bash ci/changed-files.sh)
  grep -qE '^Princz\.Outbox\.Benchmark/|^Directory\.Packages\.props$|^benchmarks/|^\.latchkey/workflows/tests\.yml$' <<< "$files" ||
    benchmarks=false
  files=$(grep -vE '^samples/|^ci/samples-decide\.sh$|^\.latchkey/workflows/samples\.yml$' <<< "$files" || [ $? -eq 1 ])
  grep -qE '\.(cs|csproj|props|sln|sql)$|(^|/)xunit\.runner\.json$|^nuget\.config$|^ci/|^\.latchkey/workflows/tests\.yml$' <<< "$files" || run=false
fi
echo "run=$run"
echo "benchmarks=$benchmarks"
