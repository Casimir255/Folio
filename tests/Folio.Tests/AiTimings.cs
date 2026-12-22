using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Folio.Tests;

/// <summary>
/// Times every AI step on one real book with the real local models, to see where the time goes before changing
/// anything and to check afterwards that a change made things quicker. Only runs when asked:
/// FOLIO_TIME_MODELS a folder with the model files (the text model, the search model and "names"),
/// FOLIO_TIME_MODEL the text model's file name, FOLIO_TIME_BOOK an EPUB, FOLIO_TIME_OUT where to write,
/// FOLIO_TIME_THREADS to set the model's threads (0 lets Folio choose), FOLIO_TIME_STEPS to run only some steps.
/// </summary>
public partial class AiTimings
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"\s*(“[^”]*”|\(\d+ of \d+\)|\d+ of \d+ MB|passage \d+ of \d+)")]
    private static partial Regex Details();

    [Fact]
    public async Task Every_AI_step_is_timed_when_asked()
    {
        if (Environment.GetEnvironmentVariable("FOLIO_TIME_MODELS") is not { Length: > 0 } models) return;
        var model = Environment.GetEnvironmentVariable("FOLIO_TIME_MODEL")!;
        var book = Environment.GetEnvironmentVariable("FOLIO_TIME_BOOK")!;
        var file = Environment.GetEnvironmentVariable("FOLIO_TIME_OUT") ?? Path.Combine(Path.GetTempPath(), "ai-timings.md");
        var only = Environment.GetEnvironmentVariable("FOLIO_TIME_STEPS")?.Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (Environment.GetEnvironmentVariable("FOLIO_TIME_THREADS") is { Length: > 0 } threads) Environment.SetEnvironmentVariable("Folio__Ai__Threads", threads);

        using var factory = new FolioFactory { AllowRegistration = true, RealModels = models, RealModel = model };
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        var ai = factory.Services.GetRequiredService<ITextGenerator>();
        var report = new StringBuilder($"# Where the time goes: {Path.GetFileName(book)} with {model}\n\n");
        var rows = new List<(string Step, double Seconds, AiStats Stats)>();
        void Log(string line) { report.AppendLine(line); File.WriteAllText(file, report.ToString()); }

        // Runs one step, waits for the background jobs it starts, and splits the time by what the job said it was doing.
        async Task Step(string name, Func<Task> act)
        {
            if (only is { Length: > 0 } && !only.Any(o => name.Contains(o, StringComparison.OrdinalIgnoreCase))) return;
            var clock = Stopwatch.StartNew();
            var before = ai.Stats;
            var phases = new List<(string Phase, double Seconds, AiStats Stats)>();
            var (last, lastAt, lastStats) = ("", 0.0, before);
            void Mark(string phase)
            {
                var (now, stats) = (clock.Elapsed.TotalSeconds, ai.Stats);
                if (last.Length > 0)
                {
                    var at = phases.FindIndex(p => p.Phase == last);
                    if (at < 0) phases.Add((last, now - lastAt, stats - lastStats));
                    else phases[at] = (last, phases[at].Seconds + now - lastAt, phases[at].Stats + (stats - lastStats));
                }
                (last, lastAt, lastStats) = (phase, now, stats);
            }
            await act();
            while (true)
            {
                using var scope = factory.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var open = await db.Jobs.AsNoTracking().Where(j => j.Status == JobStatus.Queued || j.Status == JobStatus.Running).OrderBy(j => j.Status).ThenBy(j => j.Id).ToListAsync();
                if (open.Count == 0) break;
                var running = open.FirstOrDefault(j => j.Status == JobStatus.Running);
                Mark(running is null ? "" : $"{JobKinds.Describe(running.Kind)}: {Details().Replace(running.Message ?? "", "").Trim()}".TrimEnd(':', ' '));
                await Task.Delay(150);
            }
            Mark("");
            var stats = ai.Stats - before;
            rows.Add((name, clock.Elapsed.TotalSeconds, stats));
            Log($"\n## {name}: {Time(clock.Elapsed.TotalSeconds)}\n\n{Head}");
            foreach (var (phase, seconds, s) in phases.Where(p => p.Seconds >= 0.3)) Log(Row(phase, seconds, s));
            using (var scope = factory.Services.CreateScope())
                foreach (var j in await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Jobs.AsNoTracking().Where(j => j.Status == JobStatus.Failed).ToListAsync())
                    Log($"\nFAILED {j.Kind}: {j.Error}");
        }

        var id = Guid.Empty;
        await Step("Adding the book (search index, search by meaning, names)", async () => id = await JobTests.Add(admin, await File.ReadAllBytesAsync(book), Path.GetFileName(book)));
        await Step("Who says what, by the clues", async () => (await admin.GetAsync($"/api/books/{id}/speakers")).EnsureSuccessStatusCode());
        await Step("Preparing the book: speakers the model settles, moods, voices, hard names, summaries, glossary", async () => (await admin.PostAsync($"/api/books/{id}/listen-ai", null)).EnsureSuccessStatusCode());
        var spot = new { href = "c6.xhtml", offset = 3000 };
        await Step("A recap half-way through", async () => (await admin.PostAsJsonAsync($"/api/books/{id}/recap", spot)).EnsureSuccessStatusCode());
        await Step("Who's this?", async () => (await admin.PostAsJsonAsync($"/api/books/{id}/whois", new { name = "Hatter", spot.href, spot.offset })).EnsureSuccessStatusCode());

        Log($"\n## All together: {Time(rows.Sum(r => r.Seconds))}\n\n{Head}");
        foreach (var (step, seconds, stats) in rows) Log(Row(step, seconds, stats));

        // What was made, to check a quicker way still makes as much.
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var insights = await db.BookInsights.AsNoTracking().Where(i => i.BookId == id).ToListAsync();
            var summaries = await db.ChapterSummaries.AsNoTracking().Where(s => s.BookId == id).OrderBy(s => s.Ordinal).ToListAsync();
            Log($"\n## What was made\n\n- {summaries.Count} chapter summaries, {summaries.Sum(s => s.Summary.Length)} characters");
            foreach (var kind in insights.GroupBy(i => i.Kind).OrderBy(g => g.Key)) Log($"- {kind.Key}: {kind.Count()} rows, {kind.Sum(i => i.Json.Length)} characters");
            var speakers = await admin.GetFromJsonAsync<JsonElement>($"/api/books/{id}/speakers", Json);
            var via = speakers.GetProperty("lines").EnumerateObject().Concat(speakers.GetProperty("context").EnumerateObject())
                .GroupBy(l => l.Value[2].GetString()).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}");
            Log($"- lines by how they were placed: {string.Join(", ", via)}");
            Log($"\n### The summaries\n\n{string.Join("\n\n", summaries.Select(s => $"**{s.Chapter}**: {s.Summary}"))}");
            var recap = await db.Jobs.AsNoTracking().Where(j => j.Kind == JobKinds.Recap && j.Status == JobStatus.Done).OrderByDescending(j => j.Id).Select(j => j.Result).FirstOrDefaultAsync();
            Log($"\n### The recap\n\n{recap}");
            Log($"\n### The glossary, chapter by chapter\n\n{string.Join("\n\n", insights.Where(i => i.Kind == StoryService.GlossaryKind).OrderBy(i => i.Key).Select(i => i.Json))}");
            foreach (var kind in new[] { ListenAiService.CharactersKind, ListenAiService.PronounceKind, PrepareJob.TimesKind })
                Log($"\n### {kind}\n\n{insights.FirstOrDefault(i => i.Kind == kind)?.Json}");
        }
    }

    private const string Head = "| Step | Time | Questions or calls | Tokens read | not read again | Tokens written | Reading | Writing |\n|---|--:|--:|--:|--:|--:|--:|--:|";

    private static string Row(string step, double seconds, AiStats s) =>
        $"| {step} | {Time(seconds)} | {s.Calls} | {s.Read} | {s.Reused} | {s.Written} | {Time(s.ReadSeconds)} | {Time(s.WriteSeconds)} |";

    private static string Time(double seconds) => seconds >= 90 ? $"{(int)(seconds / 60)} min {(int)(seconds % 60)} s" : $"{seconds:0.0} s";
}
