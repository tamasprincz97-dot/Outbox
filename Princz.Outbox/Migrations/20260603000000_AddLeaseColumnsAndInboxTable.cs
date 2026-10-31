using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Princz.Outbox.Migrations
{
    /// <inheritdoc />
    public partial class AddLeaseColumnsAndInboxTable : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "retry_count",
                schema: "outbox",
                table: "outbox_messages",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "locked_by",
                schema: "outbox",
                table: "outbox_messages",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "leased_until",
                schema: "outbox",
                table: "outbox_messages",
                type: "timestamptz",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "next_retry_at",
                schema: "outbox",
                table: "outbox_messages",
                type: "timestamptz",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "failed_permanently_on_utc",
                schema: "outbox",
                table: "outbox_messages",
                type: "timestamptz",
                nullable: true);

            migrationBuilder.DropIndex(
                name: "IX_outbox_messages_occurred_on_utc",
                schema: "outbox",
                table: "outbox_messages");

            migrationBuilder.CreateIndex(
                name: "IX_outbox_messages_occurred_on_utc",
                schema: "outbox",
                table: "outbox_messages",
                column: "occurred_on_utc",
                filter: "processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL")
                .Annotation("Npgsql:IndexInclude", new[] { "id", "type_id", "content" });

            migrationBuilder.CreateTable(
                name: "inbox_messages",
                schema: "outbox",
                columns: table => new
                {
                    message_id = table.Column<string>(type: "text", nullable: false),
                    consumer_type = table.Column<string>(type: "text", nullable: false),
                    processed_on_utc = table.Column<DateTime>(type: "timestamptz", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_inbox_messages", x => new { x.message_id, x.consumer_type });
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "inbox_messages",
                schema: "outbox");

            migrationBuilder.DropIndex(
                name: "IX_outbox_messages_occurred_on_utc",
                schema: "outbox",
                table: "outbox_messages");

            migrationBuilder.CreateIndex(
                name: "IX_outbox_messages_occurred_on_utc",
                schema: "outbox",
                table: "outbox_messages",
                column: "occurred_on_utc",
                filter: "processed_on_utc IS NULL")
                .Annotation("Npgsql:IndexInclude", new[] { "id", "type_id", "content" });

            migrationBuilder.DropColumn(
                name: "failed_permanently_on_utc",
                schema: "outbox",
                table: "outbox_messages");

            migrationBuilder.DropColumn(
                name: "next_retry_at",
                schema: "outbox",
                table: "outbox_messages");

            migrationBuilder.DropColumn(
                name: "leased_until",
                schema: "outbox",
                table: "outbox_messages");

            migrationBuilder.DropColumn(
                name: "locked_by",
                schema: "outbox",
                table: "outbox_messages");

            migrationBuilder.DropColumn(
                name: "retry_count",
                schema: "outbox",
                table: "outbox_messages");
        }
    }
}
