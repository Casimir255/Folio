using System.Diagnostics;
using System.Text.Json;
using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Services;

/// <summary>
/// Everything the local models can get ready for a book, as one job with one progress bar: the people in it, who
/// says each line and how, what the main characters sound like, names that are hard to say, and a summary and
/// glossary for every chapter. It starts with the chapters at the reader's place. Each step saves as it goes, so
/// the job can step aside for a reader's request, or be stopped, and carry on later from where it was. Steps whose
/// feature is switched off on the admin page are left out.
/// </summary>
public class PrepareJob(ApplicationDbContext db, ListenAiService listen, StoryService story, RecapService recaps, INameFinder finder,
    BookStorage storage, ITextGenerator ai, AiSettings settings, ILogger<PrepareJob> logger) : IJobHandler
{
    /// <summary>The kind of the row that says how long each step took for a book.</summary>
    public const string TimesKind = "prepared";
    public const string Names = "names", Speakers = "speakers", Voices = "voices", Story = "story";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string Kind => JobKinds.Prepare;
    public JobLane Lane => JobLane.Ai;

    /// <param name="Href">The chapter the reader who asked is in, when the reader knows.</param>
    public record Input(string? Href);

    /// <summary>Seconds each step has taken so far (over every run of the job), what the model read and wrote in tokens, and whether it got to the end.</summary>
    public record Times(Dictionary<string, double> Seconds, long Read, long Written, bool Done);

    public async Task<string?> RunAsync(Job job, JobContext context, CancellationToken ct)
    {
        var book = await db.Books.FirstOrDefaultAsync(b => b.Id == job.BookId, ct) ?? throw new InvalidOperationException("The book is gone.");
        var config = await settings.GetAsync();
        if (!config.Enabled) throw new AiNotReadyException("AI features are turned off. An admin can turn them on in Server admin.");
        if (!config.CanPrepare(book.Format)) return "Nothing to prepare: speakers and chapter summaries are switched off.";
        var saved = await db.BookInsights.AsNoTracking().Where(i => i.BookId == book.Id && i.Kind == TimesKind).Select(i => i.Json).FirstOrDefaultAsync(ct);
        var times = saved is not null && JsonSerializer.Deserialize<Times>(saved, Json) is { Done: false } t ? t : new Times([], 0, 0, false);

        // Where the reader is: the chapter the reader sent, or else how far through the book they were last.
        var parts = await recaps.PartsAsync(book.Id, ct);
        var href = job.Input is { Length: > 0 } input ? JsonSerializer.Deserialize<Input>(input, Json)?.Href : null;
        var at = href is null ? -1 : RecapService.PartIndexFor(parts, href);
        if (at < 0 && parts.Count > 0)
        {
            var percent = await db.ReadingProgress.Where(p => p.BookId == book.Id).OrderByDescending(p => p.UserId == job.UserId).ThenByDescending(p => p.UpdatedAt)
                .Select(p => (double?)p.Percent).FirstOrDefaultAsync(ct) ?? 0;
            var target = percent * parts.Sum(p => (long)p.Text.Length);
            long seen = 0;
            at = parts.FindIndex(p => (seen += p.Text.Length) > target);
        }
        at = Math.Max(0, at);

        string? stage = null;
        var clock = new Stopwatch();
        var before = ai.Stats;
        async Task EnterAsync(string? next, bool done = false)
        {
            if (stage is not null) times.Seconds[stage] = times.Seconds.GetValueOrDefault(stage) + clock.Elapsed.TotalSeconds;
            var used = ai.Stats - before;
            before = ai.Stats;
            times = times with { Read = times.Read + used.Read, Written = times.Written + used.Written, Done = done };
            // Written past the change tracker: the row is replaced several times in one run.
            var json = JsonSerializer.Serialize(times, Json);
            if (await db.BookInsights.Where(i => i.BookId == book.Id && i.Kind == TimesKind).ExecuteUpdateAsync(u => u.SetProperty(i => i.Json, json), CancellationToken.None) == 0)
            {
                var row = new BookInsight { BookId = book.Id, Kind = TimesKind, Key = "", Json = json, Model = "" };
                db.BookInsights.Add(row);
                await db.SaveChangesAsync(CancellationToken.None);
                db.Entry(row).State = EntityState.Detached;
            }
            stage = next;
            clock.Restart();
        }
        JobContext Share(double from, double to) => new((progress, message) => context.ReportAsync(from + progress * (to - from), message), context.UrgentWaitingAsync);

        try
        {
            var (speakers, summaries) = (book.Format == BookFormat.Epub && config.Has(AiFeature.Speakers), config.Has(AiFeature.Summaries));
            if (speakers)
            {
                if (config.Has(AiFeature.Names) && (await FindNamesJob.LoadAsync(db, book.Id, ct)).Names is null)
                {
                    await EnterAsync(Names);
                    // Without the name finder (its model couldn't be fetched, say) the clues still find most names.
                    try { await new FindNamesJob(db, finder, storage).RunAsync(job, Share(0, 0.03), ct); }
                    catch (Exception e) when (e is not OperationCanceledException) { logger.LogWarning(e, "The name finder couldn't read {Book}", book.Title); }
                }
                await EnterAsync(Speakers);
                await listen.AnalyzeAsync(book, Share(0.03, summaries ? 0.5 : 1), ct, parts.ElementAtOrDefault(at)?.Hrefs[0], () => EnterAsync(Voices));
            }
            if (summaries)
            {
                await EnterAsync(Story);
                // The chapters just before the reader's place first (a recap needs those), then on to the end, then the older ones.
                await story.StudyAsync(book.Id, null, Share(speakers ? 0.5 : 0, 1), ct, Math.Max(0, at - RecapService.RecentParts));
            }
            await EnterAsync(null, done: true);
        }
        catch { await EnterAsync(null); throw; }

        string Minutes(string key) => times.Seconds.GetValueOrDefault(key) is var s && s >= 90 ? $"{s / 60:0} min" : $"{s:0} s";
        var said = new List<string>();
        if (times.Seconds.ContainsKey(Names)) said.Add($"names {Minutes(Names)}");
        if (times.Seconds.ContainsKey(Speakers)) said.Add($"speakers and moods {Minutes(Speakers)}");
        if (times.Seconds.ContainsKey(Voices)) said.Add($"voices and hard names {Minutes(Voices)}");
        if (times.Seconds.ContainsKey(Story)) said.Add($"summaries and glossary {Minutes(Story)}");
        return $"Ready: {string.Join(", ", said)}.";
    }
}
