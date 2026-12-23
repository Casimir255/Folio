using System.Security.Claims;
using System.Text.Json;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Folio.Web.Api;

/// <summary>Listening AI: speakers, moods, character voices, pronunciations (one shared result per book).</summary>
public static partial class JobEndpoints
{
    public static void MapListenAiApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapApi("/api/books/{id:guid}/listen-ai");
        api.MapGet("/", async (Guid id, ClaimsPrincipal user, ApplicationDbContext db, AiSettings ai, ListenAiService listen, CancellationToken ct) =>
        {
            var userId = user.UserId();
            if (!await db.Books.AnyAsync(b => b.Id == id && (b.OwnerId == userId || b.Shared), ct)) return Results.NotFound();
            var c = await ai.GetAsync();
            var job = await db.Jobs.Where(j => (j.Kind == JobKinds.Prepare || j.Kind == JobKinds.ListenAi) && j.BookId == id).OrderByDescending(j => j.Id).FirstOrDefaultAsync(ct);
            return Results.Ok(new
            {
                // Preparing a book needs speakers switched on, so that is what readers are told about.
                ai = new
                {
                    enabled = c.Has(AiFeature.Speakers), ready = c.Has(AiFeature.Speakers) && File.Exists(c.ModelPath), moods = !c.Off.Contains(AiFeature.Moods),
                    summaries = c.Has(AiFeature.Summaries), speakerPicks = c.UsePicks && SpeechAsk.CanAsk(c.ModelName),
                },
                job = job is null ? null : new { id = job.Id, status = job.Status.ToString().ToLowerInvariant(), progress = job.Progress, message = job.Message, error = job.Error, result = job.Result },
                result = await listen.ResultsAsync(id, ct),
            });
        });
        // Who says each line by the clues in the text (no AI needed): quote key → [speaker, tone, how]. The reader prefers
        // these to its own simpler copy of the rules, since the server sees the whole book (surnames, etc.).
        // The reader's own corrections count as facts: the lines around a corrected one are placed again by it. GET goes
        // by the corrections saved with the reader's cast; POST { fixes } by the ones sent, right after a new one is made.
        async Task<IResult> SpeakersAsync(Guid id, Dictionary<string, string>? sent, ClaimsPrincipal user, ApplicationDbContext db, BookStorage storage,
            IMemoryCache cache, AiSettings ai, JobQueue queue, CancellationToken ct)
        {
            var userId = user.UserId();
            var book = await db.Books.AsNoTracking().FirstOrDefaultAsync(b => b.Id == id && (b.OwnerId == userId || b.Shared), ct);
            if (book is null) return Results.NotFound();
            if (book.Format != BookFormat.Epub) return Results.Ok(new { lines = new Dictionary<string, string[]>(), context = new Dictionary<string, string[]>(), people = Array.Empty<object>() });
            var path = storage.BookPath(book.Id, book.Format);
            // With AI on, the name finder reads the book once in the background; until then the rules guess names.
            var (names, at) = await FindNamesJob.LoadAsync(db, id, ct);
            var config = await ai.GetAsync();
            if (names is null && config.Has(AiFeature.Names)) await queue.EnqueueAsync(JobKinds.FindNames, id, priority: JobQueue.Low);
            // Where an admin lets the local model's picks count and it has been asked about the unsure lines, they are
            // weighed in with the other clues.
            var (picks, stamp) = await ListenAiService.LoadPicksAsync(db, id, config, ct);
            var key = $"speakers:{id}:{File.GetLastWriteTimeUtc(path).Ticks}:{at.Ticks}:{SpeechRules.Version}:{config.SureEnough}:{stamp}";
            var study = await cache.GetOrCreateAsync(key, async e =>
            {
                e.SlidingExpiration = TimeSpan.FromMinutes(30);
                return await SpeechRules.StudyBookAsync(path, names, ct, picks, config.SureEnough);
            });
            var fixes = sent ?? Fixes(await db.BookCasts.AsNoTracking().Where(c => c.UserId == userId && c.BookId == id).Select(c => c.Json).FirstOrDefaultAsync(ct));
            // Only the chapters a correction touches are worked out again, and the answer is kept until the corrections change.
            var found = fixes.Count == 0 ? study!.Speakers : cache.GetOrCreate($"{key}:{userId}:{FixesStamp(fixes)}", e =>
            {
                e.SlidingExpiration = TimeSpan.FromMinutes(30);
                return study!.With(fixes);
            })!;
            return Results.Ok(new { lines = found.Lines, context = found.Context, people = found.People.Select(p => new { name = p.Name, lines = p.Lines, gender = p.Gender }) });
        }
        var speakers = app.MapApi("/api/books/{id:guid}/speakers");
        speakers.MapGet("/", (Guid id, ClaimsPrincipal user, ApplicationDbContext db, BookStorage storage, IMemoryCache cache, AiSettings ai, JobQueue queue, CancellationToken ct) =>
            SpeakersAsync(id, null, user, db, storage, cache, ai, queue, ct));
        speakers.MapPost("/", (Guid id, SpeakerFixes body, ClaimsPrincipal user, ApplicationDbContext db, BookStorage storage, IMemoryCache cache, AiSettings ai, JobQueue queue, CancellationToken ct) =>
            body.Fixes is { Count: <= 5000 } fixes && fixes.All(f => f.Key.Length <= 200 && f.Value is { Length: <= 120 })
                ? SpeakersAsync(id, fixes, user, db, storage, cache, ai, queue, ct)
                : Task.FromResult(Results.BadRequest(new { error = "Send the corrections as { fixes: { key: name } }." })));
        // Start over on this book's characters and speakers. ?keep=false also drops your own voice picks and fixes.
        // What the server found is shared by everyone who reads the book, so only its owner or an admin clears that.
        api.MapPost("/reset", async (Guid id, bool? keep, ClaimsPrincipal user, ApplicationDbContext db, AiSettings ai, JobQueue queue) =>
        {
            var userId = user.UserId();
            var book = await db.Books.FirstOrDefaultAsync(b => b.Id == id && (b.OwnerId == userId || b.Shared));
            if (book is null) return Results.NotFound();
            if (book.OwnerId == userId || user.IsInRole(Roles.Admin))
            {
                await db.BookInsights.Where(i => i.BookId == id && SpeakerKinds.Contains(i.Kind)).ExecuteDeleteAsync();
                await db.Jobs.Where(j => j.BookId == id && (j.Kind == JobKinds.FindNames || j.Kind == JobKinds.ListenAi || j.Kind == JobKinds.Prepare) && j.Status == JobStatus.Done).ExecuteDeleteAsync();
                if ((await ai.GetAsync()).Has(AiFeature.Names) && book.Format == BookFormat.Epub) await queue.EnqueueAsync(JobKinds.FindNames, id, priority: JobQueue.Normal);
            }
            var cast = await db.BookCasts.FirstOrDefaultAsync(c => c.UserId == userId && c.BookId == id);
            if (cast is not null) { cast.Json = ListenAiService.ForgetFound(cast.Json, keep != false); cast.UpdatedAt = DateTimeOffset.UtcNow; await db.SaveChangesAsync(); }
            return Results.NoContent();
        });
        // Gets the whole book ready in one job (see PrepareJob), starting at ?href=, the chapter the reader is in.
        api.MapPost("/", async (Guid id, string? href, ClaimsPrincipal user, ApplicationDbContext db, AiSettings ai, JobQueue queue) =>
        {
            var userId = user.UserId();
            var book = await db.Books.FirstOrDefaultAsync(b => b.Id == id && (b.OwnerId == userId || b.Shared));
            if (book is null) return Results.NotFound();
            if (book.Format != BookFormat.Epub) return Results.BadRequest(new { error = "Speaker detection works with EPUB books." });
            var config = await ai.GetAsync();
            if (!config.Enabled) return Results.Conflict(new { error = "AI features are off on this server. An admin can turn them on in Server admin.", setup = true });
            if (!config.Has(AiFeature.Speakers)) return Results.Conflict(new { error = "Finding speakers is switched off on this server. An admin can switch it on in Server admin.", setup = true });
            if (!File.Exists(config.ModelPath)) return Results.Conflict(new { error = "The AI model is still downloading, or hasn't been downloaded. Check Server admin → Background jobs.", setup = true });
            // One at a time for a book, wherever its readers are; someone asking moves a waiting one up.
            var job = await db.Jobs.FirstOrDefaultAsync(j => j.Kind == JobKinds.Prepare && j.BookId == id && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running));
            if (job is { Priority: > JobQueue.Normal }) { job.Priority = JobQueue.Normal; await db.SaveChangesAsync(); }
            job ??= await queue.EnqueueAsync(JobKinds.Prepare, id, userId, href is { Length: > 0 and <= 500 } ? JsonSerializer.Serialize(new PrepareJob.Input(href), Json) : null, JobQueue.Normal, dedupe: false);
            return Results.Accepted($"/api/books/{id}/listen-ai", new { id = job.Id, status = job.Status.ToString().ToLowerInvariant() });
        });
    }

    public record SpeakerFixes(Dictionary<string, string>? Fixes);

    /// <summary>The corrections in a reader's saved cast: quote key → name.</summary>
    private static Dictionary<string, string> Fixes(string? castJson)
    {
        var fixes = new Dictionary<string, string>();
        if (castJson is null) return fixes;
        try
        {
            using var doc = JsonDocument.Parse(castJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("fixes", out var saved) && saved.ValueKind == JsonValueKind.Object)
                foreach (var f in saved.EnumerateObject())
                    if (f.Value.ValueKind == JsonValueKind.String) fixes[f.Name] = f.Value.GetString()!;
        }
        catch (JsonException) { }
        return fixes;
    }

    private static string FixesStamp(Dictionary<string, string> fixes) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            string.Join('\n', fixes.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => f.Key + "\t" + f.Value)))), 0, 12);

    private static readonly string[] SpeakerKinds =
        [ListenAiService.SpeakersKind, ListenAiService.PicksKind, ListenAiService.CharactersKind, ListenAiService.PronounceKind, FindNamesJob.Kind_];
}
