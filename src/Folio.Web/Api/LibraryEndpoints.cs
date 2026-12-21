using System.Security.Claims;
using Folio.Web.Services;

namespace Folio.Web.Api;

public record SearchResultBook(BookDto Book, IReadOnlyList<SearchHit> Hits);
public record DismissInput(string Key);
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

    public static async Task<List<SearchResultBook>> FullTextAsync(string userId, string q, SearchIndex index, Library library)
    {
        var hits = await index.SearchAsync(userId, q, 200);
        if (hits.Count == 0) return [];
        var books = (await library.ListAsync(userId)).ToDictionary(b => b.Id);
        return hits.GroupBy(h => h.BookId)
            .Where(g => books.ContainsKey(g.Key))
            .Select(g => new SearchResultBook(books[g.Key], g.Take(5).ToList()))
            .ToList();
    }
}
