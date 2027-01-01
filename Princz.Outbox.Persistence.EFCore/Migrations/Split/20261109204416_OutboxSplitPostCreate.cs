using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Princz.Outbox.Persistence.Npgsql;

#nullable disable

namespace Princz.Outbox.Persistence.EFCore.Migrations.Split
{
    /// <summary>
    /// Hand-written, not generated: the Split half of <see cref="OutboxSchema.PostCreateSql"/>. Besides the functions and the
    /// fillfactor, it drops EF's linking foreign key (state.id -> records.id, which entity splitting always generates), creates
    /// the fresh index on state <c>(id)</c> (EF would also put an index on <c>id</c> on records) and sets the state table's
    /// autovacuum parameters (Npgsql puts an entity's storage parameters on both tables). No designer file; the snapshot is
    /// unaffected, and the generated migration stays untouched.
    /// </summary>
    [DbContext(typeof(OutboxSplitDbContext))]
    [Migration("20261109204416_OutboxSplitPostCreate")]
    public sealed class OutboxSplitPostCreate : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql(OutboxSchema.FirstPostCreateSql(OutboxStorageLayout.Split));

        protected override void Down(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("""
                ALTER INDEX outbox."PK_outbox_message_state" RESET (fillfactor);
                ALTER INDEX outbox."PK_outbox_message_records" RESET (fillfactor);
                ALTER TABLE outbox.outbox_message_state RESET (autovacuum_vacuum_scale_factor, autovacuum_vacuum_threshold,
                    autovacuum_vacuum_insert_scale_factor, autovacuum_vacuum_insert_threshold, autovacuum_vacuum_cost_delay,
                    autovacuum_analyze_scale_factor, autovacuum_analyze_threshold);
                DROP INDEX IF EXISTS outbox."IX_outbox_message_state_fresh";
                ALTER TABLE outbox.outbox_message_state ADD CONSTRAINT "FK_outbox_message_state_outbox_message_records_id"
                    FOREIGN KEY (id) REFERENCES outbox.outbox_message_records (id) ON DELETE CASCADE;
                DROP TABLE IF EXISTS outbox.scheduled_messages;
                DROP FUNCTION IF EXISTS outbox.id_upper_bound(timestamptz);
                DROP FUNCTION IF EXISTS outbox.message_time(uuid);
                """);
    }
}
