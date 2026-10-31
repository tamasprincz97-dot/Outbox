CREATE TABLE IF NOT EXISTS "__EFMigrationsHistory" (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL,
    CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY ("MigrationId")
);

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260101151551_OutboxInitialSchema') THEN
        IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'outbox') THEN
            CREATE SCHEMA outbox;
        END IF;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260101151551_OutboxInitialSchema') THEN
    CREATE TABLE outbox.outbox_message_types (
        id integer GENERATED ALWAYS AS IDENTITY,
        assembly_qualified_type_name text NOT NULL,
        CONSTRAINT "PK_outbox_message_types" PRIMARY KEY (id)
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260101151551_OutboxInitialSchema') THEN
    CREATE TABLE outbox.outbox_messages (
        id uuid NOT NULL,
        occurred_on_utc timestamptz NOT NULL,
        processed_on_utc timestamptz,
        type_id integer NOT NULL,
        error text,
        content bytea NOT NULL,
        CONSTRAINT "PK_outbox_messages" PRIMARY KEY (id),
        CONSTRAINT "FK_outbox_messages_outbox_message_types_type_id" FOREIGN KEY (type_id) REFERENCES outbox.outbox_message_types (id) ON DELETE CASCADE
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260101151551_OutboxInitialSchema') THEN
    CREATE INDEX "IX_outbox_messages_occurred_on_utc" ON outbox.outbox_messages (occurred_on_utc) INCLUDE (id, type_id, content) WHERE processed_on_utc IS NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260101151551_OutboxInitialSchema') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20260101151551_OutboxInitialSchema', '9.0.11');
    END IF;
END $EF$;
COMMIT;

