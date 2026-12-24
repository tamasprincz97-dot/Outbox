using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Princz.Outbox.Persistence.Npgsql;

#nullable disable

namespace Princz.Outbox.Persistence.EFCore.Migrations.Split
{
    /// <summary>
    /// Hand-written, not generated: puts the payload column (outbox_message_records.content) and its partitions on lz4 TOAST
    /// compression (<see cref="OutboxSchema.PayloadCompressionSql"/>) in a database created before it was part of
    /// <see cref="OutboxSchema.PostCreateSql"/>. Only rows written afterwards are affected. Up and Down
    /// each wait at most 5 s in all for their locks behind open transactions, parent and partitions together; a timeout fails
    /// this migration, which is then not recorded, and the next run tries again. A retrying execution strategy repeats it
    /// at once (docs/guide.md). No designer file; the snapshot is unaffected.
    /// </summary>
    [DbContext(typeof(OutboxSplitDbContext))]
    [Migration("20261224000001_OutboxSplitPayloadCompression")]
    public sealed class OutboxSplitPayloadCompression : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql(OutboxSchema.PayloadCompressionSql(OutboxStorageLayout.Split));

        protected override void Down(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("""
                DO $lz4$
                DECLARE
                    v_lock_timeout text := current_setting('lock_timeout');
                    v_start timestamptz := clock_timestamp();
                    v_part regclass;
                BEGIN
                    -- The same 5 s limit as Up, for the parent and its partitions together.
                    PERFORM set_config('lock_timeout', '5s', true);
                    ALTER TABLE outbox.outbox_message_records ALTER COLUMN content SET COMPRESSION DEFAULT;
                    FOR v_part IN SELECT inhrelid FROM pg_catalog.pg_inherits
                        WHERE inhparent = 'outbox.outbox_message_records'::regclass LOOP
                        PERFORM set_config('lock_timeout',
                            greatest(1, 5000 - (extract(epoch FROM clock_timestamp() - v_start) * 1000)::int)::text, true);
                        EXECUTE format('ALTER TABLE %s ALTER COLUMN content SET COMPRESSION DEFAULT', v_part);
                    END LOOP;
                    PERFORM set_config('lock_timeout', v_lock_timeout, true);
                END
                $lz4$;
                """);
    }
}
