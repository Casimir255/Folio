using System.Security.Claims;
using System.Text.Json;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Folio.Web.Api;

/// <summary>Reading AI: the story so far, the glossary and "Who's this?", never past the reader's spot.</summary>
public static partial class JobEndpoints
{
    public record WhoIsRequest(string Name, string Href, int Offset, string? Quote);
    public static void MapStoryApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapApi("/api/books/{id:guid}");
        api.MapGet("/story", async (Guid id, string? href, ClaimsPrincipal user, ApplicationDbContext db, AiSettings ai, StoryService story, RecapService recaps, JobQueue queue, CancellationToken ct) =>
        {
            var userId = user.UserId();
            var book = await db.Books.FirstOrDefaultAsync(b => b.Id == id && (b.OwnerId == userId || b.Shared), ct);
            if (book is null) return Results.NotFound();
            if (string.IsNullOrWhiteSpace(href) || href.Length > 500) return Results.BadRequest(new { error = "Say where you are in the book." });
            var c = await ai.GetAsync();
            var ready = c.Has(AiFeature.Summaries) && File.Exists(c.ModelPath);
            var (parts, current, missing) = await story.StoryAsync(id, href, ct);
            var glossary = await story.GlossaryAsync(id, href, ct);
            var glossaryDone = await db.BookInsights.CountAsync(i => i.BookId == id && i.Kind == StoryService.GlossaryKind, ct);
            // Anything missing before the reader's spot gets made in the background.
            var working = false;
            if (ready && parts.Count > 0 && (missing > 0 || glossaryDone < parts.Count))
            {
                var job = await queue.EnqueueAsync(JobKinds.Summarize, id, input: JsonSerializer.Serialize(new { upTo = parts.Count - 1 }, Json), priority: JobQueue.Normal);
                working = job.Status is JobStatus.Queued or JobStatus.Running;
            }
            var progress = await db.Jobs.Where(j => j.Kind == JobKinds.Summarize && j.BookId == id && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running))
                .Select(j => new { j.Progress, j.Message }).FirstOrDefaultAsync(ct);
            return Results.Ok(new
            {
                ai = new { enabled = c.Has(AiFeature.Summaries), ready },
                current,
                parts = parts.Select(p => new { ordinal = p.Ordinal, title = p.Title, summary = p.Summary }),
                missing,
                working = working || progress is not null,
                progress = progress?.Progress, message = progress?.Message,
                glossary,
            });
        });
        api.MapPost("/whois", async (Guid id, WhoIsRequest body, ClaimsPrincipal user, ApplicationDbContext db, AiSettings ai, JobQueue queue) =>
        {
            var userId = user.UserId();
            var book = await db.Books.FirstOrDefaultAsync(b => b.Id == id && (b.OwnerId == userId || b.Shared));
            if (book is null) return Results.NotFound();
            var name = System.Text.RegularExpressions.Regex.Replace(body.Name ?? "", @"\s+", " ").Trim().Trim('“', '”', '"', '‘', '’', '\'', ',', '.', '!', '?', ':', ';');
            if (name.Length is < 2 or > 60) return Results.BadRequest(new { error = "Pick a name first." });
            if (string.IsNullOrWhiteSpace(body.Href) || body.Href.Length > 500 || body.Quote is { Length: > 500 }) return Results.BadRequest(new { error = "Say where you are in the book." });
            var config = await ai.GetAsync();
            if (!config.Enabled) return Results.Conflict(new { error = "AI features are off on this server. An admin can turn them on in Server admin.", setup = true });
            if (!config.Has(AiFeature.WhoIs)) return Results.Conflict(new { error = "“Who's this?” is switched off on this server. An admin can switch it on in Server admin.", setup = true });
            if (!File.Exists(config.ModelPath)) return Results.Conflict(new { error = "The AI model is still downloading, or hasn't been downloaded.", setup = true });
            var input = JsonSerializer.Serialize(new WhoIsJob.Input(name, body.Href.Split('#')[0], body.Offset / 500 * 500, body.Quote), Json);
            var key = JsonSerializer.Serialize(new { name, href = body.Href.Split('#')[0], offset = body.Offset / 500 * 500 }, Json)[..^1];
            var recent = await db.Jobs.Where(j => j.Kind == JobKinds.WhoIs && j.BookId == id && j.UserId == userId && j.Status == JobStatus.Done && j.Input!.StartsWith(key))
                .OrderByDescending(j => j.Id).FirstOrDefaultAsync();
            if (recent?.Result is { } cached) return Results.Ok(new { id = recent.Id, status = "done", result = JsonSerializer.Deserialize<WhoIsResult>(cached, Json) });
            var job = await queue.EnqueueAsync(JobKinds.WhoIs, id, userId, input, JobQueue.Urgent, dedupe: false);
            return Results.Accepted($"/api/jobs/{job.Id}", new { id = job.Id, status = job.Status.ToString().ToLowerInvariant() });
        });
    }
}
