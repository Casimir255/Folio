using Microsoft.Extensions.Caching.Memory;
using System.Security.Claims;
using System.Text.Json;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Api;

public record JobDto(long Id, string Kind, string Title, Guid? BookId, string? BookTitle, string Status, double Progress,
    string? Message, string? Error, int Attempts, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt);

public record RecapRequest(string Href, int Offset, string? Quote, bool Refresh = false);

/// <summary>The background job queue (admin), the local AI settings (admin), and "Previously on…" (readers).</summary>
public static class JobEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void MapJobApi(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin")
            .RequireAuthorization(AuthSetup.AdminPolicy)
            .AddEndpointFilter<CookieAntiforgeryFilter>()
            .DisableAntiforgery();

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
            var again = await queue.EnqueueAsync(job.Kind, job.BookId, job.UserId, job.Input, JobQueue.Normal);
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

        // ---- local AI ----
        admin.MapGet("/ai", async (AiSettings ai, AiSchedule schedule, ApplicationDbContext db) => Results.Ok(await AiStatusAsync(ai, schedule, db)));
        admin.MapPut("/ai", async (AiSettingsDto body, ServerSettings settings, AiSettings ai, AiSchedule schedule, ApplicationDbContext db, ITextGenerator generator, JobQueue queue, JobRunner runner, ActivityLog activity) =>
        {
            if (body.ModelUrl is { Length: > 0 } url && !AiSettings.ValidUrl(url))
                return Results.BadRequest(new { error = "The model address must be an https link to a .gguf file." });
            if (body.GpuLayers is < 0 or > 999) return Results.BadRequest(new { error = "GPU layers must be between 0 and 999." });
            if (body.Threads is { } threads && !NumberSetting.AiThreads.Allows(threads)) return Results.BadRequest(new { error = "Processor threads must be between 0 and 256." });
            if (body.SpeakerCutoff is { } cut && !NumberSetting.SpeakerCutoff.Allows(cut)) return Results.BadRequest(new { error = "Choose between 60 and 95 percent." });
            int? start = AiSchedule.Parse(body.HoursStart), end = AiSchedule.Parse(body.HoursEnd);
            if (body.HoursStart is not null && start is null || body.HoursEnd is not null && end is null) return Results.BadRequest(new { error = "Enter times like 22:00." });
            if (body.TimeZone is { } zone && !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _)) return Results.BadRequest(new { error = "This server doesn't know that time zone." });
            var hoursBefore = await schedule.GetAsync();
            var switches = new Dictionary<AiFeature, bool>();
            foreach (var (name, on) in body.Features ?? [])
                if (Enum.TryParse<AiFeature>(name, true, out var f) && Enum.IsDefined(f)) switches[f] = on; else return Results.BadRequest(new { error = $"There is no AI feature called {name}." });
            var before = await ai.GetAsync();
            if (body.Enabled is { } e) await settings.SetAsync(AiSettings.EnabledKey, e ? "true" : "false");
            if (body.ModelUrl is not null) await settings.SetAsync(AiSettings.ModelUrlKey, body.ModelUrl.Length == 0 ? null : body.ModelUrl.Trim());
            if (body.GpuLayers is { } g) await settings.SetAsync(AiSettings.GpuLayersKey, g.ToString());
            if (body.Threads is { } t) await settings.SetNumberAsync(NumberSetting.AiThreads, t);
            if (body.SummarizeOnAdd is { } a) await settings.SetAsync(AiSettings.SummarizeOnAddKey, a ? "true" : "false");
            if (body.SpeakerCutoff is { } c) await settings.SetNumberAsync(NumberSetting.SpeakerCutoff, c);
            await schedule.SaveAsync(body.HoursOn, start, end, body.TimeZone, body.PauseWhileListening);
            if (switches.Count > 0) await ai.SetOffAsync(Enum.GetValues<AiFeature>().Where(f => switches.TryGetValue(f, out var on) ? !on : before.Off.Contains(f)));
            if (body.SpeakerPicks is { } p) await settings.SetAsync(AiSettings.SpeakerPicksKey, p ? "true" : "false");
            var after = await ai.GetAsync();
            if (after.Enabled != before.Enabled) await activity.AdminAsync(after.Enabled ? "Turned AI on" : "Turned AI off");
            foreach (var (f, on) in switches.Where(s => s.Value == before.Off.Contains(s.Key))) await activity.AdminAsync($"Switched the AI feature {f} {(on ? "on" : "off")}");
            if (after.ModelUrl != before.ModelUrl) await activity.AdminAsync($"Changed the AI model to {after.ModelName}");
            if (after.SureEnough != before.SureEnough) await activity.AdminAsync($"How sure of a speaker: {before.SureEnough:0%} changed to {after.SureEnough:0%}");
            if (after.Threads != before.Threads) await activity.AdminAsync($"AI processor threads: {before.Threads} changed to {after.Threads}");
            if (after.GpuLayers != before.GpuLayers) await activity.AdminAsync($"AI GPU layers: {before.GpuLayers} changed to {after.GpuLayers}");
            if (after.SummarizeOnAdd != before.SummarizeOnAdd) await activity.AdminAsync(after.SummarizeOnAdd ? "New books are prepared right away" : "New books are no longer prepared right away");
            if (after.SpeakerPicks != before.SpeakerPicks) await activity.AdminAsync(after.SpeakerPicks ? "Let the AI help decide who is speaking" : "Stopped the AI helping to decide who is speaking");
            var hours = await schedule.GetAsync();
            if (hours != hoursBefore) await activity.AdminAsync((hours.Limited ? $"AI hours: {AiHours.Text(hours.Start)} to {AiHours.Text(hours.End)}" : "AI hours: any time") + (hours.PauseWhileListening ? ", pausing while someone listens" : ""));
            var dropped = AiSettings.StoppedKinds(after.Off).Except(AiSettings.StoppedKinds(before.Off)).ToList();
            if (dropped.Count > 0) await runner.DropAsync(db, dropped);
            // Preparing a book is several features in one job: one that is running starts again without what was switched off.
            if (after.Off.Except(before.Off).Any() || before.UsePicks && !after.UsePicks) await runner.RestartAsync(db, [JobKinds.Prepare, JobKinds.ListenAi]);
            runner.Wake();
            if (generator is LlamaTextGenerator llama && (!after.Enabled || after.ModelPath != before.ModelPath || after.GpuLayers != before.GpuLayers))
                await llama.UnloadAsync();
            // Turning AI on fetches the model straight away.
            if (after.Enabled && !File.Exists(after.ModelPath)) await queue.EnqueueAsync(JobKinds.DownloadModel, priority: JobQueue.Normal);
            // ...and the small search model, after which every book gets indexed for search by meaning.
            if (after.Has(AiFeature.Meaning) && !File.Exists(after.EmbedModelPath)) await queue.EnqueueAsync(JobKinds.DownloadModel, input: DownloadModelJob.EmbedInput, priority: JobQueue.Normal);
            return Results.Ok(await AiStatusAsync(ai, schedule, db));
        });
        admin.MapPost("/ai/download", async (JobQueue queue, AiSettings ai) =>
        {
            if (!AiSettings.ValidUrl((await ai.GetAsync()).ModelUrl)) return Results.BadRequest(new { error = "Set an https link to a .gguf file first." });
            var job = await queue.EnqueueAsync(JobKinds.DownloadModel, priority: JobQueue.Normal);
            return Results.Ok(new { id = job.Id });
        });
        admin.MapPost("/ai/test", async (ITextGenerator generator, CancellationToken ct) =>
        {
            try
            {
                var started = DateTimeOffset.UtcNow;
                var reply = await generator.CompleteAsync("You are a helpful assistant. Answer in one short sentence.", "Say hello to a reader who loves books.", 40, ct);
                return Results.Ok(new { reply, seconds = Math.Round((DateTimeOffset.UtcNow - started).TotalSeconds, 1) });
            }
            catch (AiNotReadyException ex) { return Results.Conflict(new { error = ex.Message }); }
            catch (Exception ex) { return Results.Problem($"The model couldn't run: {ex.Message}", statusCode: 500); }
        });

        // ---- readers ----
        var api = app.MapApi("/api");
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

    public record WhoIsRequest(string Name, string Href, int Offset, string? Quote);

    // ---- reading AI: the story so far, the glossary and "Who's this?", never past the reader's spot ----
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

    // ---- library AI: search by meaning and "More like this" (small local embedding model) ----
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

    // ---- listening AI: speakers, moods, character voices, pronunciations (one shared result per book) ----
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

    public record AiSettingsDto(bool? Enabled, string? ModelUrl, int? GpuLayers, bool? SummarizeOnAdd, int? Threads = null, int? SpeakerCutoff = null,
        Dictionary<string, bool>? Features = null, bool? HoursOn = null, string? HoursStart = null, string? HoursEnd = null, string? TimeZone = null, bool? PauseWhileListening = null, bool? SpeakerPicks = null);

    private static async Task<object> AiStatusAsync(AiSettings ai, AiSchedule schedule, ApplicationDbContext db)
    {
        var c = await ai.GetAsync();
        var hours = await schedule.GetAsync();
        var file = new FileInfo(c.ModelPath);
        var download = await db.Jobs.Where(j => j.Kind == JobKinds.DownloadModel && j.Input == null).OrderByDescending(j => j.Id).FirstOrDefaultAsync();
        var embedDownload = await db.Jobs.Where(j => j.Kind == JobKinds.DownloadModel && j.Input == DownloadModelJob.EmbedInput).OrderByDescending(j => j.Id).FirstOrDefaultAsync();
        var embedded = await db.BookVectors.Where(v => v.Ordinal < 0 && v.Model == c.EmbedModelName).CountAsync();
        var summaries = await db.ChapterSummaries.CountAsync();
        var books = await db.ChapterSummaries.Select(s => s.BookId).Distinct().CountAsync();
        return new
        {
            enabled = c.Enabled, modelUrl = c.ModelUrl, modelName = c.ModelName, gpuLayers = c.GpuLayers, threads = c.Threads, processors = Environment.ProcessorCount,
            speakerCutoff = (int)Math.Round(c.SureEnough * 100),
            features = Enum.GetValues<AiFeature>().ToDictionary(f => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(f.ToString()), f => !c.Off.Contains(f)),
            hoursOn = hours.Limited, hoursStart = AiHours.Text(hours.Start), hoursEnd = AiHours.Text(hours.End), timeZone = hours.TimeZone, pauseWhileListening = hours.PauseWhileListening,
            held = await schedule.HeldAsync(),
            summarizeOnAdd = c.SummarizeOnAdd,
            downloaded = file.Exists, modelBytes = file.Exists ? file.Length : 0,
            // Whether this model is one that was scored on picking speakers; if not, the admin page offers the one that was.
            speakerPicks = c.SpeakerPicks, speakerModel = SpeechAsk.CanAsk(c.ModelName), suggestedModelUrl = AiOptions.SuggestedModelUrl,
            download = download is null ? null : ToDto(download, null),
            summaries, summarizedBooks = books,
            embedModelName = c.EmbedModelName, embedDownloaded = File.Exists(c.EmbedModelPath),
            embedDownload = embedDownload is null ? null : ToDto(embedDownload, null), embeddedBooks = embedded,
        };
    }

    private static JobDto ToDto(Job j, string? bookTitle) => new(j.Id, j.Kind, JobKinds.Describe(j.Kind), j.BookId, bookTitle,
        j.Status.ToString().ToLowerInvariant(), j.Progress, j.Message, j.Error, j.Attempts, j.CreatedAt, j.StartedAt, j.FinishedAt);
}
