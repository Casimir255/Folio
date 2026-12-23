using Folio.Web.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Folio.Web.Data.Migrations
{
    /// <summary>
    /// Which rows of the search index belong to which book. The index itself (BookText, FTS5) can only find a
    /// book's rows by reading every row, so removing or re-reading one book got slower as the library grew.
    /// Plain SQL, like BookText: the model doesn't change.
    /// </summary>
    [DbContext(typeof(ApplicationDbContext))]
    [Migration("20261223012500_BookTextRows")]
    public partial class BookTextRows : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                CREATE TABLE BookTextRows (RowId INTEGER PRIMARY KEY, BookId TEXT NOT NULL);
                INSERT INTO BookTextRows (RowId, BookId) SELECT rowid, BookId FROM BookText;
                CREATE INDEX IX_BookTextRows_BookId ON BookTextRows (BookId);
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TABLE IF EXISTS BookTextRows;");
        }
    }
}
