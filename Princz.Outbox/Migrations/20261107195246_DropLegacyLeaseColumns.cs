using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Princz.Outbox.Migrations
{
    /// <inheritdoc />
    public partial class DropLegacyLeaseColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "leased_until",
                schema: "outbox",
                table: "outbox_messages");

            migrationBuilder.DropColumn(
                name: "locked_by",
                schema: "outbox",
                table: "outbox_messages");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "leased_until",
                schema: "outbox",
                table: "outbox_messages",
                type: "timestamptz",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "locked_by",
                schema: "outbox",
                table: "outbox_messages",
                type: "text",
                nullable: true);
        }
    }
}
