using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Princz.Outbox.Migrations
{
    /// <inheritdoc />
    public partial class OutboxInitialSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "outbox");

            migrationBuilder.CreateTable(
                name: "inbox_messages",
                schema: "outbox",
                columns: table => new
                {
                    processed_on_utc = table.Column<DateTime>(type: "timestamptz", nullable: false),
                    message_id = table.Column<string>(type: "text", nullable: false),
                    consumer_type = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_inbox_messages", x => new { x.message_id, x.consumer_type });
                    table.CheckConstraint("CK_inbox_messages_message_id_not_empty", "message_id <> '00000000-0000-0000-0000-000000000000'");
                });

            migrationBuilder.CreateTable(
                name: "outbox_message_types",
                schema: "outbox",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    assembly_qualified_type_name = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outbox_message_types", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "outbox_messages",
                schema: "outbox",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    occurred_on_utc = table.Column<DateTime>(type: "timestamptz", nullable: false),
                    processed_on_utc = table.Column<DateTime>(type: "timestamptz", nullable: true),
                    next_retry_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true),
                    failed_permanently_on_utc = table.Column<DateTime>(type: "timestamptz", nullable: true),
                    type_id = table.Column<int>(type: "integer", nullable: false),
                    retry_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    error = table.Column<string>(type: "text", nullable: true),
                    content = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outbox_messages", x => x.id);
                    table.CheckConstraint("CK_outbox_messages_id_not_empty", "id <> '00000000-0000-0000-0000-000000000000'");
                    table.ForeignKey(
                        name: "FK_outbox_messages_outbox_message_types_type_id",
                        column: x => x.type_id,
                        principalSchema: "outbox",
                        principalTable: "outbox_message_types",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_inbox_messages_processed",
                schema: "outbox",
                table: "inbox_messages",
                column: "processed_on_utc");

            migrationBuilder.CreateIndex(
                name: "IX_outbox_messages_dead_letters",
                schema: "outbox",
                table: "outbox_messages",
                columns: new[] { "failed_permanently_on_utc", "id" },
                filter: "failed_permanently_on_utc IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_outbox_messages_due",
                schema: "outbox",
                table: "outbox_messages",
                columns: new[] { "next_retry_at", "occurred_on_utc", "id" },
                filter: "processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_outbox_messages_fresh",
                schema: "outbox",
                table: "outbox_messages",
                columns: new[] { "occurred_on_utc", "id" },
                filter: "processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_outbox_messages_processed",
                schema: "outbox",
                table: "outbox_messages",
                column: "processed_on_utc",
                filter: "processed_on_utc IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "inbox_messages",
                schema: "outbox");

            migrationBuilder.DropTable(
                name: "outbox_messages",
                schema: "outbox");

            migrationBuilder.DropTable(
                name: "outbox_message_types",
                schema: "outbox");
        }
    }
}
