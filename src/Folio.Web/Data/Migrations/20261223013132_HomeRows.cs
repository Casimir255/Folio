using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Folio.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class HomeRows : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "HomeJson",
                table: "UserPreferences",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "HomeJson",
                table: "UserPreferences");
        }
    }
}
