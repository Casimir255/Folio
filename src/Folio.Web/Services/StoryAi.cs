using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Services;

/// <summary>One glossary entry from one chapter: a character, place, thing or term, and what that chapter says about it.</summary>
public record GlossaryNote(string Name, string Type, string Note);

/// <summary>A glossary entry merged over the chapters a reader has finished: the newest note first.</summary>
public record GlossaryEntry(string Name, string Type, string Note, string FirstChapter, int Mentions);

public record WhoIsResult(string Name, string Text, bool Found);

/// <summary>
/// Reading help from the local model that never looks past the reader's spot: "Who's this?", the glossary
/// (built chapter by chapter in the background) and the story so far (the chapter summaries recaps use).
/// </summary>
public partial class StoryService(ApplicationDbContext db, ITextGenerator ai, AiSettings settings, RecapService recaps)
{
    public const string GlossaryKind = "glossary";
    public static readonly string[] Types = ["character", "place", "thing", "term", "group"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    /// <summary>Asked after the model has read a stretch of the book (see <see cref="RecapService.ReadPartAsync"/>).</summary>
    public const string GlossaryAsk = "Now build a reader's glossary for the passage above. List the named characters, places, groups, objects and invented terms " +
        "that matter most in it, twelve at the most, with one short sentence on what this passage tells us about each: what they say or do in it, never relationships or roles it doesn't state. " +
        "Answer only with lines like these, and nothing else:\nname | type | note\ntype is one of: character, place, group, thing, term.";

    /// <summary>
    /// Makes the summary and the glossary notes for the parts of a book that lack either, up to <paramref name="upTo"/>.
    /// Each part is read once for both. Readers come first: when someone is waiting for the model, this stops and is run again later.
    /// </summary>
    /// <param name="first">The part to start from (where a reader is): the parts after it are done before the ones before it.</param>
    public async Task StudyAsync(Guid bookId, int? upTo, JobContext? context, CancellationToken ct, int first = 0, Func<int, int, string, Task>? report = null)
    {
        var model = (await settings.GetAsync()).ModelName;
        await db.BookInsights.Where(i => i.BookId == bookId && i.Kind == GlossaryKind && i.Model != model).ExecuteDeleteAsync(ct);
        var parts = await recaps.PartsAsync(bookId, ct);
        var last = Math.Min(parts.Count - 1, upTo ?? parts.Count - 1);
        var summarized = await recaps.SummarizedAsync(bookId, ct);
        var noted = (await db.BookInsights.Where(i => i.BookId == bookId && i.Kind == GlossaryKind).Select(i => i.Key).ToListAsync(ct)).ToHashSet();
        var todo = parts.Take(last + 1).Where(p => !summarized.Contains(p.Ordinal) || !noted.Contains(Key(p.Ordinal)))
            .OrderBy(p => p.Ordinal < first).ThenBy(p => p.Ordinal).ToList();
        for (var i = 0; i < todo.Count; i++)
        {
            var part = todo[i];
            if (context is not null && await context.UrgentWaitingAsync()) throw JobContext.Yield();
            if (report is not null) await report(i, todo.Count, part.Title);
            else if (context is not null) await context.ReportAsync((double)i / Math.Max(1, todo.Count), $"Reading “{part.Title}” ({i + 1} of {todo.Count})");
            var (summary, glossary) = (!summarized.Contains(part.Ordinal), !noted.Contains(Key(part.Ordinal)));
            var read = await recaps.ReadPartAsync(part, summary, glossary, ct);
            if (summary) await recaps.SaveSummaryAsync(bookId, part, read.Summary!, ct);
            if (!glossary) continue;
            db.BookInsights.Add(new BookInsight { BookId = bookId, Kind = GlossaryKind, Key = Key(part.Ordinal), Json = JsonSerializer.Serialize(read.Glossary, Json), Model = model });
            await db.SaveChangesAsync(ct);
        }
    }

    private static string Key(int ordinal) => ordinal.ToString("D5");

    [GeneratedRegex(@"^\W*([^|]{2,60}?)\s*\|\s*([A-Za-z]+)\s*\|\s*(.{3,240})$", RegexOptions.Multiline)]
    private static partial Regex GlossaryLine();

    /// <summary>Lines the model wrote, keeping only names the chapter really contains (nothing made up).</summary>
    public static List<GlossaryNote> ParseGlossary(string reply, string chapterText)
    {
        var notes = new List<GlossaryNote>();
        foreach (Match m in GlossaryLine().Matches(reply))
        {
            var name = m.Groups[1].Value.Trim().Trim('*', '"', '“', '”', '-', '.').Trim();
            var type = m.Groups[2].Value.ToLowerInvariant();
            if (name.Length < 2 || !chapterText.Contains(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (name.Equals("name", StringComparison.OrdinalIgnoreCase) && type == "type") continue;   // the model repeating the pattern it was shown
            if (!Types.Contains(type)) type = "term";
            if (notes.Any(n => string.Equals(n.Name, name, StringComparison.OrdinalIgnoreCase))) continue;
            notes.Add(new GlossaryNote(name, type, m.Groups[3].Value.Trim()));
        }
        return notes;
    }

    /// <summary>Where a reader is, as a part index (the chapter they're in).</summary>
    private static int PartAt(List<BookPart> parts, string href) => Math.Max(0, RecapService.PartIndexFor(parts, href));

    /// <summary>The glossary for chapters before the reader's current one, merged by name.</summary>
    public async Task<List<GlossaryEntry>> GlossaryAsync(Guid bookId, string href, CancellationToken ct)
    {
        var parts = await recaps.PartsAsync(bookId, ct);
        var at = PartAt(parts, href);
        var rows = await db.BookInsights.Where(i => i.BookId == bookId && i.Kind == GlossaryKind).ToListAsync(ct);
        var entries = new Dictionary<string, (string Name, string Type, string Note, string First, int Count)>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows.Where(r => int.Parse(r.Key) < at).OrderBy(r => r.Key))
        {
            var title = parts.ElementAtOrDefault(int.Parse(r.Key))?.Title ?? "";
            foreach (var n in JsonSerializer.Deserialize<List<GlossaryNote>>(r.Json, Json)!)
                entries[n.Name] = entries.TryGetValue(n.Name, out var e)
                    ? (e.Name, e.Type, n.Note, e.First, e.Count + 1)       // the newest note wins; the first chapter stays
                    : (n.Name, n.Type, n.Note, title, 1);
        }
        return entries.Values.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .Select(e => new GlossaryEntry(e.Name, e.Type, e.Note, e.First, e.Count)).ToList();
    }

    /// <summary>Chapter summaries before the reader's chapter, in order; null where one isn't made yet.</summary>
    public async Task<(List<(int Ordinal, string Title, string? Summary)> Parts, string? Current, int Missing)> StoryAsync(Guid bookId, string href, CancellationToken ct)
    {
        var parts = await recaps.PartsAsync(bookId, ct);
        if (parts.Count == 0) return ([], null, 0);
        var at = PartAt(parts, href);
        var model = (await settings.GetAsync()).ModelName;
        var summaries = await db.ChapterSummaries.Where(s => s.BookId == bookId && s.Ordinal < at && s.Model == model).ToDictionaryAsync(s => s.Ordinal, s => s.Summary, ct);
        var list = parts.Take(at).Select(p => (p.Ordinal, p.Title, summaries.GetValueOrDefault(p.Ordinal))).ToList();
        return (list, parts[at].Title, list.Count(p => p.Item3 is null));
    }

    private const string WhoSystem = "You help a reader remember characters and things in a novel. Use only the passages and notes you are given, " +
        "which all come from before the reader's current spot. Never guess what happens later. Answer in 2 or 3 plain sentences.";

    /// <summary>Who or what a name is, from what the reader has read so far.</summary>
    public async Task<WhoIsResult> WhoIsAsync(Guid bookId, string name, ReaderSpot spot, CancellationToken ct)
    {
        var parts = await recaps.PartsAsync(bookId, ct);
        if (parts.Count == 0) throw new InvalidOperationException("This book has no text yet. Try again once it's indexed.");
        var at = PartAt(parts, spot.Href);
        var read = new StringBuilder();
        for (var i = 0; i < at; i++) read.Append(parts[i].Text).Append('\n');
        read.Append(parts[at].Text[..RecapService.SpotOffset(parts[at], spot)]);
        var text = read.ToString();

        // Passages that mention the name (or the first word of a longer name): the first two, where it's
        // usually introduced, and the latest few.
        var pattern = new Regex($@"(?<![\p{{L}}]){Regex.Escape(name)}(?![\p{{L}}])");
        var hits = pattern.Matches(text).Select(m => m.Index).ToList();
        if (hits.Count == 0 && name.Contains(' '))
        {
            pattern = new Regex($@"(?<![\p{{L}}]){Regex.Escape(name.Split(' ')[^1])}(?![\p{{L}}])");
            hits = pattern.Matches(text).Select(m => m.Index).ToList();
        }
        if (hits.Count == 0) return new WhoIsResult(name, $"“{name}” hasn't come up yet in what you've read.", false);
        var picks = hits.Take(2).Concat(hits.TakeLast(5)).Distinct().ToList();
        var windows = new List<(int Start, int End)>();
        foreach (var h in picks)
        {
            var s = Math.Max(0, h - 220); var e = Math.Min(text.Length, h + 280);
            if (windows.Count > 0 && s <= windows[^1].End) windows[^1] = (windows[^1].Start, Math.Max(windows[^1].End, e));
            else windows.Add((s, e));
        }
        var passages = string.Join("\n\n", windows.Select(w => "…" + text[w.Start..w.End].Trim() + "…"));
        var notes = (await GlossaryAsync(bookId, spot.Href, ct)).Where(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)).Select(g => g.Note).ToList();
        var prompt = $"Who or what is “{name}”?\n\n" + (notes.Count > 0 ? $"Glossary note: {string.Join(" ", notes)}\n\n" : "") +
            $"Passages that mention them, in order:\n{passages}\n\nAnswer in 2 or 3 sentences, starting with the name.";
        var answer = await ai.CompleteAsync(WhoSystem, prompt, 160, ct);
        return new WhoIsResult(name, answer, true);
    }
}

/// <summary>"Who's this?" for one reader at one spot.</summary>
public class WhoIsJob(StoryService story) : IJobHandler
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public string Kind => JobKinds.WhoIs;
    public JobLane Lane => JobLane.Ai;

    public record Input(string Name, string Href, int Offset, string? Quote);

    public async Task<string?> RunAsync(Job job, JobContext context, CancellationToken ct)
    {
        var input = JsonSerializer.Deserialize<Input>(job.Input!, Json)!;
        await context.ReportAsync(0.2, $"Looking back for {input.Name}");
        var result = await story.WhoIsAsync(job.BookId!.Value, input.Name, new ReaderSpot(input.Href, input.Offset, input.Quote), ct);
        return JsonSerializer.Serialize(result, Json);
    }
}
