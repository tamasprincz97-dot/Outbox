#!/usr/bin/env bash
# Prints run=true when this run should measure the comparison: on a schedule or by hand always, on a pull request or a
# push to main when it changes the library or the harness (the `paths:` GitHub Actions filtered on).
set -euo pipefail

run=true
case "${LATCHKEY_CI_EVENT_CLASS:-}" in
  pr_update|branch_push)
    files=$(bash ci/changed-files.sh | grep -vE '^benchmarks/Outbox\.Comparisons/results/' || true)
    pattern='^(Princz\.Outbox|Princz\.Outbox\.Persistence\.(Npgsql|EFCore)|Princz\.Outbox\.Transport\.(RabbitMq|MassTransit|Kafka|Nats)|Princz\.Outbox\.Serialization\.MemoryPack|benchmarks/Outbox\.Comparisons|ci)/'
    pattern+='|^Directory\.Packages\.props$|^\.latchkey/workflows/benchmarks\.yml$'
    grep -qE "$pattern" <<< "$files" || run=false ;;
esac
echo "run=$run"
