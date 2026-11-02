using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Princz.Outbox.Migrations
{
    /// <inheritdoc />
    public partial class RetentionIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_outbox_messages_dead_letters",
                schema: "outbox",
                table: "outbox_messages",
                columns: new[] { "failed_permanently_on_utc", "id" },
                filter: "failed_permanently_on_utc IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_outbox_messages_processed",
                schema: "outbox",
                table: "outbox_messages",
                column: "processed_on_utc",
                filter: "processed_on_utc IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_inbox_messages_processed",
                schema: "outbox",
                table: "inbox_messages",
                column: "processed_on_utc");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_outbox_messages_dead_letters",
                schema: "outbox",
                table: "outbox_messages");

            migrationBuilder.DropIndex(
                name: "IX_outbox_messages_processed",
                schema: "outbox",
                table: "outbox_messages");

            migrationBuilder.DropIndex(
                name: "IX_inbox_messages_processed",
                schema: "outbox",
                table: "inbox_messages");
        }
    }
}
