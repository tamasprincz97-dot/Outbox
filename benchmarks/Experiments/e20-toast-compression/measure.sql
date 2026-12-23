\pset pager off
SET client_min_messages = warning;
CREATE TABLE src(kind text, size int, n int, body bytea, PRIMARY KEY (kind, size, n));
ALTER TABLE src ALTER COLUMN body SET STORAGE EXTERNAL;
-- text64: random base64 text, as the harness sends. json: order lines with random numbers. 200 distinct bodies per cell.
INSERT INTO src SELECT 'text64', s, n, convert_to(left((SELECT string_agg(translate(encode(sha256((n || ':' || s || ':' || g)::bytea), 'base64'), E'\n=', ''), '') FROM generate_series(1, s / 40 + 2) g), s), 'UTF8')
FROM unnest(ARRAY[512, 3072, 8192, 16384]) s, generate_series(1, 200) n;
INSERT INTO src SELECT 'json', s, n, convert_to(left((SELECT string_agg(format('{"lineId":"%s","sku":"SKU-%s","quantity":%s,"unitPrice":%s.%s,"currency":"EUR","discount":null}', md5(n || ':' || s || ':' || g), (hashtext(n || 'a' || g) & 65535), 1 + (g * n) % 9, (hashtext(n || 'b' || g) & 1023), (g * 7 + n) % 90 + 10), ',') FROM generate_series(1, s / 100 + 2) g), s), 'UTF8')
FROM unnest(ARRAY[512, 3072, 8192, 16384]) s, generate_series(1, 200) n;
VACUUM ANALYZE src;
ALTER TABLE outbox.outbox_messages SET (autovacuum_enabled = off, toast.autovacuum_enabled = off);
CREATE TABLE result(kind text, size int, arm text, round int, insert_us float8, read_us float8, wal float8, stored float8);
-- One cell: an empty table, one insert statement, then one read of every payload. Round 0 warms up and is not reported.
CREATE PROCEDURE cell(k text, s int, arm text, r int) LANGUAGE plpgsql AS $$
DECLARE t0 timestamptz; t1 timestamptz; t2 timestamptz; w pg_lsn; rows int := 4000; x bigint;
BEGIN
  TRUNCATE outbox.outbox_messages;
  EXECUTE 'ALTER TABLE outbox.outbox_messages ALTER COLUMN content SET STORAGE ' || CASE arm WHEN 'external' THEN 'EXTERNAL' ELSE 'EXTENDED' END;
  EXECUTE 'ALTER TABLE outbox.outbox_messages ALTER COLUMN content SET COMPRESSION ' || CASE arm WHEN 'lz4' THEN 'lz4' ELSE 'pglz' END;
  COMMIT;
  w := pg_current_wal_insert_lsn(); t0 := clock_timestamp();
  INSERT INTO outbox.outbox_messages (id, type_id, content_format, content_encoding, content)
  SELECT (lpad(to_hex(1766000000000 + i), 12, '0') || '7000800000000000' || lpad(to_hex(i), 4, '0'))::uuid, 1, 1, 0, body
  FROM generate_series(1, rows) i JOIN src ON kind = k AND size = s AND n = 1 + i % 200;
  t1 := clock_timestamp();
  INSERT INTO result SELECT k, s, arm, r, extract(epoch FROM t1 - t0) * 1e6 / rows, NULL, (pg_current_wal_insert_lsn() - w) / rows, (SELECT avg(pg_column_size(content)) FROM outbox.outbox_messages);
  t1 := clock_timestamp();
  SELECT sum(get_byte(content, s - 1)) INTO x FROM outbox.outbox_messages;
  t2 := clock_timestamp();
  UPDATE result SET read_us = extract(epoch FROM t2 - t1) * 1e6 / rows WHERE kind = k AND size = s AND result.arm = cell.arm AND round = r;
  COMMIT;
END $$;
DO $$ DECLARE r int; k text; s int; a text; arms text[] := ARRAY['pglz', 'lz4', 'external'];
BEGIN
  FOR r IN 0..3 LOOP FOREACH k IN ARRAY ARRAY['text64', 'json'] LOOP FOREACH s IN ARRAY ARRAY[512, 3072, 8192, 16384] LOOP
    FOR i IN 0..2 LOOP a := arms[1 + (i + r) % 3]; CALL cell(k, s, a, r); END LOOP;
  END LOOP; END LOOP; END LOOP;
END $$;
SELECT kind, size, arm, round(percentile_cont(0.5) WITHIN GROUP (ORDER BY insert_us)::numeric, 1) AS insert_us, round(min(insert_us)::numeric, 1) || '-' || round(max(insert_us)::numeric, 1) AS insert_range,
  round(percentile_cont(0.5) WITHIN GROUP (ORDER BY read_us)::numeric, 1) AS read_us, round(avg(wal)::numeric) AS wal_b, round(avg(stored)::numeric) AS stored_b
FROM result WHERE round > 0 GROUP BY 1, 2, 3 ORDER BY 1, 2, 3 DESC;
