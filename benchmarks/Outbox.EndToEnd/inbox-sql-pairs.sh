#!/usr/bin/env bash
# Experiment 23: disposable services only. Never reuse an output directory.
set -euo pipefail
: "${OUTBOX_COMPARISON_CONNECTION:?Select a disposable PostgreSQL server}"
: "${OUTBOX_COMPARISON_AMQP:?Select a disposable RabbitMQ server}"
output=${1:?Usage: inbox-sql-pairs.sh NEW_OUTPUT_DIR [seconds-per-run]}
seconds=${2:-60}
[[ $seconds =~ ^[1-9][0-9]*$ ]] || exit 2
dll="$(dirname "$0")/bin/Release/net10.0/Outbox.EndToEnd.dll"
[[ -f $dll ]] || { echo 'Build Outbox.EndToEnd in Release first' >&2; exit 1; }
mkdir "$output"
export DOTNET_gcServer=1
for pair in 1 2 3 4; do
    modes=(per-message per-group)
    if (( pair == 2 || pair == 3 )); then modes=(per-group per-message); fi
    for mode in "${modes[@]}"; do
        stem="$output/r$pair-$mode"
        echo "$(date -u +%T) $stem"
        dotnet "$dll" --broker rabbitmq --inbox npgsql --inbox-business-mode "$mode" \
            --producer-business-mode per-operation --producers 8 --producer-batch 5 --producer-queue 256 \
            --offered-rate 3000 --messages "$((seconds * 3000))" --warmup 500 --codec json --bytes 8192 \
            --consumers 8 --inbox-batch 4 --prefetch 256 --concurrent-batches 4 --publish-parallelism 16 \
            --p99-budget-ms 100 --durable-p99-budget-ms 100 --probe-inbox-replay 1 \
            --output "$stem.json" >"$stem.log" 2>&1 || { tail -20 "$stem.log" >&2; exit 1; }
    done
done
