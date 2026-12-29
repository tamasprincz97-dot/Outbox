using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Princz.Outbox.Persistence.Npgsql;

#nullable disable

namespace Samples.Shipping.Consumer.Migrations;

/// <summary>
/// The metadata column of the outbox table. The library's block stands in place of the generated <c>AddColumn</c>, which waits
/// for its lock without a limit and misses a detached partition. Down keeps the column: rows that wait may need it.
/// </summary>
[DbContext(typeof(ShippingDbContext))]
[Migration("20261229000000_OutboxMetadataColumn")]
public sealed class OutboxMetadataColumn : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql(OutboxSchema.MetadataColumnSql(OutboxStorageLayout.SingleTable));

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // The column stays; see the summary.
    }
}
