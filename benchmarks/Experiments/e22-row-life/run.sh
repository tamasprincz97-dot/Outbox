#!/usr/bin/env bash
# What a row costs after the publish. Both parts read exact counters, so any host will do.
#   run.sh wal      WAL bytes per message for insert, completion, purge and vacuum: mark and purge later against delete.
#                   First the disk bytes of one stored row, table, TOAST and indexes, for each payload.
#   run.sh inbox    Time and buffers of one inbox purge batch while deleted entries collect in the index.
#                   First the disk bytes of one marker, table and indexes.
# Without an argument both run at the same time, in about 60 s. Each starts its own PostgreSQL container in memory.
set -euo pipefail
cd "$(git -C "$(dirname "$0")" rev-parse --show-toplevel)"
if [ $# = 0 ]; then
    out=$(mktemp); self=benchmarks/Experiments/e22-row-life/run.sh
    bash $self inbox >"$out" 2>&1 &
    bash $self wal; wait; cat "$out"; rm "$out"; exit
fi
name=outbox-e22-$1-$$
trap 'docker rm -f "$name" >/dev/null 2>&1 || true' EXIT
docker run -d --name "$name" --tmpfs /var/lib/postgresql/data:size=6g -e POSTGRES_PASSWORD=probe postgres:17.11-alpine \
    -c shared_buffers=1GB -c max_wal_size=8GB -c checkpoint_timeout=1h -c autovacuum=off -c synchronous_commit=off >/dev/null
until docker exec "$name" pg_isready -h 127.0.0.1 -U postgres >/dev/null 2>&1; do sleep 0.3; done
sql() { docker exec -i "$name" psql -U postgres -X -v ON_ERROR_STOP=1 -q "$@"; }
sed '1s/^\xEF\xBB\xBF//' Princz.Outbox.Persistence.Npgsql/outbox.sql | sql >/dev/null
if [ "$1" = inbox ]; then
    sql <<'SQL'
CREATE TABLE start AS SELECT now() - interval '31 days' AS at;
INSERT INTO outbox.inbox_messages (message_id, consumer_id, processed_on_utc)
SELECT gen_random_uuid(), 7, at + n * interval '1 ms' FROM start, generate_series(1, 3000000) n;
VACUUM ANALYZE outbox.inbox_messages;
SELECT round(pg_total_relation_size('outbox.inbox_messages') / 3000000.0) AS disk_bytes_per_marker;
CREATE TABLE batch (variant text, k int, ms numeric, buffers bigint);
-- 'library' is InboxPurgeSql with its batch size of 1,000. 'resume' starts at the last deleted time: row k was processed
-- k ms after the start, so batch k begins at (k - 1) * 1,000 ms.
CREATE PROCEDURE purge(variant text, first int, last int) LANGUAGE plpgsql AS $$
DECLARE t timestamptz; plan json; filter text := '';
BEGIN
    FOR k IN first..last LOOP
        IF variant = 'resume' THEN
            filter := format('AND processed_on_utc >= %L ORDER BY processed_on_utc ', (SELECT at + (k - 1) * interval '1 s' FROM start));
        END IF;
        t := clock_timestamp();
        EXECUTE 'EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) WITH picked AS MATERIALIZED (SELECT ctid FROM outbox.inbox_messages '
            'WHERE processed_on_utc < now() - interval ''30 days'' ' || filter || 'LIMIT 1000 FOR UPDATE SKIP LOCKED) '
            'DELETE FROM outbox.inbox_messages i USING picked WHERE i.ctid = picked.ctid' INTO plan;
        INSERT INTO batch VALUES (variant, k, extract(epoch FROM clock_timestamp() - t) * 1000,
            (plan->0->'Plan'->>'Shared Hit Blocks')::bigint + (plan->0->'Plan'->>'Shared Read Blocks')::bigint);
        COMMIT;
    END LOOP;
END $$;
SET enable_seqscan = off;
CALL purge('library', 1, 1500);
CALL purge('resume', 1501, 2000);
VACUUM outbox.inbox_messages;
CALL purge('library after a vacuum', 2001, 2100);
SELECT variant AS inbox_purge, min(k) AS from_batch, round(avg(ms), 2) AS ms_per_batch, round(avg(buffers)) AS buffers
FROM batch GROUP BY variant, (k - 1) / 500 ORDER BY min(k);
SQL
    exit
fi
{ echo 'CREATE TABLE lines (t text); COPY lines FROM stdin;'; tr -d '\r\n\\' <benchmarks/Outbox.EndToEnd/order-lines.txt; echo; echo '\.'; } | sql
sql <<'SQL'
CREATE TABLE src AS
SELECT n, (lpad(to_hex(1766400000000 + n / 3), 12, '0') || '7' || substr(md5(n::text), 1, 3) || '8' || substr(md5(n::text), 4, 15))::uuid AS id,
    decode((SELECT string_agg(md5(n::text || i), '') FROM generate_series(1, 512) i), 'hex') AS random,
    convert_to(left('{"order":' || n || ',' || (SELECT t FROM lines), 8000), 'UTF8') AS order_lines
FROM generate_series(1, 20000) n;
CREATE UNIQUE INDEX ON src (n);
CREATE TABLE stored (payload text, bytes numeric);
INSERT INTO outbox.outbox_messages (id, type_id, content_format, content_encoding, content) SELECT id, 1, 0, 0, random FROM src;
INSERT INTO stored SELECT 'random', pg_total_relation_size('outbox.outbox_messages') / 20000.0;
TRUNCATE outbox.outbox_messages;
INSERT INTO outbox.outbox_messages (id, type_id, content_format, content_encoding, content) SELECT id, 1, 0, 0, order_lines FROM src;
INSERT INTO stored SELECT 'order_lines', pg_total_relation_size('outbox.outbox_messages') / 20000.0;
SELECT payload, round(bytes) AS disk_bytes_per_row FROM stored;
CREATE TABLE result (payload text, completion text, step int, wal numeric);
CREATE PROCEDURE life(payload text, completion text) LANGUAGE plpgsql AS $$
DECLARE lsn pg_lsn;
BEGIN
    TRUNCATE outbox.outbox_messages; COMMIT; lsn := pg_current_wal_insert_lsn();
    FOR k IN 0..3999 LOOP
        EXECUTE format('INSERT INTO outbox.outbox_messages (id, type_id, content_format, content_encoding, content) '
            'SELECT id, 1, 0, 0, %I FROM src WHERE n > $1 AND n <= $1 + 5', payload) USING k * 5;
        COMMIT;
    END LOOP;
    INSERT INTO result VALUES (payload, completion, 1, pg_current_wal_insert_lsn() - lsn); COMMIT;
    lsn := pg_current_wal_insert_lsn();
    FOR k IN 0..199 LOOP
        IF completion = 'delete' THEN
            DELETE FROM outbox.outbox_messages o USING src WHERE src.n > k * 100 AND src.n <= k * 100 + 100 AND o.id = src.id;
        ELSE
            UPDATE outbox.outbox_messages o SET processed_on_utc = clock_timestamp()
            FROM src WHERE src.n > k * 100 AND src.n <= k * 100 + 100 AND o.id = src.id;
        END IF;
        COMMIT;
    END LOOP;
    INSERT INTO result VALUES (payload, completion, 2, pg_current_wal_insert_lsn() - lsn); COMMIT;
END $$;
-- Batches of 1,000 in id order, as the library's cleanup does, but without its bounds on id and time.
CREATE PROCEDURE purge(payload text) LANGUAGE plpgsql AS $$
DECLARE lsn pg_lsn := pg_current_wal_insert_lsn();
BEGIN
    FOR k IN 1..20 LOOP
        WITH picked AS MATERIALIZED (SELECT ctid FROM outbox.outbox_messages WHERE processed_on_utc IS NOT NULL
            ORDER BY id LIMIT 1000 FOR UPDATE SKIP LOCKED)
        DELETE FROM outbox.outbox_messages o USING picked WHERE o.ctid = picked.ctid;
        COMMIT;
    END LOOP;
    INSERT INTO result VALUES (payload, 'mark', 3, pg_current_wal_insert_lsn() - lsn); COMMIT;
END $$;
SQL
for payload in random order_lines; do
    for completion in mark delete; do
        sql -c "CALL life('$payload', '$completion')"
        # The checkpoint makes the pages cold, as they are when rows are purged days later.
        [ $completion = delete ] || sql -c 'VACUUM outbox.outbox_messages' -c CHECKPOINT -c "CALL purge('$payload')"
        lsn=$(sql -Atc 'SELECT pg_current_wal_insert_lsn()')
        sql -c 'VACUUM outbox.outbox_messages' \
            -c "INSERT INTO result VALUES ('$payload', '$completion', 4, pg_current_wal_insert_lsn() - '$lsn'::pg_lsn)"
    done
done
sql -c "SELECT payload, completion, round(sum(wal) FILTER (WHERE step = 1) / 20000) AS insert,
    round(sum(wal) FILTER (WHERE step = 2) / 20000) AS complete, round(coalesce(sum(wal) FILTER (WHERE step = 3), 0) / 20000) AS purge,
    round(sum(wal) FILTER (WHERE step = 4) / 20000) AS vacuum, round(sum(wal) / 20000) AS wal_bytes_per_message
    FROM result GROUP BY 1, 2 ORDER BY 1, 2 DESC"
