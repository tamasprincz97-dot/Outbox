CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL,
    CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY ("MigrationId")
);

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261109204414_OutboxSplitInitialSchema') THEN
        IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'outbox') THEN
            CREATE SCHEMA outbox;
        END IF;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261109204414_OutboxSplitInitialSchema') THEN
    CREATE TABLE outbox.inbox_messages (
        processed_on_utc timestamptz NOT NULL DEFAULT (clock_timestamp()),
        message_id uuid NOT NULL,
        consumer_id integer NOT NULL,
        CONSTRAINT "PK_inbox_messages" PRIMARY KEY (message_id, consumer_id),
        CONSTRAINT "CK_inbox_messages_message_id_not_empty" CHECK (message_id <> '00000000-0000-0000-0000-000000000000'::uuid)
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261109204414_OutboxSplitInitialSchema') THEN
    CREATE TABLE outbox.outbox_message_records (
        id uuid NOT NULL,
        type_id integer NOT NULL,
        content_format smallint NOT NULL,
        content_encoding smallint NOT NULL,
        correlation_id uuid,
        traceparent text,
        content bytea NOT NULL,
        CONSTRAINT "PK_outbox_message_records" PRIMARY KEY (id),
        CONSTRAINT "CK_outbox_message_records_id_not_empty" CHECK (id <> '00000000-0000-0000-0000-000000000000'),
        CONSTRAINT "CK_outbox_message_records_traceparent" CHECK (traceparent IS NULL OR octet_length(traceparent) = 55)
    )
    WITH (vacuum_truncate=false);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261109204414_OutboxSplitInitialSchema') THEN
    CREATE TABLE outbox.outbox_message_types (
        id integer NOT NULL,
        assembly_qualified_type_name text NOT NULL,
        CONSTRAINT "PK_outbox_message_types" PRIMARY KEY (id)
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261109204414_OutboxSplitInitialSchema') THEN
    CREATE TABLE outbox.outbox_message_state (
        id uuid NOT NULL,
        processed_on_utc timestamptz,
        next_retry_at timestamptz,
        failed_permanently_on_utc timestamptz,
        retry_count integer NOT NULL DEFAULT 0,
        error text,
        CONSTRAINT "PK_outbox_message_state" PRIMARY KEY (id),
        CONSTRAINT "FK_outbox_message_state_outbox_message_records_id" FOREIGN KEY (id) REFERENCES outbox.outbox_message_records (id) ON DELETE CASCADE
    )
    WITH (vacuum_truncate=false);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261109204414_OutboxSplitInitialSchema') THEN
    CREATE INDEX "IX_inbox_messages_processed" ON outbox.inbox_messages (processed_on_utc);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261109204414_OutboxSplitInitialSchema') THEN
    CREATE INDEX "IX_outbox_message_state_dead_letters" ON outbox.outbox_message_state (failed_permanently_on_utc, id) WHERE failed_permanently_on_utc IS NOT NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261109204414_OutboxSplitInitialSchema') THEN
    CREATE INDEX "IX_outbox_message_state_due" ON outbox.outbox_message_state (next_retry_at, id) WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NOT NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261109204414_OutboxSplitInitialSchema') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261109204414_OutboxSplitInitialSchema', '10.0.8');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261109204416_OutboxSplitPostCreate') THEN
    CREATE SCHEMA IF NOT EXISTS outbox;
    CREATE OR REPLACE FUNCTION outbox.message_time(id uuid) RETURNS timestamptz LANGUAGE sql IMMUTABLE PARALLEL SAFE RETURN to_timestamp(('x' || left(encode(uuid_send(id), 'hex'), 12))::bit(48)::bigint / 1000.0);
    CREATE OR REPLACE FUNCTION outbox.id_upper_bound(t timestamptz) RETURNS uuid LANGUAGE sql IMMUTABLE PARALLEL SAFE RETURN (lpad(to_hex(ceil(extract(epoch FROM t) * 1000)::bigint), 12, '0') || repeat('0', 20))::uuid;
    ALTER TABLE outbox.outbox_message_state DROP CONSTRAINT IF EXISTS "FK_outbox_message_state_outbox_message_records_id";
    CREATE INDEX IF NOT EXISTS "IX_outbox_message_state_fresh" ON outbox.outbox_message_state (id) WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL;
    ALTER TABLE outbox.outbox_message_state SET (vacuum_truncate = off, autovacuum_vacuum_scale_factor = 0, autovacuum_vacuum_threshold = 1000, autovacuum_vacuum_insert_scale_factor = 0, autovacuum_vacuum_insert_threshold = 1000, autovacuum_vacuum_cost_delay = 0, autovacuum_analyze_scale_factor = 0, autovacuum_analyze_threshold = 1000);
    ALTER INDEX outbox."PK_outbox_message_records" SET (fillfactor = 100);
    ALTER INDEX outbox."PK_outbox_message_state" SET (fillfactor = 100);
    DO $lz4$
    DECLARE
        v_table regclass := 'outbox.outbox_message_records'::regclass;
        v_lock_timeout text := current_setting('lock_timeout');
        -- One limit for the whole block, as the parent stays locked while each partition waits: 5 s, or the caller's
        -- lock_timeout when that is shorter.
        v_limit_ms int := (SELECT CASE WHEN setting::int BETWEEN 1 AND 5000 THEN setting::int ELSE 5000 END
            FROM pg_catalog.pg_settings WHERE name = 'lock_timeout');
        v_start timestamptz := clock_timestamp();
        v_part regclass;
    BEGIN
        IF NOT (SELECT 'lz4' = ANY (enumvals) FROM pg_catalog.pg_settings WHERE name = 'default_toast_compression')
           OR NOT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute a WHERE a.attname = 'content' AND a.attcompression <> 'l'
               AND (a.attrelid = v_table
                    OR a.attrelid IN (SELECT inhrelid FROM pg_catalog.pg_inherits WHERE inhparent = v_table))) THEN
            RETURN;
        END IF;
        PERFORM set_config('lock_timeout', v_limit_ms::text, true);
        ALTER TABLE outbox.outbox_message_records ALTER COLUMN content SET COMPRESSION lz4;
        FOR v_part IN SELECT inhrelid FROM pg_catalog.pg_inherits WHERE inhparent = v_table LOOP
            PERFORM set_config('lock_timeout',
                greatest(1, v_limit_ms - (extract(epoch FROM clock_timestamp() - v_start) * 1000)::int)::text, true);
            EXECUTE format('ALTER TABLE %s ALTER COLUMN content SET COMPRESSION lz4', v_part);
        END LOOP;
        PERFORM set_config('lock_timeout', v_lock_timeout, true);
    END
    $lz4$;

    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261109204416_OutboxSplitPostCreate') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261109204416_OutboxSplitPostCreate', '10.0.8');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261224000001_OutboxSplitPayloadCompression') THEN
    DO $lz4$
    DECLARE
        v_table regclass := 'outbox.outbox_message_records'::regclass;
        v_lock_timeout text := current_setting('lock_timeout');
        -- One limit for the whole block, as the parent stays locked while each partition waits: 5 s, or the caller's
        -- lock_timeout when that is shorter.
        v_limit_ms int := (SELECT CASE WHEN setting::int BETWEEN 1 AND 5000 THEN setting::int ELSE 5000 END
            FROM pg_catalog.pg_settings WHERE name = 'lock_timeout');
        v_start timestamptz := clock_timestamp();
        v_part regclass;
    BEGIN
        IF NOT (SELECT 'lz4' = ANY (enumvals) FROM pg_catalog.pg_settings WHERE name = 'default_toast_compression')
           OR NOT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute a WHERE a.attname = 'content' AND a.attcompression <> 'l'
               AND (a.attrelid = v_table
                    OR a.attrelid IN (SELECT inhrelid FROM pg_catalog.pg_inherits WHERE inhparent = v_table))) THEN
            RETURN;
        END IF;
        PERFORM set_config('lock_timeout', v_limit_ms::text, true);
        ALTER TABLE outbox.outbox_message_records ALTER COLUMN content SET COMPRESSION lz4;
        FOR v_part IN SELECT inhrelid FROM pg_catalog.pg_inherits WHERE inhparent = v_table LOOP
            PERFORM set_config('lock_timeout',
                greatest(1, v_limit_ms - (extract(epoch FROM clock_timestamp() - v_start) * 1000)::int)::text, true);
            EXECUTE format('ALTER TABLE %s ALTER COLUMN content SET COMPRESSION lz4', v_part);
        END LOOP;
        PERFORM set_config('lock_timeout', v_lock_timeout, true);
    END
    $lz4$;

    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261224000001_OutboxSplitPayloadCompression') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261224000001_OutboxSplitPayloadCompression', '10.0.8');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261229000001_OutboxSplitMetadataColumn') THEN
    DO $metadata$
    DECLARE
        v_table regclass := format('%I.%I', 'outbox', 'outbox_message_records')::regclass;
        v_lock_timeout text := current_setting('lock_timeout');
        v_limit_ms int := (SELECT CASE WHEN setting::int BETWEEN 1 AND 5000 THEN setting::int ELSE 5000 END
            FROM pg_catalog.pg_settings WHERE name = 'lock_timeout');
        v_start timestamptz := clock_timestamp();
        v_left_ms int;
        v_part regclass;
        v_pending text;
        v_detached regclass[];
    BEGIN
        -- A detached partition is a table of its own that carries the bounds of its time in the name and in a CHECK.
        v_detached := ARRAY(SELECT c.oid::regclass FROM pg_catalog.pg_class c
            WHERE c.relnamespace = 'outbox'::regnamespace AND c.relkind = 'r' AND NOT c.relispartition
              AND c.relname ~ ('^outbox_message_records_p' || repeat('[0-9]', 14) || '$')
              AND EXISTS (SELECT 1 FROM pg_catalog.pg_constraint k
                  WHERE k.conrelid = c.oid AND k.contype = 'c' AND k.conname = c.relname || '_bounds')
            ORDER BY c.oid);
        IF NOT EXISTS (SELECT 1 FROM unnest(v_detached || v_table) AS t(oid) WHERE NOT EXISTS (
            SELECT 1 FROM pg_catalog.pg_attribute a WHERE a.attrelid = t.oid AND a.attname = 'metadata' AND NOT a.attisdropped)) THEN
            RETURN;
        END IF;

        PERFORM set_config('lock_timeout', v_limit_ms::text, true);
        EXECUTE format('LOCK TABLE ONLY %s IN ACCESS EXCLUSIVE MODE', v_table);
        -- ADD COLUMN skips such a partition, and its detach could then not be finished on PostgreSQL 18.
        SELECT string_agg(inhrelid::regclass::text, ', ') INTO v_pending
            FROM pg_catalog.pg_inherits WHERE inhparent = v_table AND inhdetachpending;
        IF v_pending IS NOT NULL THEN
            RAISE EXCEPTION 'outbox: the detach of % is not finished, so the metadata column was not added', v_pending
                USING ERRCODE = '55000', HINT = 'Finish it with ALTER TABLE ... DETACH PARTITION ... FINALIZE, or let the '
                    'cleanup of a running dispatcher do it, and run this again.';
        END IF;
        -- Read again under the lock: a detach may have finished, or cleanup dropped a table, while this waited.
        FOR v_part IN
            SELECT c.oid::regclass FROM pg_catalog.pg_class c LEFT JOIN pg_catalog.pg_inherits i ON i.inhrelid = c.oid
            WHERE i.inhparent = v_table
               OR (c.relnamespace = 'outbox'::regnamespace AND c.relkind = 'r' AND NOT c.relispartition
                   AND c.relname ~ ('^outbox_message_records_p' || repeat('[0-9]', 14) || '$')
                   AND EXISTS (SELECT 1 FROM pg_catalog.pg_constraint k
                       WHERE k.conrelid = c.oid AND k.contype = 'c' AND k.conname = c.relname || '_bounds'))
            ORDER BY c.oid
        LOOP
            v_left_ms := v_limit_ms - (extract(epoch FROM clock_timestamp() - v_start) * 1000)::int;
            IF v_left_ms < 1 THEN
                RAISE EXCEPTION 'outbox: the metadata column was not added, because its locks took longer than % ms', v_limit_ms
                    USING ERRCODE = '55P03';
            END IF;
            PERFORM set_config('lock_timeout', v_left_ms::text, true);
            EXECUTE format('LOCK TABLE ONLY %s IN ACCESS EXCLUSIVE MODE', v_part);
            IF NOT (SELECT relispartition FROM pg_catalog.pg_class WHERE oid = v_part) THEN
                EXECUTE format('ALTER TABLE %s ADD COLUMN IF NOT EXISTS metadata text', v_part);
            END IF;
        END LOOP;
        EXECUTE format('ALTER TABLE %s ADD COLUMN IF NOT EXISTS metadata text', v_table);
        PERFORM set_config('lock_timeout', v_lock_timeout, true);
    END
    $metadata$;

    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261229000001_OutboxSplitMetadataColumn') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261229000001_OutboxSplitMetadataColumn', '10.0.8');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20270101000001_OutboxSplitScheduledMessages') THEN
    CREATE TABLE IF NOT EXISTS outbox.scheduled_messages (
        id uuid NOT NULL,
        due_at timestamptz NOT NULL,
        type_id integer NOT NULL,
        content_format smallint NOT NULL,
        content_encoding smallint NOT NULL,
        correlation_id uuid,
        traceparent text,
        content bytea NOT NULL,
        metadata text,
        CONSTRAINT "PK_scheduled_messages" PRIMARY KEY (id) WITH (fillfactor = 100),
        CONSTRAINT "CK_scheduled_messages_id_not_empty" CHECK (id <> '00000000-0000-0000-0000-000000000000'),
        CONSTRAINT "CK_scheduled_messages_traceparent" CHECK (traceparent IS NULL OR octet_length(traceparent) = 55)
    ) WITH (vacuum_truncate = off, autovacuum_vacuum_scale_factor = 0, autovacuum_vacuum_threshold = 1000, autovacuum_vacuum_insert_scale_factor = 0, autovacuum_vacuum_insert_threshold = 1000, autovacuum_vacuum_cost_delay = 0, autovacuum_analyze_scale_factor = 0, autovacuum_analyze_threshold = 1000);
    CREATE INDEX IF NOT EXISTS "IX_scheduled_messages_due" ON outbox.scheduled_messages (due_at, id);
    DO $lz4$
    DECLARE
        v_table regclass := 'outbox.scheduled_messages'::regclass;
        v_lock_timeout text := current_setting('lock_timeout');
        -- One limit for the whole block, as the parent stays locked while each partition waits: 5 s, or the caller's
        -- lock_timeout when that is shorter.
        v_limit_ms int := (SELECT CASE WHEN setting::int BETWEEN 1 AND 5000 THEN setting::int ELSE 5000 END
            FROM pg_catalog.pg_settings WHERE name = 'lock_timeout');
        v_start timestamptz := clock_timestamp();
        v_part regclass;
    BEGIN
        IF NOT (SELECT 'lz4' = ANY (enumvals) FROM pg_catalog.pg_settings WHERE name = 'default_toast_compression')
           OR NOT EXISTS (SELECT 1 FROM pg_catalog.pg_attribute a WHERE a.attname = 'content' AND a.attcompression <> 'l'
               AND (a.attrelid = v_table
                    OR a.attrelid IN (SELECT inhrelid FROM pg_catalog.pg_inherits WHERE inhparent = v_table))) THEN
            RETURN;
        END IF;
        PERFORM set_config('lock_timeout', v_limit_ms::text, true);
        ALTER TABLE outbox.scheduled_messages ALTER COLUMN content SET COMPRESSION lz4;
        FOR v_part IN SELECT inhrelid FROM pg_catalog.pg_inherits WHERE inhparent = v_table LOOP
            PERFORM set_config('lock_timeout',
                greatest(1, v_limit_ms - (extract(epoch FROM clock_timestamp() - v_start) * 1000)::int)::text, true);
            EXECUTE format('ALTER TABLE %s ALTER COLUMN content SET COMPRESSION lz4', v_part);
        END LOOP;
        PERFORM set_config('lock_timeout', v_lock_timeout, true);
    END
    $lz4$;

    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20270101000001_OutboxSplitScheduledMessages') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20270101000001_OutboxSplitScheduledMessages', '10.0.8');
    END IF;
END $EF$;
COMMIT;

