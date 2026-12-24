#!/usr/bin/env bash
# E25: the inbox purge before the cursor against the store's purge, on fresh, tied and aged tables and under live claims.
# Usage: run.sh <single|split> [small|half|large|ties|aged|live ...]. Without a scenario all six run, one after the other.
# ROUNDS, ROWS, EXPIRED (per pass) and RATE (claims per second) override the defaults of every scenario given.
# Results are JSON lines on stdout; host facts and plans go to stderr. Needs Docker and an otherwise idle machine.
set -euo pipefail
cd "$(dirname "$0")/../../.."
layout=${1:-}
[[ $layout == single || $layout == split ]] || { echo 'Expected: run.sh <single|split> [scenario ...]' >&2; exit 2; }
shift
(($#)) || set -- small half large ties aged live
project=benchmarks/Experiments/e25-inbox-purge-aged
dotnet build $project -c Release -v q -nologo -p:GeneratePackageOnBuild=false >&2

name=outbox-e25-$$-$RANDOM
trap 'docker rm -fv "$name" >/dev/null 2>&1 || true' EXIT
docker run -d --name "$name" --shm-size=1g -p 127.0.0.1::5432 -e POSTGRES_PASSWORD=probe postgres:17.11-alpine \
    -c shared_preload_libraries=pg_stat_statements -c shared_buffers=1GB -c max_wal_size=8GB -c checkpoint_timeout=30min >/dev/null
for ((i = 0; ; i++)); do
    docker exec "$name" pg_isready -q -h 127.0.0.1 -U postgres && break
    ((i < 200)) || { docker logs "$name" >&2; exit 1; }
    sleep 0.3
done
port=$(docker port "$name" 5432/tcp | head -1); port=${port##*:}
export OUTBOX_COMPARISON_CONNECTION="Host=127.0.0.1;Port=$port;Username=postgres;Password=probe" DOTNET_gcServer=1

{
    echo "host: $(nproc) CPUs, $(uname -srm), load $(cut -d' ' -f1-3 /proc/loadavg)"
    docker exec "$name" psql -U postgres -XAtc 'SELECT version()' -c "SELECT string_agg(name || '=' || current_setting(name), ', ' ORDER BY name)
        FROM pg_settings WHERE name IN ('shared_buffers', 'max_wal_size', 'checkpoint_timeout', 'fsync', 'synchronous_commit',
        'full_page_writes', 'autovacuum', 'autovacuum_naptime', 'random_page_cost', 'effective_cache_size', 'plan_cache_mode')"
} >&2
for scenario in "$@"; do
    started=$SECONDS
    dotnet $project/bin/Release/net10.0/e25-inbox-purge-aged.dll "$scenario" "$layout"
    echo "$scenario $layout: $((SECONDS - started)) s, load $(cut -d' ' -f1-3 /proc/loadavg)" >&2
done
