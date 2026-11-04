using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Princz.Outbox.Migrations
{
    /// <inheritdoc />
    public partial class ReliabilityAndPendingIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_outbox_messages_outbox_message_types_type_id",
                schema: "outbox",
                table: "outbox_messages");

            migrationBuilder.DropIndex(
                name: "IX_outbox_messages_occurred_on_utc",
                schema: "outbox",
                table: "outbox_messages");

            migrationBuilder.AlterColumn<int>(
                name: "id",
                schema: "outbox",
                table: "outbox_message_types",
                type: "integer",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "integer")
                .OldAnnotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn);

            migrationBuilder.CreateIndex(
                name: "IX_outbox_messages_pending",
                schema: "outbox",
                table: "outbox_messages",
                columns: new[] { "occurred_on_utc", "id" },
                filter: "processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL");

            migrationBuilder.AddForeignKey(
                name: "FK_outbox_messages_outbox_message_types_type_id",
                schema: "outbox",
                table: "outbox_messages",
                column: "type_id",
                principalSchema: "outbox",
                principalTable: "outbox_message_types",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_outbox_messages_outbox_message_types_type_id",
                schema: "outbox",
                table: "outbox_messages");

            migrationBuilder.DropIndex(
                name: "IX_outbox_messages_pending",
                schema: "outbox",
                table: "outbox_messages");

            migrationBuilder.AlterColumn<int>(
                name: "id",
                schema: "outbox",
                table: "outbox_message_types",
                type: "integer",
                nullable: false,
                oldClrType: typeof(int),
                oldType: "integer")
                .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn);

            migrationBuilder.CreateIndex(
                name: "IX_outbox_messages_occurred_on_utc",
                schema: "outbox",
                table: "outbox_messages",
                column: "occurred_on_utc",
                filter: "processed_on_utc IS NULL AND failed_permanently_on_utc IS NULL")
                .Annotation("Npgsql:IndexInclude", new[] { "id", "type_id", "content" });

            migrationBuilder.AddForeignKey(
                name: "FK_outbox_messages_outbox_message_types_type_id",
                schema: "outbox",
                table: "outbox_messages",
                column: "type_id",
                principalSchema: "outbox",
                principalTable: "outbox_message_types",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
