using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Princz.Outbox.Persistence.Npgsql;

#nullable disable

namespace Princz.Outbox.Persistence.EFCore.Migrations.Split
{
    /// <summary>
    /// Hand-written, not generated: adds the <c>metadata</c> column to outbox_message_records and to its detached partitions
    /// (<see cref="OutboxSchema.MetadataColumnSql"/>). It waits at most 5 s in all for its locks and then fails without a change;
    /// the migration is then not recorded, and the next run tries again. Down keeps the column: an older version neither reads
    /// nor writes it, and dropping it would lose the outside ids of the rows that wait. No designer file.
    /// </summary>
    [DbContext(typeof(OutboxSplitDbContext))]
    [Migration("20261229000001_OutboxSplitMetadataColumn")]
    public sealed class OutboxSplitMetadataColumn : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql(OutboxSchema.MetadataColumnSql(OutboxStorageLayout.Split));

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The column stays; see the summary.
        }
    }
}
