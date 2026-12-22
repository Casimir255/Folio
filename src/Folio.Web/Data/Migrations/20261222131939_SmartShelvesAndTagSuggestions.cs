using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Folio.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class SmartShelvesAndTagSuggestions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RulesJson",
                table: "Shelves",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Excluded",
                table: "ShelfBooks",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "DismissedTags",
                columns: table => new
                {
                    BookId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 60, nullable: false, collation: "NOCASE")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DismissedTags", x => new { x.BookId, x.Name });
                    table.ForeignKey(
                        name: "FK_DismissedTags_Books_BookId",
                        column: x => x.BookId,
                        principalTable: "Books",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DismissedTags");

            migrationBuilder.DropColumn(
                name: "RulesJson",
                table: "Shelves");

            migrationBuilder.DropColumn(
                name: "Excluded",
                table: "ShelfBooks");
        }
    }
}
