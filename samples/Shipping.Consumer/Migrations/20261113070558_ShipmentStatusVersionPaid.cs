using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Samples.Shipping.Consumer.Migrations
{
    /// <inheritdoc />
    public partial class ShipmentStatusVersionPaid : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "order_version",
                table: "shipments",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "paid_at",
                table: "shipments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "status",
                table: "shipments",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "order_version",
                table: "shipments");

            migrationBuilder.DropColumn(
                name: "paid_at",
                table: "shipments");

            migrationBuilder.DropColumn(
                name: "status",
                table: "shipments");
        }
    }
}
