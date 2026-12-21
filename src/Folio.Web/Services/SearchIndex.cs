using System.Data.Common;
using System.Net;
using System.Text;
using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Services;

public record SearchHit(Guid BookId, string Chapter, string Href, string SnippetHtml);

/// <summary>Full-text search over the text of every book, using SQLite FTS5.</summary>
public class SearchIndex(ApplicationDbContext db, FormatRegistry formats, BookStorage storage, ILogger<SearchIndex> logger)
{
    private const int MaxChars = 200_000; // per section; keeps very long chapters from bloating the index

    public async Task IndexAsync(Book book, CancellationToken ct = default)
    {
        var handler = formats.For(book.Format);
        var path = storage.BookPath(book.Id, book.Format);

        var conn = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var tx = await conn.BeginTransactionAsync(ct);
            await Exec(conn, tx, "DELETE FROM BookText WHERE BookId = $id", ("$id", book.Id.ToString()));

            await foreach (var section in handler.ReadTextAsync(path).WithCancellation(ct))
            {
                var text = section.Text.Length > MaxChars ? section.Text[..MaxChars] : section.Text;
                await Exec(conn, tx,
                    "INSERT INTO BookText (Content, Chapter, Href, BookId, OwnerId) VALUES ($c, $ch, $h, $id, $o)",
                    ("$c", text), ("$ch", section.Chapter), ("$h", section.Href), ("$id", book.Id.ToString()), ("$o", book.OwnerId));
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
        await db.Database.ExecuteSqlAsync($"DELETE FROM BookText WHERE BookId = {bookId.ToString()}");
    }

    /// <summary>Indexes books that were added before search existed, or whose indexing failed.</summary>
    public async Task<int> IndexPendingAsync(CancellationToken ct)
    {
        var pending = await db.Books.Where(b => b.IndexedAt == null).OrderBy(b => b.AddedAt).Take(20).ToListAsync(ct);
        foreach (var book in pending)
        {
            try
            {
                await IndexAsync(book, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not index {Book}", book.Id);
                book.IndexedAt = DateTimeOffset.UtcNow; // don't retry forever
                await db.SaveChangesAsync(ct);
            }
        }
        return pending.Count;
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
            cmd.CommandText = """
                SELECT BookText.BookId, BookText.Chapter, BookText.Href, snippet(BookText, 0, char(2), char(3), '…', 24)
                FROM BookText
                JOIN Books ON Books.Id = upper(BookText.BookId)
                WHERE BookText MATCH $q AND (Books.OwnerId = $o OR Books.Shared = 1) AND ($b IS NULL OR BookText.BookId = $b)
                ORDER BY rank
                LIMIT $limit
                """;
            Add(cmd, "$q", match);
            Add(cmd, "$o", ownerId);
            Add(cmd, "$b", bookId?.ToString());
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

/// <summary>Indexes older books in the background after startup.</summary>
public class SearchBackfillService(IServiceScopeFactory scopes, ILogger<SearchBackfillService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var index = scope.ServiceProvider.GetRequiredService<SearchIndex>();
                if (await index.IndexPendingAsync(stoppingToken) == 0) return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Search backfill failed");
                return;
            }
        }
    }
}
