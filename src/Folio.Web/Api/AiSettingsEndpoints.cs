using System.Security.Claims;
using System.Text.Json;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Folio.Web.Api;

/// <summary>The local AI's settings and state, for admins.</summary>
public static partial class JobEndpoints
{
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

    private static void MapAdminAi(RouteGroupBuilder admin)
    {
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
    }
}
