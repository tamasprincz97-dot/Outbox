CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL,
    CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY ("MigrationId")
);

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261109095113_OutboxInitialSchema') THEN
        IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'outbox') THEN
            CREATE SCHEMA outbox;
        END IF;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261109095113_OutboxInitialSchema') THEN
    CREATE TABLE outbox.inbox_messages (
        processed_on_utc timestamptz NOT NULL,
        message_id text NOT NULL,
        consumer_type text NOT NULL,
        CONSTRAINT "PK_inbox_messages" PRIMARY KEY (message_id, consumer_type),
        CONSTRAINT "CK_inbox_messages_message_id_not_empty" CHECK (message_id <> '00000000-0000-0000-0000-000000000000')
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261109095113_OutboxInitialSchema') THEN
    CREATE TABLE outbox.outbox_message_types (
        id integer NOT NULL,
        assembly_qualified_type_name text NOT NULL,
        CONSTRAINT "PK_outbox_message_types" PRIMARY KEY (id)
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261109095113_OutboxInitialSchema') THEN
    CREATE TABLE outbox.outbox_messages (
        id uuid NOT NULL,
        occurred_on_utc timestamptz NOT NULL,
        processed_on_utc timestamptz,
        next_retry_at timestamptz,
        failed_permanently_on_utc timestamptz,
        type_id integer NOT NULL,
        retry_count integer NOT NULL DEFAULT 0,
        error text,
        content bytea NOT NULL,
        CONSTRAINT "PK_outbox_messages" PRIMARY KEY (id),
        CONSTRAINT "CK_outbox_messages_id_not_empty" CHECK (id <> '00000000-0000-0000-0000-000000000000'),
        CONSTRAINT "FK_outbox_messages_outbox_message_types_type_id" FOREIGN KEY (type_id) REFERENCES outbox.outbox_message_types (id) ON DELETE RESTRICT
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261109095113_OutboxInitialSchema') THEN
    CREATE INDEX "IX_inbox_messages_processed" ON outbox.inbox_messages (processed_on_utc);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261109095113_OutboxInitialSchema') THEN
    CREATE INDEX "IX_outbox_messages_dead_letters" ON outbox.outbox_messages (failed_permanently_on_utc, id) WHERE failed_permanently_on_utc IS NOT NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261109095113_OutboxInitialSchema') THEN
    CREATE INDEX "IX_outbox_messages_due" ON outbox.outbox_messages (next_retry_at, occurred_on_utc, id) WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NOT NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261109095113_OutboxInitialSchema') THEN
    CREATE INDEX "IX_outbox_messages_fresh" ON outbox.outbox_messages (occurred_on_utc, id) WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261109095113_OutboxInitialSchema') THEN
    CREATE INDEX "IX_outbox_messages_processed" ON outbox.outbox_messages (processed_on_utc) WHERE processed_on_utc IS NOT NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261109095113_OutboxInitialSchema') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261109095113_OutboxInitialSchema', '10.0.8');
    END IF;
END $EF$;
COMMIT;

