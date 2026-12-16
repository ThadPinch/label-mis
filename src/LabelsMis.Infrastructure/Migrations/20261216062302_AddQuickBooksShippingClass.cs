using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LabelsMis.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddQuickBooksShippingClass : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ShippingClass",
                schema: "public",
                table: "QuickBooksSettings",
                type: "character varying(100)",
                maxLength: 100,
                nullable: false,
                defaultValue: "Shipping");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ShippingClass",
                schema: "public",
                table: "QuickBooksSettings");
        }
    }
}
