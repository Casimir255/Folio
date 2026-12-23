using System.Data.Common;
using System.Net;
using System.Text;
using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Services;

public record SearchHit(Guid BookId, string Chapter, string Href, string SnippetHtml);

/// <summary>Full-text search over the text of every book, using SQLite FTS5.</summary>
public class SearchIndex(ApplicationDbContext db, FormatRegistry formats, BookStorage storage)
{
    private const int MaxChars = 200_000; // per section; keeps very long chapters from bloating the index

    /// <summary>
    /// SQL that picks one book's rows of BookText (the book's id is $id). BookTextRows says which rows those are;
    /// asking BookText itself "WHERE BookId = ..." reads the text of the whole library.
    /// </summary>
    public const string RowsOfBook = "BookText.rowid IN (SELECT RowId FROM BookTextRows WHERE BookId = $id)";

    public async Task IndexAsync(Book book, CancellationToken ct = default)
    {
        var handler = formats.For(book.Format);
        var path = storage.BookPath(book.Id, book.Format);

        var conn = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var tx = await conn.BeginTransactionAsync(ct);
            await RemoveRowsAsync(conn, tx, book.Id);

            await foreach (var section in handler.ReadTextAsync(path).WithCancellation(ct))
            {
                var text = section.Text.Length > MaxChars ? section.Text[..MaxChars] : section.Text;
                await Exec(conn, tx,
                    "INSERT INTO BookText (Content, Chapter, Href, BookId, OwnerId) VALUES ($c, $ch, $h, $id, $o)",
                    ("$c", text), ("$ch", section.Chapter), ("$h", section.Href), ("$id", book.Id.ToString()), ("$o", book.OwnerId));
                await Exec(conn, tx, "INSERT INTO BookTextRows (RowId, BookId) VALUES (last_insert_rowid(), $id)", ("$id", book.Id.ToString()));
            }
            await tx.CommitAsync(ct);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }

        book.IndexedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task RemoveAsync(Guid bookId)
    {
        var conn = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var tx = await conn.BeginTransactionAsync();
            await RemoveRowsAsync(conn, tx, bookId);
            await tx.CommitAsync();
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static async Task RemoveRowsAsync(DbConnection conn, DbTransaction tx, Guid bookId)
    {
        await Exec(conn, tx, $"DELETE FROM BookText WHERE {RowsOfBook}", ("$id", bookId.ToString()));
        await Exec(conn, tx, "DELETE FROM BookTextRows WHERE BookId = $id", ("$id", bookId.ToString()));
    }

    public async Task<List<SearchHit>> SearchAsync(string ownerId, string query, int limit = 60, Guid? bookId = null)
    {
        var match = ToMatchExpression(query);
        if (match is null) return [];

        var conn = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT BookText.BookId, BookText.Chapter, BookText.Href, snippet(BookText, 0, char(2), char(3), '…', 24)
                FROM BookText
                JOIN Books ON Books.Id = upper(BookText.BookId)
                WHERE BookText MATCH $q AND (Books.OwnerId = $o OR Books.Shared = 1) AND ($id IS NULL OR {RowsOfBook})
                ORDER BY rank
                LIMIT $limit
                """;
            Add(cmd, "$q", match);
            Add(cmd, "$o", ownerId);
            Add(cmd, "$id", bookId?.ToString());
            Add(cmd, "$limit", limit);

            var hits = new List<SearchHit>();
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var snippet = WebUtility.HtmlEncode(reader.GetString(3)).Replace("\u0002", "<mark>").Replace("\u0003", "</mark>");
                hits.Add(new SearchHit(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2), snippet));
            }
            return hits;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>
    /// Turns what the user typed into a safe FTS5 query: every word must appear, the last word can be a prefix,
    /// and text in double quotes is matched as a phrase.
    /// </summary>
    public static string? ToMatchExpression(string input)
    {
        var parts = new List<string>();
        var phrases = input.Split('"');
        for (var i = 0; i < phrases.Length; i++)
        {
            var words = phrases[i].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Select(w => new string(w.Where(c => char.IsLetterOrDigit(c) || c == '\'' || c == '-').ToArray()).Trim('-', '\''))
                .Where(w => w.Length > 0)
                .ToList();
            if (words.Count == 0) continue;
            if (i % 2 == 1)
                parts.Add("\"" + string.Join(' ', words) + "\"");
            else
                parts.AddRange(words.Select(w => "\"" + w + "\""));
        }
        if (parts.Count == 0) return null;
        if (!input.TrimEnd().EndsWith('"') && parts[^1].Length >= 5) parts[^1] += "*";
        return string.Join(' ', parts);
    }

    private static async Task Exec(DbConnection conn, DbTransaction tx, string sql, params (string, object?)[] args)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args) Add(cmd, name, value);
        await cmd.ExecuteNonQueryAsync();
    }

    private static void Add(DbCommand cmd, string name, object? value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }
}
