using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Princz.Outbox.Persistence.Npgsql;

#nullable disable

namespace Samples.Shipping.Consumer.Migrations
{
    /// <summary>
    /// Hand-written, after the generated InitialCreate: what the EF model cannot express (functions
    /// <c>outbox.message_time(id)</c> and <c>outbox.id_upper_bound(t)</c>, primary-key fillfactor 100). Every context
    /// that maps the outbox tables in its own migrations needs this once. It changes no column, so it has no designer file.
    /// </summary>
    [DbContext(typeof(ShippingDbContext))]
    [Migration("20261113000213_OutboxPostCreate")]
    public sealed class OutboxPostCreate : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql(OutboxSchema.PostCreateSql(OutboxStorageLayout.SingleTable));

        protected override void Down(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("""
                ALTER INDEX outbox."PK_outbox_messages" RESET (fillfactor);
                DROP FUNCTION IF EXISTS outbox.id_upper_bound(timestamptz);
                DROP FUNCTION IF EXISTS outbox.message_time(uuid);
                """);
    }
}
