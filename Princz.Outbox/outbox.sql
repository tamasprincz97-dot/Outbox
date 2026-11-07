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
    VALUES ('20260101151551_OutboxInitialSchema', '10.0.8');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260603000000_AddLeaseColumnsAndInboxTable') THEN
    ALTER TABLE outbox.outbox_messages ADD retry_count integer NOT NULL DEFAULT 0;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260603000000_AddLeaseColumnsAndInboxTable') THEN
    ALTER TABLE outbox.outbox_messages ADD locked_by text;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260603000000_AddLeaseColumnsAndInboxTable') THEN
    ALTER TABLE outbox.outbox_messages ADD leased_until timestamptz;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260603000000_AddLeaseColumnsAndInboxTable') THEN
    ALTER TABLE outbox.outbox_messages ADD next_retry_at timestamptz;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260603000000_AddLeaseColumnsAndInboxTable') THEN
    ALTER TABLE outbox.outbox_messages ADD failed_permanently_on_utc timestamptz;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260603000000_AddLeaseColumnsAndInboxTable') THEN
    DROP INDEX outbox."IX_outbox_messages_occurred_on_utc";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260603000000_AddLeaseColumnsAndInboxTable') THEN
    CREATE INDEX "IX_outbox_messages_occurred_on_utc" ON outbox.outbox_messages (occurred_on_utc) INCLUDE (id, type_id, content) WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260603000000_AddLeaseColumnsAndInboxTable') THEN
    CREATE TABLE outbox.inbox_messages (
        message_id text NOT NULL,
        consumer_type text NOT NULL,
        processed_on_utc timestamptz NOT NULL,
        CONSTRAINT "PK_inbox_messages" PRIMARY KEY (message_id, consumer_type)
    );
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20260603000000_AddLeaseColumnsAndInboxTable') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20260603000000_AddLeaseColumnsAndInboxTable', '10.0.8');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261031040721_ReliabilityAndPendingIndex') THEN
    ALTER TABLE outbox.outbox_messages DROP CONSTRAINT "FK_outbox_messages_outbox_message_types_type_id";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261031040721_ReliabilityAndPendingIndex') THEN
    DROP INDEX outbox."IX_outbox_messages_occurred_on_utc";
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261031040721_ReliabilityAndPendingIndex') THEN
    ALTER TABLE outbox.outbox_message_types ALTER COLUMN id DROP IDENTITY;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261031040721_ReliabilityAndPendingIndex') THEN
    CREATE INDEX "IX_outbox_messages_pending" ON outbox.outbox_messages (occurred_on_utc, id) WHERE processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261031040721_ReliabilityAndPendingIndex') THEN
    ALTER TABLE outbox.outbox_messages ADD CONSTRAINT "FK_outbox_messages_outbox_message_types_type_id" FOREIGN KEY (type_id) REFERENCES outbox.outbox_message_types (id) ON DELETE RESTRICT;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261031040721_ReliabilityAndPendingIndex') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261031040721_ReliabilityAndPendingIndex', '10.0.8');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261102135200_RetentionIndexes') THEN
    CREATE INDEX "IX_outbox_messages_dead_letters" ON outbox.outbox_messages (failed_permanently_on_utc, id) WHERE failed_permanently_on_utc IS NOT NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261102135200_RetentionIndexes') THEN
    CREATE INDEX "IX_outbox_messages_processed" ON outbox.outbox_messages (processed_on_utc) WHERE processed_on_utc IS NOT NULL;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261102135200_RetentionIndexes') THEN
    CREATE INDEX "IX_inbox_messages_processed" ON outbox.inbox_messages (processed_on_utc);
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261102135200_RetentionIndexes') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261102135200_RetentionIndexes', '10.0.8');
    END IF;
END $EF$;
COMMIT;

START TRANSACTION;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261107195246_DropLegacyLeaseColumns') THEN
    ALTER TABLE outbox.outbox_messages DROP COLUMN leased_until;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261107195246_DropLegacyLeaseColumns') THEN
    ALTER TABLE outbox.outbox_messages DROP COLUMN locked_by;
    END IF;
END $EF$;

DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM "__EFMigrationsHistory" WHERE "MigrationId" = '20261107195246_DropLegacyLeaseColumns') THEN
    INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
    VALUES ('20261107195246_DropLegacyLeaseColumns', '10.0.8');
    END IF;
END $EF$;
COMMIT;

