using System.Security.Claims;
using System.Text.Json;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Folio.Web.Api;

/// <summary>Library AI: search by meaning and "More like this" (small local embedding model).</summary>
public static partial class JobEndpoints
{
    public record MeaningResult(BookDto Book, double Score, string? Snippet, string? Href, string? Chapter);

    /// <summary>Books (and the passage inside each) closest in meaning to a query. Books without vectors yet are queued.</summary>
    public static async Task<(bool Ready, int Missing, List<MeaningResult> Results)> MeaningSearchAsync(string userId, string q, int take,
        AiSettings ai, ITextEmbedder embedder, VectorIndex index, Library library, JobQueue queue, CancellationToken ct)
    {
        var c = await ai.GetAsync();
        if (!c.EmbedReady || string.IsNullOrWhiteSpace(q)) return (c.EmbedReady, 0, []);
        // Which books may be found is a list of ids; only the books that are found get loaded.
        var allowed = await library.VisibleIdsAsync(userId, except: BookFormat.Cbz, ct);
        var have = await index.EmbeddedAsync(c.EmbedModelName, ct);
        var missing = allowed.Where(id => !have.Contains(id)).ToList();
        foreach (var id in missing.Take(200)) await queue.EnqueueAsync(JobKinds.Embed, id, priority: JobQueue.Low);
        var vector = await embedder.EmbedAsync(q.Length > 500 ? q[..500] : q, true, ct);
        var hits = await index.SearchAsync(c.EmbedModelName, vector, allowed, take, ct);
        var books = (await library.ByIdsAsync(userId, [.. hits.Select(h => h.BookId)])).ToDictionary(b => b.Id);
        return (true, missing.Count, hits.Where(h => books.ContainsKey(h.BookId)).Select(h => new MeaningResult(books[h.BookId], Math.Round(h.Score, 3), h.Snippet, h.Href, h.Chapter)).ToList());
    }

    public static void MapLibraryAiApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapApi("/api");
        api.MapGet("/search/meaning", async (string? q, int? take, ClaimsPrincipal user, AiSettings ai, ITextEmbedder embedder, VectorIndex index, Library library, JobQueue queue, CancellationToken ct) =>
        {
            if (q is { Length: > 500 }) return Results.BadRequest(new { error = "That's a long search. Try a sentence or two." });
            var (ready, missing, results) = await MeaningSearchAsync(user.UserId(), q ?? "", Math.Clamp(take ?? 20, 1, 50), ai, embedder, index, library, queue, ct);
            return Results.Ok(new { ready, missing, results });
        });
        api.MapGet("/books/{id:guid}/similar", async (Guid id, int? take, ClaimsPrincipal user, AiSettings ai, VectorIndex index, Library library, JobQueue queue, CancellationToken ct) =>
        {
            var allowed = await library.VisibleIdsAsync(user.UserId(), ct: ct);
            if (!allowed.Contains(id)) return Results.NotFound();
            var c = await ai.GetAsync();
            if (!c.EmbedReady) return Results.Ok(new { ready = false, results = Array.Empty<object>() });
            if (!(await index.EmbeddedAsync(c.EmbedModelName, ct)).Contains(id))
            {
                await queue.EnqueueAsync(JobKinds.Embed, id, priority: JobQueue.Normal);
                return Results.Ok(new { ready = true, pending = true, results = Array.Empty<object>() });
            }
            var similar = await index.SimilarAsync(c.EmbedModelName, id, allowed, Math.Clamp(take ?? 8, 1, 30), ct);
            var books = (await library.ByIdsAsync(user.UserId(), [.. similar.Select(s => s.BookId)])).ToDictionary(b => b.Id);
            return Results.Ok(new { ready = true, pending = false, results = similar.Where(s => books.ContainsKey(s.BookId)).Select(s => new { book = books[s.BookId], score = Math.Round(s.Score, 3) }) });
        });
    }
}
