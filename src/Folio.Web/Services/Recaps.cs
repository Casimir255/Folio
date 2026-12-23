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

/// <summary>What the model made of one part of a book in one reading: its summary, and its glossary notes when asked for.</summary>
public record PartReading(string? Summary, List<GlossaryNote>? Glossary);

/// <summary>
/// "Previously on…": short recaps of the story up to where a reader is, never past it. Chapter summaries
/// are made once by the local model and saved, so later recaps are quick.
/// </summary>
public class RecapService(ApplicationDbContext db, ITextGenerator ai, AiSettings settings)
{
    private const int PartTarget = 12_000;      // characters per part for PDFs (pages are grouped)
    private const int TailChars = 14_000;        // how far back in the current chapter a recap looks
    private const int MinPartChars = 400;        // title pages, copyright pages and the like are skipped
    public const int RecentParts = 3;            // parts right before the reader's spot that are always summarized

    // Everything asked about a stretch of a book starts with the same words, so that one reading of it serves every ask.
    public const string ReadSystem = "You are a careful reader who helps other readers of novels. You work only from the text you are given: nothing is added that it doesn't say, and nothing is guessed.";
    private const string SummaryStyle = "Plain prose in the past tense: name the characters and say what happened. No headings, no lists, no opinions.";
    private const string SummarySystem = "You summarize parts of novels for readers. Write plain prose in the past tense. Name the characters and say what happened. No headings, no lists, no opinions, nothing beyond the text you were given.";
    private const string RecapSystem = "You write short \"Previously on\" recaps that help a reader pick a book back up. Use only the notes and the text you are given; never guess what happens next. Plain prose, past tense, second person is not needed.";

    /// <summary>The book split into parts, in reading order, from the search index text.</summary>
    public async Task<List<BookPart>> PartsAsync(Guid bookId, CancellationToken ct = default)
    {
        var rows = new List<(string Chapter, string Href, string Text)>();
        var conn = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT Chapter, Href, Content FROM BookText WHERE {SearchIndex.RowsOfBook} ORDER BY rowid";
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

    /// <summary>Summaries made by a different model are dropped; the ordinals of the parts that have one.</summary>
    public async Task<HashSet<int>> SummarizedAsync(Guid bookId, CancellationToken ct)
    {
        await DropStaleAsync(bookId, ct);
        return (await db.ChapterSummaries.Where(s => s.BookId == bookId).Select(s => s.Ordinal).ToListAsync(ct)).ToHashSet();
    }

    private async Task<ChapterSummary> SummarizePartAsync(Guid bookId, BookPart part, CancellationToken ct)
    {
        var read = await ReadPartAsync(part, summary: true, glossary: false, ct);
        return await SaveSummaryAsync(bookId, part, read.Summary!, ct);
    }

    public async Task<ChapterSummary> SaveSummaryAsync(Guid bookId, BookPart part, string summary, CancellationToken ct)
    {
        var row = new ChapterSummary
        {
            BookId = bookId, Ordinal = part.Ordinal, Href = part.Hrefs[0], Chapter = Text.Truncate(part.Title, 200)!,
            Summary = summary, Model = (await settings.GetAsync()).ModelName,
        };
        db.ChapterSummaries.Add(row);
        await db.SaveChangesAsync(ct);
        return row;
    }

    /// <summary>
    /// Has the model read a part once and make what's asked for from that one reading, side by side: reading is
    /// most of the work, so the glossary comes almost free with the summary. A part too long for the model's window
    /// is read in a few even pieces, and the notes on the pieces are put together.
    /// </summary>
    public async Task<PartReading> ReadPartAsync(BookPart part, bool summary, bool glossary, CancellationToken ct)
    {
        var pieces = Pieces(part.Text, (await settings.GetAsync()).ContextSize - AnswerRoom);
        var notes = new List<string>();
        var entries = new List<GlossaryNote>();
        foreach (var piece in pieces)
        {
            var asks = new List<AiAsk>();
            if (summary) asks.Add(pieces.Count == 1
                ? new AiAsk($"Summarize the passage above in one paragraph of 4 to 6 sentences. {SummaryStyle}", 280)
                : new AiAsk($"Summarize the passage above in one paragraph of 3 to 5 sentences. {SummaryStyle}", 220));
            if (glossary) asks.Add(new AiAsk(StoryService.GlossaryAsk, 400));
            var answers = await ai.AskAsync(ReadSystem, $"This is from “{part.Title}”.\n\n---\n{piece}\n---", asks, ct);
            if (summary) notes.Add(Whole(answers[0].Text));
            if (glossary)
                foreach (var note in StoryService.ParseGlossary(answers[^1].Text, piece))
                    if (!entries.Any(e => string.Equals(e.Name, note.Name, StringComparison.OrdinalIgnoreCase))) entries.Add(note);
        }
        var text = !summary ? null : notes.Count == 1 ? notes[0] : Whole(await ai.CompleteAsync(SummarySystem,
            $"These are notes on consecutive passages of “{part.Title}”. Combine them into one summary of 4 to 6 sentences.\n\n" + string.Join("\n\n", notes), 280, ct));
        return new PartReading(text, glossary ? entries : null);
    }

    /// <summary>A piece of writing without the sentence it ran out of room in the middle of, when it did.</summary>
    public static string Whole(string written)
    {
        written = written.Trim();
        if (written.Length == 0 || ".!?”\"’)".Contains(written[^1])) return written;
        var end = written.LastIndexOfAny(['.', '!', '?']);
        return end > written.Length / 2 ? written[..(end + 1)] : written;
    }

    private static readonly System.Text.RegularExpressions.Regex LineBreaks = new(@"\s*\n\s*", System.Text.RegularExpressions.RegexOptions.Compiled);

    private const int AnswerRoom = 1_100;   // tokens kept free of text: the instructions, and what gets written

    /// <summary>A text in as few even pieces as fit the model, each ending at a sentence end where there is one.</summary>
    private List<string> Pieces(string text, int tokens)
    {
        tokens = Math.Max(400, tokens);
        for (var n = Math.Max(1, (ai.CountTokens(text) + tokens - 1) / tokens); ; n++)
        {
            var pieces = Chunks(text, text.Length / n + 1).ToList();
            if (n >= 64 || pieces.All(p => ai.CountTokens(p) <= tokens)) return pieces;
        }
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
        var steps = missing.Count + 1;
        var step = 0;
        foreach (var n in missing)
        {
            if (context is not null) await context.ReportAsync((double)step++ / steps, $"Reading “{parts[n].Title}”");
            have.Add(await SummarizePartAsync(bookId, parts[n], ct));
        }
        have = have.OrderBy(h => h.Ordinal).ToList();

        // The current chapter up to the reader's spot is read as it is; what came before comes from the saved notes.
        var window = (await settings.GetAsync()).ContextSize;
        var room = (int)((Math.Max(1024, window) - 700) * 3.2);   // characters of notes and text that fit, by a careful count
        var current = parts[at];
        var soFar = current.Text[..SpotOffset(current, spot)];
        var tail = soFar.Length > 300 ? soFar[^Math.Min(soFar.Length, Math.Min(TailChars, room / 2))..] : null;
        if (tail is not null && tail.Length < soFar.Length && tail.IndexOfAny(['.', '!', '?', '\n']) is >= 0 and < 400 and var cut) tail = tail[(cut + 1)..].TrimStart();
        if (have.Count == 0 && tail is null)
            return new RecapResult("You're right at the start, so there's nothing to recap yet. Enjoy the book!", current.Title, 0);

        // Older chapters in brief, recent ones in full, within the model's window.
        var notes = new List<string>();
        var budget = Math.Min(9_000, room - (tail?.Length ?? 0));
        foreach (var s in have.AsEnumerable().Reverse())
        {
            var line = $"{s.Chapter}: {s.Summary}";
            if (budget - line.Length < 0) break;
            notes.Insert(0, line);
            budget -= line.Length;
        }

        if (context is not null) await context.ReportAsync((double)step / steps, "Writing your recap");
        // Two plain jobs, written side by side: the story so far from the notes, and what has just happened from the
        // chapter's own text. Asked for both in one piece of writing, a small model mixes the two up, or copies the
        // chapter out instead of retelling it.
        var asks = new List<AiAsk>();
        if (notes.Count > 0)
            asks.Add(new AiAsk($"Here are notes on the story so far, chapter by chapter, in order:\n\n{string.Join("\n\n", notes)}\n\n" +
                (tail is null
                    ? "In 4 to 6 sentences, remind a reader who the main characters are and what has happened so far, with the most recent events in the most detail."
                    : "In 2 or 3 sentences, remind a reader who the main characters are and what has happened so far.") +
                " One paragraph. Start with \"Previously:\".", tail is null ? 260 : 150));
        if (tail is not null)
            asks.Add(new AiAsk($"This is the part of the chapter “{current.Title}” that the reader has just read, up to the very place they stopped:\n\n---\n{tail}\n---\n\n" +
                $"Retell what happens in it in {(notes.Count == 0 ? "4 to 6" : "3 or 4")} sentences of your own, in one paragraph, in the past tense, ending with the last thing that happened. " +
                "Name the characters. Do not copy sentences from the text.", notes.Count == 0 ? 260 : 190));
        var written = await ai.AskAsync(RecapSystem, "", asks, ct);
        var recap = string.Join("\n\n", written.Select(w => Whole(LineBreaks.Replace(w.Text.Trim(), " "))).Where(w => w.Length > 0));
        if (recap.Length > 0 && !recap.StartsWith("Previously", StringComparison.OrdinalIgnoreCase)) recap = "Previously: " + recap;
        return new RecapResult(recap, current.Title, notes.Count + (tail is null ? 0 : 1));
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

/// <summary>Summarizes the chapters of a book in the background so recaps are quick later, and builds its glossary from the same reading.</summary>
public class SummarizeJob(StoryService story) : IJobHandler
{
    public string Kind => JobKinds.Summarize;
    public JobLane Lane => JobLane.Ai;

    public async Task<string?> RunAsync(Job job, JobContext context, CancellationToken ct)
    {
        int? upTo = job.Input is { } input && JsonDocument.Parse(input).RootElement.TryGetProperty("upTo", out var u) ? u.GetInt32() : null;
        await story.StudyAsync(job.BookId!.Value, upTo, context, ct);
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
