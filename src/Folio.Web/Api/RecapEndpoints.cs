using System.Security.Claims;
using System.Text.Json;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Folio.Web.Api;

public record RecapRequest(string Href, int Offset, string? Quote, bool Refresh = false);

/// <summary>What a reader can ask for: how a job of theirs is doing, whether AI is on, and "Previously on…".</summary>
public static partial class JobEndpoints
{
    private static void MapRecapApi(RouteGroupBuilder api)
    {
        api.MapGet("/jobs/{id:long}", async (long id, ClaimsPrincipal user, ApplicationDbContext db) =>
        {
            var job = await db.Jobs.FirstOrDefaultAsync(j => j.Id == id && j.UserId == user.UserId());
            if (job is null) return Results.NotFound();
            object? result = job.Result is not { } r ? null
                : job.Kind == JobKinds.Recap ? JsonSerializer.Deserialize<RecapResult>(r, Json)
                : job.Kind == JobKinds.WhoIs ? JsonSerializer.Deserialize<WhoIsResult>(r, Json) : null;
            return Results.Ok(new { id = job.Id, status = job.Status.ToString().ToLowerInvariant(), progress = job.Progress, message = job.Message, error = job.Error, result });
        });

        api.MapGet("/ai", async (AiSettings ai) =>
        {
            var c = await ai.GetAsync();
            return Results.Ok(new
            {
                enabled = c.Enabled, ready = c.Enabled && File.Exists(c.ModelPath),
                features = new { recaps = c.Has(AiFeature.Recaps), story = c.Has(AiFeature.Summaries), whoIs = c.Has(AiFeature.WhoIs), moods = !c.Off.Contains(AiFeature.Moods) },
            });
        });

        // Ask for a recap: answers at once from a recent one for the same spot, or queues the work and gives a job to watch.
        api.MapPost("/books/{id:guid}/recap", async (Guid id, RecapRequest body, ClaimsPrincipal user, ApplicationDbContext db, AiSettings ai, JobQueue queue) =>
        {
            var userId = user.UserId();
            var book = await db.Books.FirstOrDefaultAsync(b => b.Id == id && (b.OwnerId == userId || b.Shared));
            if (book is null) return Results.NotFound();
            if (book.Format == BookFormat.Cbz) return Results.BadRequest(new { error = "Comics have no text to recap." });
            if (string.IsNullOrWhiteSpace(body.Href) || body.Href.Length > 500 || body.Quote is { Length: > 500 })
                return Results.BadRequest(new { error = "Say where you are in the book." });
            var config = await ai.GetAsync();
            if (!config.Enabled) return Results.Conflict(new { error = "AI features are off on this server. An admin can turn them on in Server admin.", setup = true });
            if (!config.Has(AiFeature.Recaps)) return Results.Conflict(new { error = "“Previously on…” is switched off on this server. An admin can switch it on in Server admin.", setup = true });
            if (!File.Exists(config.ModelPath)) return Results.Conflict(new { error = "The AI model is still downloading, or hasn't been downloaded. Check Server admin → Background jobs.", setup = true });

            // The spot, rounded so tiny moves reuse the same recap.
            var spot = new ReaderSpot(body.Href.Split('#')[0], body.Offset / 500 * 500, body.Quote);
            // The model is part of the key, so switching models doesn't serve an old model's recap.
            var input = JsonSerializer.Serialize(new { spot.Href, spot.Offset, Model = config.ModelName }, Json);
            if (!body.Refresh)
            {
                var prefix = input[..^1];
                var recent = await db.Jobs.Where(j => j.Kind == JobKinds.Recap && j.BookId == id && j.UserId == userId && j.Status == JobStatus.Done && j.Input!.StartsWith(prefix))
                    .OrderByDescending(j => j.Id).FirstOrDefaultAsync();
                if (recent?.Result is { } cached)
                    return Results.Ok(new { id = recent.Id, status = "done", progress = 1.0, result = JsonSerializer.Deserialize<RecapResult>(cached, Json) });
            }
            var full = JsonSerializer.Serialize(new { spot.Href, spot.Offset, Model = config.ModelName, spot.Quote }, Json);
            var job = await queue.EnqueueAsync(JobKinds.Recap, id, userId, full, JobQueue.Urgent);
            return Results.Accepted($"/api/jobs/{job.Id}", new { id = job.Id, status = job.Status.ToString().ToLowerInvariant(), progress = job.Progress });
        });
    }
}
