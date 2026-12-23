#!/usr/bin/env bash
# What the server's compression of the payload column costs: insert, read, WAL and stored size of one 4,000-row statement
# with pglz (the default), lz4 and no compression (STORAGE EXTERNAL), for random text and JSON at four sizes.
# It starts its own PostgreSQL container with the data in memory and removes it at the end. It takes about 20 seconds.
# Usage: run.sh
set -euo pipefail
cd "$(git -C "$(dirname "$0")" rev-parse --show-toplevel)"
name=outbox-e20-$$
trap 'docker rm -f "$name" >/dev/null 2>&1 || true' EXIT
docker run -d --name "$name" --tmpfs /var/lib/postgresql/data:size=4g -e POSTGRES_PASSWORD=probe postgres:17.11-alpine \
    -c shared_buffers=1GB -c max_wal_size=2GB -c checkpoint_timeout=30min >/dev/null
sql() { docker exec -i -e PGPASSWORD=probe "$name" psql -h 127.0.0.1 -U postgres -v ON_ERROR_STOP=1 -q "$@"; }
for _ in $(seq 60); do sql -c 'SELECT 1' >/dev/null 2>&1 && break; sleep 0.5; done
sed '1s/^\xEF\xBB\xBF//' Princz.Outbox.Persistence.Npgsql/outbox.sql | sql >/dev/null
sql < benchmarks/Experiments/e20-toast-compression/measure.sql
