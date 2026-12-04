#!/usr/bin/env bash
# Runs the end-to-end arms in interleaved rounds and prints one line per run, followed by PostgreSQL's WAL counters and
# its most expensive statements for that run. Start it on an idle machine: a test run or another benchmark beside it
# moves every number.
#
#   bash benchmarks/Outbox.EndToEnd/sweep.sh [rounds, default 2]
#
# The output is also written to benchmarks/Outbox.EndToEnd/bin/sweep-<time>.txt.
set -euo pipefail
cd "$(dirname "$0")/../.."
rounds=${1:-2}
if [[ ! $rounds =~ ^[1-9][0-9]*$ ]]; then
    echo "Round count must be a positive integer." >&2
    exit 1
fi

if tasklist 2>/dev/null | grep -i "testhost.exe" >/dev/null; then
    echo "A test host is running. Wait until it ends, then start the sweep again." >&2
    exit 1
fi

docker compose -f benchmarks/compose.yml up -d --wait pg rabbit kafka || exit 1
dotnet build -c Release benchmarks/Outbox.EndToEnd --nologo -v q || exit 1

dll=benchmarks/Outbox.EndToEnd/bin/Release/net10.0/Outbox.EndToEnd.dll
log=benchmarks/Outbox.EndToEnd/bin/sweep-$(date +%Y%m%d-%H%M%S).txt
q() { docker exec outbox-comparisons-pg psql -U postgres -AtF ' | ' -c "$1"; }
# The harness creates and drops its own database, so only cluster-wide views survive a run.
q "create extension if not exists pg_stat_statements" >/dev/null

run() {
    local label=$1; shift
    q "select pg_stat_statements_reset(); select pg_stat_reset_shared('wal');" >/dev/null
    dotnet "$dll" "$@" 2>&1 | python -c '
import json, re, sys
label, text = sys.argv[1], sys.stdin.read()
found = re.search(r"\{\s*\"resourceName\".*\}", text, re.S)
if not found:
    print(label, "FAILED", text[-400:].replace("\n", " | "))
    sys.exit(1)
r = json.loads(found.group(0))
latency = r["insertToBusinessCommitMs"]
producer, business = r["producerMessagesPerSecond"], r["businessCommittedMessagesPerSecond"]
p50, p95, duplicates = latency["p50"], latency["p95"], r["duplicateDeliveriesObservedThroughLastAck"]
print(f"{label:22s} producer {producer:7.0f}  business {business:7.0f} msg/s  p50 {p50:6.0f} ms  p95 {p95:6.0f} ms"
      f"  duplicates {duplicates}")
' "$label"
    q "select '    wal: records '||wal_records||', full pages '||wal_fpi||', MB '||round(wal_bytes/1048576.0)||', writes '||wal_write||', syncs '||wal_sync from pg_stat_wal"
    q "select '    '||calls||' calls, '||round(total_exec_time)||' ms, mean '||round(mean_exec_time::numeric,3)||' ms, wal MB '||round(wal_bytes/1048576.0)||': '||left(regexp_replace(query,'\s+',' ','g'),90) from pg_stat_statements order by total_exec_time desc limit 6"
}

fast="--warmup 500 --messages 20000 --producers 4"
{
    echo "rounds $rounds, $(date -Is), commit $(git rev-parse --short HEAD)"
    for round in $(seq "$rounds"); do
        echo "round $round"
        run "rabbit 8K serial"             --broker rabbitmq --warmup 500 --messages 5000
        run "rabbit 8K 16x1 cb4"           --broker rabbitmq $fast --consumers 16 --concurrent-batches 4
        run "rabbit 8K 8x16 cb1"           --broker rabbitmq $fast --consumers 8 --inbox-batch 16
        run "rabbit 8K 8x16 cb4"           --broker rabbitmq $fast --consumers 8 --inbox-batch 16 --concurrent-batches 4
        run "rabbit 1K 8x16 cb4"           --broker rabbitmq $fast --consumers 8 --inbox-batch 16 --concurrent-batches 4 --bytes 1024
        run "kafka 4K serial"              --broker kafka --warmup 500 --messages 5000
        run "kafka 4K 8x16 cb4"            --broker kafka $fast --consumers 8 --inbox-batch 16 --concurrent-batches 4
    done
} 2>&1 | tee "$log"
echo "written to $log"
