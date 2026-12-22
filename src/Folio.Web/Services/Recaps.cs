using System.Text;
using System.Text.Json;
using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Services;

/// <summary>A stretch of a book that gets one summary: a chapter, or a run of PDF pages.</summary>
public record BookPart(int Ordinal, string Title, IReadOnlyList<string> Hrefs, string Text);

/// <summary>
/// Where a reader is: the section (EPUB chapter file or "page:N"), about how many characters into it, and
/// the words just before the spot, which pin it down exactly when they can be found.
/// </summary>
public record ReaderSpot(string Href, int Offset, string? Quote = null);

public record RecapResult(string Text, string? Chapter, int PartsUsed);

/// <summary>
/// "Previously on…": short recaps of the story up to where a reader is, never past it. Chapter summaries
/// are made once by the local model and saved, so later recaps are quick.
/// </summary>
public class RecapService(ApplicationDbContext db, ITextGenerator ai, AiSettings settings)
{
    private const int PartTarget = 12_000;      // characters per part for PDFs (pages are grouped)
    private const int ChunkChars = 7_000;        // text the model reads at once when summarizing
    private const int MinPartChars = 400;        // title pages, copyright pages and the like are skipped
    private const int RecentParts = 3;           // parts right before the reader's spot that are always summarized

    private const string SummarySystem = "You summarize parts of novels for readers. Write plain prose in the past tense. Name the characters and say what happened. No headings, no lists, no opinions, nothing beyond the text you were given.";
    private const string RecapSystem = "You write short \"Previously on\" recaps that help a reader pick a book back up. Use only the notes you are given; never guess what happens next. Plain prose, past tense, second person is not needed.";

    /// <summary>The book split into parts, in reading order, from the search index text.</summary>
    public async Task<List<BookPart>> PartsAsync(Guid bookId, CancellationToken ct = default)
    {
        var rows = new List<(string Chapter, string Href, string Text)>();
        var conn = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Chapter, Href, Content FROM BookText WHERE BookId = $id ORDER BY rowid";
            var p = cmd.CreateParameter(); p.ParameterName = "$id"; p.Value = bookId.ToString(); cmd.Parameters.Add(p);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) rows.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }
        finally { await db.Database.CloseConnectionAsync(); }

        var parts = new List<BookPart>();
        var isPdf = rows.Count > 0 && rows.All(r => r.Href.StartsWith("page:"));
        if (isPdf)
        {
            // Group pages into parts of about PartTarget characters.
            var hrefs = new List<string>(); var text = new StringBuilder(); string? first = null;
            void Flush()
            {
                if (text.Length == 0) return;
                var title = hrefs.Count == 1 ? $"Page {first![5..]}" : $"Pages {first![5..]}–{hrefs[^1][5..]}";
                parts.Add(new BookPart(parts.Count, title, hrefs.ToList(), text.ToString()));
                hrefs.Clear(); text.Clear(); first = null;
            }
            foreach (var r in rows)
            {
                first ??= r.Href;
                hrefs.Add(r.Href);
                text.Append(r.Text).Append('\n');
                if (text.Length >= PartTarget) Flush();
            }
            Flush();
        }
        else
        {
            // One part per chapter file; tiny ones (title pages) join the next real chapter.
            var pending = new List<string>();
            foreach (var r in rows)
            {
                pending.Add(r.Href);
                if (r.Text.Length < MinPartChars) continue;
                parts.Add(new BookPart(parts.Count, r.Chapter, pending.ToList(), r.Text));
                pending.Clear();
            }
            // Short sections at the very end (an epilogue, notes) belong to the last part, or make one of their own.
            if (pending.Count > 0)
            {
                var tail = rows.Where(r => pending.Contains(r.Href)).ToList();
                var text = string.Join("\n", tail.Select(r => r.Text));
                if (parts.Count == 0 || text.Length >= 150) parts.Add(new BookPart(parts.Count, tail[0].Chapter, pending.ToList(), text));
                else parts[^1] = parts[^1] with { Hrefs = [.. parts[^1].Hrefs, .. pending], Text = parts[^1].Text + "\n" + text };
            }
        }
        return parts;
    }

    public static int PartIndexFor(List<BookPart> parts, string href)
    {
        var clean = href.Split('#')[0];
        for (var i = 0; i < parts.Count; i++)
            if (parts[i].Hrefs.Any(h => string.Equals(h, clean, StringComparison.OrdinalIgnoreCase)
                || clean.EndsWith("/" + h, StringComparison.OrdinalIgnoreCase) || h.EndsWith("/" + clean, StringComparison.OrdinalIgnoreCase)))
                return i;
        return -1;
    }

    /// <summary>Summarizes parts of a book that have no summary yet, up to <paramref name="upTo"/> (inclusive).</summary>
    public async Task SummarizeAsync(Guid bookId, int? upTo, JobContext? context, bool yieldToReaders, CancellationToken ct)
    {
        await DropStaleAsync(bookId, ct);
        var parts = await PartsAsync(bookId, ct);
        var last = Math.Min(parts.Count - 1, upTo ?? parts.Count - 1);
        var done = (await db.ChapterSummaries.Where(s => s.BookId == bookId).Select(s => s.Ordinal).ToListAsync(ct)).ToHashSet();
        var todo = parts.Take(last + 1).Where(p => !done.Contains(p.Ordinal)).ToList();
        for (var i = 0; i < todo.Count; i++)
        {
            if (yieldToReaders && context is not null && await context.UrgentWaitingAsync()) throw JobContext.Yield();
            if (context is not null) await context.ReportAsync((double)i / Math.Max(1, todo.Count), $"Summarizing “{todo[i].Title}” ({i + 1} of {todo.Count})");
            await SummarizePartAsync(bookId, todo[i], ct);
        }
    }

    private async Task<ChapterSummary> SummarizePartAsync(Guid bookId, BookPart part, CancellationToken ct)
    {
        var summary = await SummarizeTextAsync(part.Text, part.Title, ct);
        var row = new ChapterSummary
        {
            BookId = bookId, Ordinal = part.Ordinal, Href = part.Hrefs[0], Chapter = Text.Truncate(part.Title, 200)!,
            Summary = summary, Model = (await settings.GetAsync()).ModelName,
        };
        db.ChapterSummaries.Add(row);
        await db.SaveChangesAsync(ct);
        return row;
    }

    private async Task<string> SummarizeTextAsync(string text, string title, CancellationToken ct)
    {
        var chunks = Chunks(text, ChunkChars).ToList();
        var notes = new List<string>();
        foreach (var chunk in chunks)
            notes.Add(await ai.CompleteAsync(SummarySystem,
                $"Summarize this passage from “{title}” in 3 to 5 sentences.\n\n---\n{chunk}\n---", 220, ct));
        if (notes.Count == 1) return notes[0];
        return await ai.CompleteAsync(SummarySystem,
            $"These are notes on consecutive passages of “{title}”. Combine them into one summary of 4 to 6 sentences.\n\n" + string.Join("\n\n", notes), 280, ct);
    }

    /// <summary>The recap for a reader at a spot: what happened before it, and nothing after.</summary>
    public async Task<RecapResult> RecapAsync(Guid bookId, ReaderSpot spot, JobContext? context, CancellationToken ct)
    {
        await DropStaleAsync(bookId, ct);
        var parts = await PartsAsync(bookId, ct);
        if (parts.Count == 0) throw new InvalidOperationException("This book has no text to recap yet. Try again once it's indexed.");
        var at = PartIndexFor(parts, spot.Href);
        if (at < 0) at = 0;

        // Make sure the last few parts before this one are summarized; older ones are used if they exist.
        var needed = Enumerable.Range(Math.Max(0, at - RecentParts), Math.Min(RecentParts, at)).ToList();
        var have = await db.ChapterSummaries.Where(s => s.BookId == bookId && s.Ordinal < at).OrderBy(s => s.Ordinal).ToListAsync(ct);
        var missing = needed.Where(n => have.All(h => h.Ordinal != n)).ToList();
        var steps = missing.Count + 2;
        var step = 0;
        foreach (var n in missing)
        {
            if (context is not null) await context.ReportAsync((double)step++ / steps, $"Reading “{parts[n].Title}”");
            have.Add(await SummarizePartAsync(bookId, parts[n], ct));
        }
        have = have.OrderBy(h => h.Ordinal).ToList();

        // The current chapter up to the reader's spot.
        var current = parts[at];
        var soFar = current.Text[..SpotOffset(current, spot)];
        string? currentNote = null;
        if (soFar.Length > 300)
        {
            if (context is not null) await context.ReportAsync((double)step++ / steps, $"Reading “{current.Title}” up to your spot");
            var tail = soFar.Length > ChunkChars * 2 ? soFar[^(ChunkChars * 2)..] : soFar;
            currentNote = await SummarizeTextAsync(tail, current.Title, ct);
        }
        if (have.Count == 0 && currentNote is null)
            return new RecapResult("You're right at the start, so there's nothing to recap yet. Enjoy the book!", current.Title, 0);

        // Older chapters in brief, recent ones in full, within the model's window.
        var notes = new List<string>();
        var budget = 9_000;
        foreach (var s in have.AsEnumerable().Reverse())
        {
            var line = $"{s.Chapter}: {s.Summary}";
            if (budget - line.Length < 0) break;
            notes.Insert(0, line);
            budget -= line.Length;
        }
        if (currentNote is not null) notes.Add($"{current.Title} (so far): {currentNote}");

        if (context is not null) await context.ReportAsync((double)step / steps, "Writing your recap");
        var recap = await ai.CompleteAsync(RecapSystem,
            "Here are notes on the story so far, in order, ending where the reader stopped:\n\n" + string.Join("\n\n", notes) +
            "\n\nWrite a recap in 4 to 7 sentences that reminds the reader who the main characters are and what just happened before they stopped, with the most recent events in the most detail. Start with \"Previously:\".",
            320, ct);
        return new RecapResult(recap, current.Title, notes.Count);
    }

    /// <summary>Summaries made by a different model (the admin switched models) are thrown away and made again.</summary>
    private async Task DropStaleAsync(Guid bookId, CancellationToken ct)
    {
        var model = (await settings.GetAsync()).ModelName;
        await db.ChapterSummaries.Where(s => s.BookId == bookId && s.Model != model).ExecuteDeleteAsync(ct);
    }

    /// <summary>Characters of the part before the reader's spot. For PDFs, every page before the reader's page counts too.</summary>
    public static int SpotOffset(BookPart part, ReaderSpot spot)
    {
        var text = part.Text;
        var quote = spot.Quote is null ? "" : System.Text.RegularExpressions.Regex.Replace(spot.Quote, "\\s+", " ").Trim();
        if (quote.Length >= 12)
        {
            var i = text.IndexOf(quote, StringComparison.Ordinal);
            if (i >= 0) return i + quote.Length;
        }
        if (spot.Href.StartsWith("page:") && part.Hrefs.Count > 1)
        {
            // Pages are joined in order; count whole pages before this one, approximately.
            var page = part.Hrefs.ToList().FindIndex(h => h == spot.Href);
            if (page >= 0) return Math.Clamp((int)((double)page / part.Hrefs.Count * text.Length) + spot.Offset, 0, text.Length);
        }
        return Math.Clamp(spot.Offset, 0, text.Length);
    }

    private static IEnumerable<string> Chunks(string text, int size)
    {
        var start = 0;
        while (start < text.Length)
        {
            var end = Math.Min(text.Length, start + size);
            if (end < text.Length)
            {
                // Cut at a sentence end when there is one in the last fifth.
                var cut = text.LastIndexOfAny(['.', '!', '?', '\n'], end - 1, Math.Min(size / 5, end - start));
                if (cut > start) end = cut + 1;
            }
            yield return text[start..end];
            start = end;
        }
    }
}

/// <summary>Summarizes the chapters of a book in the background so recaps are quick later, then builds its glossary.</summary>
public class SummarizeJob(RecapService recaps, StoryService story) : IJobHandler
{
    public string Kind => JobKinds.Summarize;
    public JobLane Lane => JobLane.Ai;

    public async Task<string?> RunAsync(Job job, JobContext context, CancellationToken ct)
    {
        int? upTo = job.Input is { } input && JsonDocument.Parse(input).RootElement.TryGetProperty("upTo", out var u) ? u.GetInt32() : null;
        await recaps.SummarizeAsync(job.BookId!.Value, upTo, context, yieldToReaders: true, ct);
        await story.BuildGlossaryAsync(job.BookId!.Value, upTo, context, ct);
        return null;
    }
}

/// <summary>Makes one reader's recap.</summary>
public class RecapJob(RecapService recaps) : IJobHandler
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public string Kind => JobKinds.Recap;
    public JobLane Lane => JobLane.Ai;

    public async Task<string?> RunAsync(Job job, JobContext context, CancellationToken ct)
    {
        var spot = JsonSerializer.Deserialize<ReaderSpot>(job.Input!, Json)!;
        var result = await recaps.RecapAsync(job.BookId!.Value, spot, context, ct);
        return JsonSerializer.Serialize(result, Json);
    }
}
