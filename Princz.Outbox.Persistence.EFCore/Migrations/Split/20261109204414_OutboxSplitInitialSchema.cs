using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Princz.Outbox.Persistence.EFCore.Migrations.Split
{
    /// <inheritdoc />
    public partial class OutboxSplitInitialSchema : Migration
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
                    processed_on_utc = table.Column<DateTime>(type: "timestamptz", nullable: false, defaultValueSql: "clock_timestamp()"),
                    message_id = table.Column<Guid>(type: "uuid", nullable: false),
                    consumer_id = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_inbox_messages", x => new { x.message_id, x.consumer_id });
                    table.CheckConstraint("CK_inbox_messages_message_id_not_empty", "message_id <> '00000000-0000-0000-0000-000000000000'::uuid");
                });

            migrationBuilder.CreateTable(
                name: "outbox_message_records",
                schema: "outbox",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    type_id = table.Column<int>(type: "integer", nullable: false),
                    content_format = table.Column<short>(type: "smallint", nullable: false),
                    content_encoding = table.Column<short>(type: "smallint", nullable: false),
                    correlation_id = table.Column<Guid>(type: "uuid", nullable: true),
                    traceparent = table.Column<string>(type: "text", nullable: true),
                    content = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outbox_message_records", x => x.id);
                    table.CheckConstraint("CK_outbox_message_records_id_not_empty", "id <> '00000000-0000-0000-0000-000000000000'");
                    table.CheckConstraint("CK_outbox_message_records_traceparent", "traceparent IS NULL OR octet_length(traceparent) = 55");
                })
                .Annotation("Npgsql:StorageParameter:vacuum_truncate", false);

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
                name: "outbox_message_state",
                schema: "outbox",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    processed_on_utc = table.Column<DateTime>(type: "timestamptz", nullable: true),
                    next_retry_at = table.Column<DateTime>(type: "timestamptz", nullable: true),
                    failed_permanently_on_utc = table.Column<DateTime>(type: "timestamptz", nullable: true),
                    retry_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    error = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outbox_message_state", x => x.id);
                    table.ForeignKey(
                        name: "FK_outbox_message_state_outbox_message_records_id",
                        column: x => x.id,
                        principalSchema: "outbox",
                        principalTable: "outbox_message_records",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                })
                .Annotation("Npgsql:StorageParameter:vacuum_truncate", false);

            migrationBuilder.CreateIndex(
                name: "IX_inbox_messages_processed",
                schema: "outbox",
                table: "inbox_messages",
                column: "processed_on_utc");

            migrationBuilder.CreateIndex(
                name: "IX_outbox_message_state_dead_letters",
                schema: "outbox",
                table: "outbox_message_state",
                columns: new[] { "failed_permanently_on_utc", "id" },
                filter: "failed_permanently_on_utc IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_outbox_message_state_due",
                schema: "outbox",
                table: "outbox_message_state",
                columns: new[] { "next_retry_at", "id" },
                filter: "processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL AND next_retry_at IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "inbox_messages",
                schema: "outbox");

            migrationBuilder.DropTable(
                name: "outbox_message_state",
                schema: "outbox");

            migrationBuilder.DropTable(
                name: "outbox_message_types",
                schema: "outbox");

            migrationBuilder.DropTable(
                name: "outbox_message_records",
                schema: "outbox");
        }
    }
}
