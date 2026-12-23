using System.Security.Claims;
using System.Text.Json;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Folio.Web.Api;

public record JobDto(long Id, string Kind, string Title, Guid? BookId, string? BookTitle, string Status, double Progress,
    string? Message, string? Error, int Attempts, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt);

/// <summary>
/// The background job queue, for admins. The other endpoints that start or follow jobs are in this class too, one
/// file for each: AiSettingsEndpoints, RecapEndpoints, StoryEndpoints, MeaningEndpoints, ListenAiEndpoints.
/// </summary>
public static partial class JobEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void MapJobApi(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin")
            .RequireAuthorization(AuthSetup.AdminPolicy)
            .AddEndpointFilter<CookieAntiforgeryFilter>()
            .DisableAntiforgery();

        MapAdminJobs(admin);
        MapAdminAi(admin);
        MapRecapApi(app.MapApi("/api"));
    }

    private static void MapAdminJobs(RouteGroupBuilder admin)
    {
        admin.MapGet("/jobs", async (ApplicationDbContext db, JobRunner runner, AiSchedule schedule, string? status, int? take) =>
        {
            var q = db.Jobs.AsQueryable();
            if (Enum.TryParse<JobStatus>(status, true, out var s)) q = q.Where(j => j.Status == s);
            var jobs = await q.OrderBy(j => j.Status == JobStatus.Running ? 0 : j.Status == JobStatus.Queued ? 1 : 2)
                .ThenBy(j => j.Status == JobStatus.Queued ? j.Priority : 0)
                .ThenByDescending(j => j.Status == JobStatus.Queued ? -j.Id : j.Id)
                .Take(Math.Clamp(take ?? 200, 1, 500)).ToListAsync();
            var bookIds = jobs.Where(j => j.BookId != null).Select(j => j.BookId!.Value).Distinct().ToList();
            var titles = await db.Books.Where(b => bookIds.Contains(b.Id)).ToDictionaryAsync(b => b.Id, b => b.Title);
            var counts = await db.Jobs.GroupBy(j => j.Status).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
            return Results.Ok(new
            {
                paused = runner.Paused,
                held = await schedule.HeldAsync(),
                counts = Enum.GetValues<JobStatus>().ToDictionary(x => x.ToString().ToLowerInvariant(), x => counts.FirstOrDefault(c => c.Key == x)?.Count ?? 0),
                jobs = jobs.Select(j => ToDto(j, j.BookId is { } b ? titles.GetValueOrDefault(b) : null)),
            });
        });
        admin.MapPost("/jobs/pause", async (JobRunner runner) => { await runner.SetPausedAsync(true); return Results.NoContent(); });
        admin.MapPost("/jobs/resume", async (JobRunner runner) => { await runner.SetPausedAsync(false); return Results.NoContent(); });
        admin.MapPost("/jobs/{id:long}/cancel", async (long id, ApplicationDbContext db, JobRunner runner) =>
        {
            var job = await db.Jobs.FindAsync(id);
            if (job is null) return Results.NotFound();
            if (job.Status == JobStatus.Running) { runner.Cancel(id); return Results.Accepted(); }
            if (job.Status != JobStatus.Queued) return Results.Conflict(new { error = "That job has already finished." });
            job.Status = JobStatus.Canceled; job.FinishedAt = DateTimeOffset.UtcNow; job.Error = "Canceled.";
            await db.SaveChangesAsync();
            return Results.NoContent();
        });
        // Go ahead now: next in line, whatever the AI hours are.
        admin.MapPost("/jobs/{id:long}/run-now", async (long id, ApplicationDbContext db, JobRunner runner) =>
        {
            var moved = await db.Jobs.Where(j => j.Id == id && j.Status == JobStatus.Queued && j.Priority > JobQueue.RunNow)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.Priority, JobQueue.RunNow).SetProperty(j => j.Message, (string?)null));
            if (moved == 0 && !await db.Jobs.AnyAsync(j => j.Id == id)) return Results.NotFound();
            runner.Wake();
            return Results.NoContent();
        });
        admin.MapPost("/jobs/{id:long}/rerun", async (long id, ApplicationDbContext db, JobQueue queue, AiSettings ai) =>
        {
            var job = await db.Jobs.FindAsync(id);
            if (job is null) return Results.NotFound();
            if (job.Status is JobStatus.Queued or JobStatus.Running) return Results.Conflict(new { error = "That job is already waiting or running." });
            if (AiSettings.StoppedKinds((await ai.GetAsync()).Off).Contains(job.Kind)) return Results.Conflict(new { error = "That AI feature is switched off." });
            if (job.Kind == JobKinds.Summarize && job.BookId is { } bookId)
                await db.ChapterSummaries.Where(c => c.BookId == bookId).ExecuteDeleteAsync(); // start the summaries afresh
            // An old speakers job runs again as what replaced it.
            var again = job.Kind == JobKinds.RetiredListenAi
                ? await queue.EnqueueAsync(JobKinds.Prepare, job.BookId, priority: JobQueue.Normal)
                : await queue.EnqueueAsync(job.Kind, job.BookId, job.UserId, job.Input, JobQueue.Normal);
            return Results.Ok(new { id = again.Id });
        });
        admin.MapDelete("/jobs/finished", async (ApplicationDbContext db) =>
        {
            var n = await db.Jobs.Where(j => j.Status == JobStatus.Done || j.Status == JobStatus.Canceled || j.Status == JobStatus.Failed).ExecuteDeleteAsync();
            return Results.Ok(new { removed = n });
        });
        // Index every book again (after an upgrade, say), and summarize them all if AI is on.
        admin.MapPost("/jobs/index-all", async (ApplicationDbContext db, JobQueue queue) =>
        {
            var ids = await db.Books.Select(b => b.Id).ToListAsync();
            foreach (var id in ids) await queue.EnqueueAsync(JobKinds.Index, id, priority: JobQueue.Low);
            return Results.Ok(new { queued = ids.Count });
        });
        admin.MapPost("/jobs/embed-all", async (ApplicationDbContext db, JobQueue queue, AiSettings ai) =>
        {
            if (!(await ai.GetAsync()).EmbedReady) return Results.Conflict(new { error = "Turn AI on and let the search model download first." });
            var ids = await db.Books.Where(b => b.Format != BookFormat.Cbz).Select(b => b.Id).ToListAsync();
            foreach (var id in ids) await queue.EnqueueAsync(JobKinds.Embed, id, priority: JobQueue.Low);
            return Results.Ok(new { queued = ids.Count });
        });
        // Start over on who's who in every book: what the rules, the name finder and the AI found, and everyone's
        // scanned character lists. Voices people picked and lines they fixed stay.
        admin.MapPost("/jobs/reset-speakers", async (ApplicationDbContext db, JobQueue queue, AiSettings ai, ActivityLog activity) =>
        {
            await activity.AdminAsync("Cleared the characters found in every book");
            var removed = await db.BookInsights.Where(i => SpeakerKinds.Contains(i.Kind)).ExecuteDeleteAsync();
            foreach (var cast in await db.BookCasts.ToListAsync()) cast.Json = ListenAiService.ForgetFound(cast.Json, keepChoices: true);
            await db.SaveChangesAsync();
            var queued = 0;
            if ((await ai.GetAsync()).Has(AiFeature.Names))
                foreach (var id in await db.Books.Where(b => b.Format == BookFormat.Epub).Select(b => b.Id).ToListAsync())
                { await queue.EnqueueAsync(JobKinds.FindNames, id, priority: JobQueue.Low); queued++; }
            return Results.Ok(new { removed, queued });
        });
        admin.MapPost("/jobs/summarize-all", async (ApplicationDbContext db, JobQueue queue, AiSettings ai) =>
        {
            var config = await ai.GetAsync();
            var formats = Enum.GetValues<BookFormat>().Where(config.CanPrepare).ToList();
            if (formats.Count == 0) return Results.Conflict(new { error = "Turn AI on first, with speakers or chapter summaries." });
            var ids = await db.Books.Where(b => formats.Contains(b.Format)).Select(b => b.Id).ToListAsync();
            // Everything for each book in one job: speakers, voices, summaries, glossary.
            foreach (var id in ids) await queue.EnqueueAsync(JobKinds.Prepare, id, priority: JobQueue.Low);
            return Results.Ok(new { queued = ids.Count });
        });
    }

    private static JobDto ToDto(Job j, string? bookTitle) => new(j.Id, j.Kind, JobKinds.Describe(j.Kind), j.BookId, bookTitle,
        j.Status.ToString().ToLowerInvariant(), j.Progress, j.Message, j.Error, j.Attempts, j.CreatedAt, j.StartedAt, j.FinishedAt);
}
