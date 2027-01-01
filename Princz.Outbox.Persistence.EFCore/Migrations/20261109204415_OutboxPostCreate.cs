using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Princz.Outbox.Persistence.Npgsql;

#nullable disable

namespace Princz.Outbox.Persistence.EFCore.Migrations
{
    /// <summary>
    /// Hand-written, not generated: what <c>dotnet ef</c> cannot express in the model (<see cref="OutboxSchema.PostCreateSql"/>):
    /// <c>outbox.message_time(id)</c>, <c>outbox.id_upper_bound(t)</c> and primary-key fillfactor 100. It changes no column, so
    /// it has no target model (no designer file) and the model snapshot is unaffected.
    /// </summary>
    [DbContext(typeof(OutboxDbContext))]
    [Migration("20261109204415_OutboxPostCreate")]
    public sealed class OutboxPostCreate : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql(OutboxSchema.FirstPostCreateSql(OutboxStorageLayout.SingleTable));

        protected override void Down(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("""
                ALTER INDEX outbox."PK_outbox_messages" RESET (fillfactor);
                DROP TABLE IF EXISTS outbox.scheduled_messages;
                DROP FUNCTION IF EXISTS outbox.id_upper_bound(timestamptz);
                DROP FUNCTION IF EXISTS outbox.message_time(uuid);
                """);
    }
}
