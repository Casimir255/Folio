using System.Security.Claims;
using Folio.Web.Services;

namespace Folio.Web.Api;

public record SearchResultBook(BookDto Book, IReadOnlyList<SearchHit> Hits);
public record DismissInput(string Key);
/// <summary>The answer to one suggested tag: books to give it to, and books it doesn't suit.</summary>
public record TagAnswer(string? Name, List<Guid>? Add, List<Guid>? Dismiss);
public record MergeInput(Guid KeepId, List<Guid> MergeIds);

public static class LibraryEndpoints
{
    public static void MapLibraryApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapApi("/api");

        api.MapGet("/search", async (string q, ClaimsPrincipal user, SearchIndex index, Library library) =>
            Results.Ok(await FullTextAsync(user.UserId(), q, index, library)));

        api.MapGet("/export.zip", async (ClaimsPrincipal user, LibraryExporter exporter) =>
            Results.File(await exporter.ExportAsync(user.UserId(), user.Identity?.Name ?? ""), "application/zip",
                $"folio-library-{DateTime.UtcNow:yyyy-MM-dd}.zip"));

        api.MapPost("/books/bulk", async (BulkAction body, ClaimsPrincipal user, LibraryTools tools) =>
            Results.Ok(await tools.BulkAsync(user.UserId(), body)));
        api.MapGet("/duplicates", async (ClaimsPrincipal user, LibraryTools tools) => Results.Ok(await tools.DuplicatesAsync(user.UserId())));
        api.MapPost("/duplicates/dismiss", async (DismissInput body, ClaimsPrincipal user, LibraryTools tools) =>
        {
            await tools.DismissAsync(user.UserId(), body.Key);
            return Results.NoContent();
        });
        api.MapPost("/duplicates/merge", async (MergeInput body, ClaimsPrincipal user, LibraryTools tools) =>
            await tools.MergeAsync(user.UserId(), body.KeepId, body.MergeIds) ? Results.NoContent() : Results.NotFound());

        api.MapGet("/tags/suggestions", async (ClaimsPrincipal user, TagSuggester tags, CancellationToken ct) =>
        {
            var s = await tags.SuggestAsync(user.UserId(), ct: ct);
            return Results.Ok(new
            {
                s.Ready, s.Waiting,
                tags = s.ByBook.SelectMany(b => b.Value.Select(t => (Tag: t, Book: b.Key))).GroupBy(x => x.Tag.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new { name = g.Key, yours = g.Any(x => x.Tag.Yours), bookIds = g.Select(x => x.Book).ToList() }).OrderByDescending(g => g.bookIds.Count),
            });
        });
        api.MapPost("/tags/suggestions", async (TagAnswer body, ClaimsPrincipal user, TagSuggester tags) =>
        {
            if (Text.Truncate(Text.Clean(body.Name), 60) is not { } name) return Results.BadRequest(new { error = "Which tag?" });
            return Results.Ok(new { tagged = await tags.AnswerAsync(user.UserId(), name, body.Add ?? [], body.Dismiss ?? []) });
        });
        api.MapGet("/books/{id:guid}/tag-suggestions", async (Guid id, ClaimsPrincipal user, TagSuggester tags, Library library, CancellationToken ct) =>
        {
            // Tags belong to the book's owner.
            if (await library.GetAsync(user.UserId(), id) is not { Mine: true }) return Results.NotFound();
            var s = await tags.SuggestAsync(user.UserId(), id, ct);
            return Results.Ok(new { s.Ready, pending = s.Waiting > 0, suggestions = s.ByBook.GetValueOrDefault(id) ?? [] });
        });

        api.MapGet("/tags", async (ClaimsPrincipal user, Library library) =>
            Results.Ok((await library.TagsAsync(user.UserId())).Select(t => new { name = t.Name, count = t.Count })));

        api.MapGet("/metadata/search", async (string? title, string? author, string? isbn, OpenLibraryClient client, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await client.SearchAsync(title, author, isbn, ct));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return Results.Problem("Open Library didn't answer. Try again in a minute.", statusCode: StatusCodes.Status502BadGateway);
            }
        });

        api.MapGet("/dictionary/{word}", async (string word, DictionaryClient dictionary, CancellationToken ct) =>
        {
            if (!DictionaryClient.IsValidWord(word)) return Results.BadRequest(new { error = "Pick a single word." });
            try
            {
                return await dictionary.LookupAsync(word, ct) is { } entry ? Results.Ok(entry) : Results.NotFound(new { error = "No definition found." });
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return Results.Problem("The dictionary didn't answer. Try again in a minute.", statusCode: StatusCodes.Status502BadGateway);
            }
        });
    }

    /// <summary>Books with the words in their text, best first. Pass the library when the page has it loaded already.</summary>
    public static async Task<List<SearchResultBook>> FullTextAsync(string userId, string q, SearchIndex index, Library library, IReadOnlyCollection<BookDto>? all = null)
    {
        var hits = await index.SearchAsync(userId, q, 200);
        if (hits.Count == 0) return [];
        // Only the books that were found are loaded.
        var books = (all ?? await library.ByIdsAsync(userId, [.. hits.Select(h => h.BookId).Distinct()])).ToDictionary(b => b.Id);
        return hits.GroupBy(h => h.BookId)
            .Where(g => books.ContainsKey(g.Key))
            .Select(g => new SearchResultBook(books[g.Key], g.Take(5).ToList()))
            .ToList();
    }
}
