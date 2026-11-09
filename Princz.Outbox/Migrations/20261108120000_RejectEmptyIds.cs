using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Princz.Outbox.Migrations
{
    /// <inheritdoc />
    public partial class RejectEmptyIds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddCheckConstraint(
                name: "CK_outbox_messages_id_not_empty",
                schema: "outbox",
                table: "outbox_messages",
                sql: "id <> '00000000-0000-0000-0000-000000000000'");

            migrationBuilder.AddCheckConstraint(
                name: "CK_inbox_messages_message_id_not_empty",
                schema: "outbox",
                table: "inbox_messages",
                sql: "message_id <> '00000000-0000-0000-0000-000000000000'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_outbox_messages_id_not_empty",
                schema: "outbox",
                table: "outbox_messages");

            migrationBuilder.DropCheckConstraint(
                name: "CK_inbox_messages_message_id_not_empty",
                schema: "outbox",
                table: "inbox_messages");
        }
    }
}
