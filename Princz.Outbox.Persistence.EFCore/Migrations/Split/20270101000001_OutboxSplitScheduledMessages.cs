using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Princz.Outbox.Persistence.Npgsql;

#nullable disable

namespace Princz.Outbox.Persistence.EFCore.Migrations.Split
{
    /// <summary>
    /// Hand-written, not generated: creates the table of the scheduled messages (<see cref="OutboxSchema.ScheduledMessagesSql"/>). It
    /// locks no other table. Down keeps the table: an older version neither reads nor writes it, and dropping it would lose the
    /// messages that wait. The Down of <see cref="OutboxSplitPostCreate"/> drops it. No designer file; the model does not map
    /// the table.
    /// </summary>
    [DbContext(typeof(OutboxSplitDbContext))]
    [Migration("20270101000001_OutboxSplitScheduledMessages")]
    public sealed class OutboxSplitScheduledMessages : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(OutboxSchema.ScheduledMessagesSql());

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The table stays; see the summary.
        }
    }
}
