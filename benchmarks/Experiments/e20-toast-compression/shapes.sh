#!/usr/bin/env bash
# Stored size and WAL per row of the payload column with pglz and lz4, for six shapes of JSON at 2 to 16 KB (shapes.py).
# Sizes only, so any host will do. It starts its own PostgreSQL container and removes it at the end. Needs Python 3.
# Usage: shapes.sh
set -euo pipefail
cd "$(git -C "$(dirname "$0")" rev-parse --show-toplevel)"
here=benchmarks/Experiments/e20-toast-compression name=outbox-e20-shapes-$$ rows=$(mktemp)
trap 'docker rm -f "$name" >/dev/null 2>&1 || true; rm -f "$rows"' EXIT
# The words of the guide give the text fields a natural vocabulary.
tr -cs 'A-Za-z' '\n' < docs/guide.md | tr 'A-Z' 'a-z' | awk 'length > 2' | python3 "$here/shapes.py" > "$rows"
docker run -d --name "$name" --tmpfs /var/lib/postgresql/data:size=4g -e POSTGRES_PASSWORD=probe postgres:17.11-alpine >/dev/null
sql() { docker exec -i -e PGPASSWORD=probe "$name" psql -h 127.0.0.1 -U postgres -v ON_ERROR_STOP=1 -q "$@"; }
for _ in $(seq 60); do sql -c 'SELECT 1' >/dev/null 2>&1 && break; sleep 0.5; done
sql -c 'CREATE TABLE source (shape text, size int, length int, content bytea)'
sql -c 'COPY source FROM STDIN' < "$rows"
sql <<'SQL'
CREATE TABLE with_pglz (id uuid PRIMARY KEY DEFAULT gen_random_uuid(), content bytea COMPRESSION pglz);
CREATE TABLE with_lz4 (id uuid PRIMARY KEY DEFAULT gen_random_uuid(), content bytea COMPRESSION lz4);
CREATE TABLE result (shape text, size int, length numeric, pglz numeric, lz4 numeric, pglz_wal numeric, lz4_wal numeric);
DO $$
DECLARE s record; a pg_lsn; b pg_lsn; c pg_lsn;
BEGIN
  FOR s IN SELECT shape, size, avg(length) AS length, count(*) AS n FROM source GROUP BY shape, size LOOP
    TRUNCATE with_pglz, with_lz4;
    a := pg_current_wal_insert_lsn();
    -- The concatenation makes a new value, so the target column's method applies instead of the source's.
    INSERT INTO with_pglz (content) SELECT content || ''::bytea FROM source WHERE (shape, size) = (s.shape, s.size);
    b := pg_current_wal_insert_lsn();
    INSERT INTO with_lz4 (content) SELECT content || ''::bytea FROM source WHERE (shape, size) = (s.shape, s.size);
    c := pg_current_wal_insert_lsn();
    INSERT INTO result SELECT s.shape, s.size, s.length, (SELECT avg(pg_column_size(content)) FROM with_pglz),
      (SELECT avg(pg_column_size(content)) FROM with_lz4), (b - a) / s.n, (c - b) / s.n;
  END LOOP;
END $$;
SELECT shape, round(length) AS json_bytes, round(pglz) AS pglz_bytes, round(lz4) AS lz4_bytes, round(100 * (lz4 / pglz - 1)) AS lz4_more_percent,
  round(pglz_wal) AS pglz_wal, round(lz4_wal) AS lz4_wal, round(100 * (lz4_wal / pglz_wal - 1)) AS lz4_wal_more_percent
FROM result ORDER BY shape, size;
SQL
