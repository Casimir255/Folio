using System.Text;
using System.Text.RegularExpressions;
using Folio.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit.Abstractions;

namespace Folio.Tests;

/// <summary>One spoken stretch of a marked-up book and who says it.</summary>
public record MarkedQuote(int Start, int End, string Speaker, string Kind);

/// <summary>A character of a marked-up book and every name the book uses for them.</summary>
public record MarkedPerson(string Name, string Gender, HashSet<string> Names);

/// <summary>An answer to score: the stretch of text, who it was given to (null: nobody) and how sure that is.</summary>
public record Guess(int Start, int End, string? Speaker, string Via, double Chance = 1)
{
    /// <summary>Unsure lines are read by the plain narrator ("Only when sure" is the default).</summary>
    public bool Sure => Speaker is not null && Via != "nearby";
}

/// <summary>A novel with the speaker of every line marked by hand (see Speakers/README.md), cut into the chapters and
/// paragraphs the rules read. Positions are offsets into <see cref="Text"/>.</summary>
public sealed partial class MarkedBook
{
    public required string Name { get; init; }
    /// <summary>One of the present-day-style books written for these tests (Speakers/modern.txt), not a classic.</summary>
    public bool Modern { get; init; }
    /// <summary>In a first-person book, the character who is "I". Empty otherwise.</summary>
    public required string Narrator { get; init; }
    public required string Text { get; init; }
    public required List<MarkedQuote> Quotes { get; init; }
    public required List<MarkedPerson> People { get; init; }
    public List<List<string>> Chapters { get; } = [];
    /// <summary>For each paragraph of each chapter, where each of its characters sits in <see cref="Text"/>.</summary>
    public List<List<int[]>> Offsets { get; } = [];

    [GeneratedRegex(@"\n[ \t]*(?:\n[ \t]*)+")]
    private static partial Regex Blank();
    [GeneratedRegex(@"^\s*(?:(?:CHAPTER|Chapter|BOOK|PART)\b|[IVXLC]+\.?\s*$)")]
    private static partial Regex Heading();

    /// <summary>The classics in a folder made by Speakers/pdnc.py (when there is one), then the present-day-style scenes kept with the tests.</summary>
    public static List<MarkedBook> LoadAll(string? dir, Func<string, bool>? only = null) =>
        [.. (dir is not null && File.Exists(Path.Combine(dir, "books.tsv")) ? File.ReadAllLines(Path.Combine(dir, "books.tsv")) : []).Where(l => l.Length > 0).Select(l => l.Split('\t'))
            .Where(f => only?.Invoke(f[0]) ?? true).Select(f => Load(Path.Combine(dir!, f[0]), f[0], f.ElementAtOrDefault(1) ?? "")),
         .. LoadScenes(Path.Combine(AppContext.BaseDirectory, "Speakers", "modern.txt")).Where(b => only?.Invoke(b.Name) ?? true)];

    /// <summary>The present-day-style scenes: "speakers|paragraph" lines, see the top of Speakers/modern.txt.</summary>
    public static List<MarkedBook> LoadScenes(string file)
    {
        var books = new List<MarkedBook>();
        string? name = null, narrator = null;
        List<MarkedPerson> people = [];
        var text = new StringBuilder();
        List<MarkedQuote> quotes = [];
        var chapter = 0;
        void End()
        {
            if (name is null) return;
            var book = new MarkedBook { Name = name, Narrator = narrator!, Text = text.ToString(), Quotes = quotes, People = people, Modern = true };
            book.Split();
            books.Add(book);
        }
        foreach (var line in File.ReadAllLines(file))
        {
            if (line.Length == 0 || line[0] == '#') continue;
            if (line.StartsWith("= ", StringComparison.Ordinal))
            {
                End();
                var parts = line[2..].Split('|').Select(p => p.Trim()).ToArray();
                (name, narrator, text, quotes, chapter) = (parts[0], parts[1], new StringBuilder(), [], 0);
                people = [.. parts[2].Split(';').Select(p => Regex.Match(p.Trim(), @"^(.*?) \((\w)\)(?: = (.*))?$"))
                    .Select(m => new MarkedPerson(m.Groups[1].Value, m.Groups[2].Value.ToUpperInvariant(), [.. m.Groups[3].Value.Split(',', StringSplitOptions.RemoveEmptyEntries).Append(m.Groups[1].Value).Select(n => Plain(n.Trim()))]))];
                continue;
            }
            if (line == "==") { text.Append($"CHAPTER {++chapter}\n\n"); continue; }
            var bar = line.IndexOf('|');
            var who = line[..bar].Split(',', StringSplitOptions.RemoveEmptyEntries);
            var para = line[(bar + 1)..];
            var spans = Dialogue.Quotes(para);
            if (who.Length > 0 && spans.Count == 0) throw new InvalidDataException($"No speech in: {para}");
            for (var i = 0; i < spans.Count && who.Length > 0; i++)
            {
                var speaker = who[Math.Min(i, who.Length - 1)].Trim();
                if (speaker != "-") quotes.Add(new MarkedQuote(text.Length + spans[i].Start, text.Length + spans[i].End, speaker, "Modern"));
            }
            text.Append(para).Append("\n\n");
        }
        End();
        return books;
    }

    public static MarkedBook Load(string dir, string name, string narrator)
    {
        var book = new MarkedBook
        {
            Name = name,
            Narrator = narrator,
            Text = File.ReadAllText(Path.Combine(dir, "text.txt")),
            Quotes = [.. File.ReadAllLines(Path.Combine(dir, "quotes.tsv")).Where(l => l.Length > 0).Select(l => l.Split('\t'))
                .Select(f => new MarkedQuote(int.Parse(f[0]), int.Parse(f[1]), f[2], f[3])).OrderBy(q => q.Start)],
            People = [.. File.ReadAllLines(Path.Combine(dir, "people.tsv")).Where(l => l.Length > 0).Select(l => l.Split('\t'))
                .Select(f => new MarkedPerson(f[0], f[1], [.. f[2].Split('|', StringSplitOptions.RemoveEmptyEntries).Append(f[0]).Select(Plain)]))],
        };
        book.Split();
        return book;
    }

    /// <summary>Blank lines end a paragraph and chapter headings start a chapter. Line breaks inside a paragraph become
    /// spaces and the _underscores_ plain-text books use for italics are dropped, as an EPUB would show the page.</summary>
    private void Split()
    {
        var at = 0;
        void Add(int start, int end)
        {
            while (start < end && char.IsWhiteSpace(Text[start])) start++;
            while (end > start && char.IsWhiteSpace(Text[end - 1])) end--;
            if (start == end) return;
            if (Chapters.Count == 0 || Heading().IsMatch(Text.AsSpan(start, Math.Min(end - start, 60)))) { Chapters.Add([]); Offsets.Add([]); }
            var text = new StringBuilder(end - start);
            var map = new List<int>(end - start);
            for (var i = start; i < end; i++)
            {
                if (Text[i] == '_') continue;
                text.Append(Text[i] is '\n' or '\r' ? ' ' : Text[i]);
                map.Add(i);
            }
            Chapters[^1].Add(text.ToString());
            Offsets[^1].Add([.. map]);
        }
        foreach (Match blank in Blank().Matches(Text)) { Add(at, blank.Index); at = blank.Index + blank.Length; }
        Add(at, Text.Length);
    }

    private static readonly HashSet<string> Titles = ["mr", "mrs", "miss", "ms", "dr", "sir", "lady", "lord", "the", "a", "an"];

    public static string Plain(string name) =>
        string.Join(' ', name.ToLowerInvariant().Replace('’', '\'').Replace(".", "").Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private Dictionary<string, int>? spoken;

    /// <summary>Is the name the rules gave the marked speaker's? "" is the book's own "I". A name several characters
    /// share ("Bennet") only counts for the one of them who speaks most, as that is whose voice it would get.</summary>
    public bool Same(string ours, string marked)
    {
        var theirs = People.Where(p => p.Name == marked || p.Names.Contains(Plain(marked))).ToList();
        if (ours.Length == 0) return Narrator.Length > 0 && theirs.Any(p => p.Name == Narrator);
        var plain = Plain(ours);
        if (theirs.Count == 0) return plain == Plain(marked);
        if (theirs.Any(p => p.Names.Contains(plain))) return true;
        // "Sherlock" for "Sherlock Holmes": every word of ours, titles aside, is in one of their names.
        var words = plain.Split(' ').Where(w => !Titles.Contains(w)).ToArray();
        if (words.Length == 0) return false;
        bool Fits(MarkedPerson p) => p.Names.Any(n => words.All(n.Split(' ').Contains));
        if (!theirs.Any(Fits)) return false;
        spoken ??= Quotes.GroupBy(q => q.Speaker).ToDictionary(g => g.Key, g => g.Count());
        int Lines(MarkedPerson p) => spoken.Where(kv => kv.Key == p.Name || p.Names.Contains(Plain(kv.Key))).Sum(kv => kv.Value);
        var most = People.Where(p => Fits(p) || p.Names.Contains(plain)).MaxBy(Lines);
        return most is not null && theirs.Contains(most);
    }
}

/// <summary>How well a set of answers matches a marked-up book. A line is right, wrong, or left to the narrator.</summary>
public sealed class Score
{
    public int Lines, Right, Wrong, Unsure, Missed, Stray;
    /// <summary>Unsure lines whose best guess would have been right or wrong, to see what a guess is worth.</summary>
    public int GuessRight, GuessWrong;
    public Dictionary<string, (int Right, int Wrong)> ByVia { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, (int Right, int Wrong, int Unsure)> ByKind { get; } = new(StringComparer.Ordinal);
    public List<string> Mistakes { get; } = [];
    public List<string> Left { get; } = [];

    /// <summary>Share of the lines that got a character's voice.</summary>
    public double Sure => Lines == 0 ? 0 : (Right + Wrong) / (double)Lines;
    /// <summary>Of those, the share that got the right one.</summary>
    public double Precision => Right + Wrong == 0 ? 1 : Right / (double)(Right + Wrong);

    public void Add(Score other)
    {
        Lines += other.Lines; Right += other.Right; Wrong += other.Wrong; Unsure += other.Unsure; Missed += other.Missed; Stray += other.Stray;
        GuessRight += other.GuessRight; GuessWrong += other.GuessWrong;
        foreach (var (k, v) in other.ByVia) { var mine = ByVia.GetValueOrDefault(k); ByVia[k] = (mine.Right + v.Right, mine.Wrong + v.Wrong); }
        foreach (var (k, v) in other.ByKind) { var mine = ByKind.GetValueOrDefault(k); ByKind[k] = (mine.Right + v.Right, mine.Wrong + v.Wrong, mine.Unsure + v.Unsure); }
    }

    public static Score Of(MarkedBook book, List<Guess> guesses)
    {
        var score = new Score();
        guesses = [.. guesses.OrderBy(g => g.Start)];
        var used = new bool[guesses.Count];
        var from = 0;
        foreach (var quote in book.Quotes)
        {
            score.Lines++;
            while (from < guesses.Count && guesses[from].End <= quote.Start) from++;
            // The answer that covers most of this line.
            var best = -1; var most = 0;
            for (var i = from; i < guesses.Count && guesses[i].Start < quote.End; i++)
            {
                var overlap = Math.Min(guesses[i].End, quote.End) - Math.Max(guesses[i].Start, quote.Start);
                if (overlap > most) { most = overlap; best = i; }
            }
            var kind = score.ByKind.GetValueOrDefault(quote.Kind);
            if (best < 0 || most * 2 < Math.Min(quote.End - quote.Start, guesses[best].End - guesses[best].Start))
            {
                score.Missed++; score.Unsure++;
                score.ByKind[quote.Kind] = (kind.Right, kind.Wrong, kind.Unsure + 1);
                continue;
            }
            used[best] = true;
            var guess = guesses[best];
            var right = guess.Speaker is not null && book.Same(guess.Speaker, quote.Speaker);
            // The narrator's voice on someone's line is the same as leaving it to the narrator: no voice, not a wrong one.
            if (!guess.Sure || (guess.Speaker!.Length == 0 && !right))
            {
                score.Unsure++;
                score.Left.Add($"{book.Name} @{quote.Start} [{quote.Kind}] {(guess.Speaker is null ? "?" : guess.Speaker.Length == 0 ? "(narrator)" : guess.Speaker)} {guess.Chance:0.00} ≠ {quote.Speaker}: {book.Text[quote.Start..Math.Min(quote.End, quote.Start + 60)].ReplaceLineEndings(" ")}");
                if (guess.Speaker is { Length: > 0 }) { if (right) score.GuessRight++; else score.GuessWrong++; }
                score.ByKind[quote.Kind] = (kind.Right, kind.Wrong, kind.Unsure + 1);
                continue;
            }
            var via = score.ByVia.GetValueOrDefault(guess.Via);
            if (right) { score.Right++; score.ByVia[guess.Via] = (via.Right + 1, via.Wrong); score.ByKind[quote.Kind] = (kind.Right + 1, kind.Wrong, kind.Unsure); }
            else
            {
                score.Wrong++; score.ByVia[guess.Via] = (via.Right, via.Wrong + 1); score.ByKind[quote.Kind] = (kind.Right, kind.Wrong + 1, kind.Unsure);
                var text = book.Text[quote.Start..quote.End].ReplaceLineEndings(" ");
                score.Mistakes.Add($"{book.Name} @{quote.Start} [{guess.Via}] {(guess.Speaker!.Length == 0 ? "(narrator)" : guess.Speaker)} ≠ {quote.Speaker}: {(text.Length > 70 ? text[..70] + "…" : text)}");
            }
        }
        // Words given a character's voice that the book doesn't mark as anyone's speech.
        for (var i = 0; i < guesses.Count; i++) if (!used[i] && guesses[i].Sure && guesses[i].Speaker!.Length > 0) score.Stray++;
        return score;
    }
}

public static class SpeakerScore
{
    /// <summary>The answers the reader would use for a book: the rules' lines, looked up the way listen.js does.</summary>
    public static List<Guess> Rules(MarkedBook book, IReadOnlyDictionary<string, int>? names = null)
    {
        var placed = new List<List<RuleQuote>>();
        var found = SpeechRules.ResolveBook(book.Chapters, names, placed);
        var guesses = new List<Guess>();
        for (var c = 0; c < placed.Count; c++)
        {
            string? previous = null;
            foreach (var q in placed[c])
            {
                var key = Dialogue.Key(q.Text);
                var answer = found.Lines.GetValueOrDefault(key) ?? found.Context.GetValueOrDefault(SpeechRules.ContextKey(key, previous));
                previous = key;
                var map = book.Offsets[c][q.Paragraph];
                guesses.Add(new Guess(map[q.Start], map[q.End - 1] + 1, answer?[0], answer?[2] ?? "", q.Chance));
            }
        }
        return guesses;
    }

    public static string Report(IEnumerable<(string Name, Score Score)> rows, Score total, Score? modern = null)
    {
        static string Pct(double share) => $"{share * 100:0.0}%";
        var text = new StringBuilder();
        text.AppendLine("| Book | Lines | Given a voice | Right voice | Wrong | Left to narrator |");
        text.AppendLine("|---|--:|--:|--:|--:|--:|");
        foreach (var (name, s) in rows.Append(("**Classics**", total)).Concat(modern is null ? [] : [("**Present-day style**", modern)]))
            text.AppendLine($"| {name} | {s.Lines} | {Pct(s.Sure)} | {Pct(s.Precision)} | {s.Wrong} | {s.Unsure} |");
        text.AppendLine().AppendLine("| How it was placed | Lines | Right |").AppendLine("|---|--:|--:|");
        foreach (var (via, (right, wrong)) in total.ByVia.OrderByDescending(v => v.Value.Right + v.Value.Wrong))
            text.AppendLine($"| {(via.Length == 0 ? "(other)" : via)} | {right + wrong} | {Pct(right / (double)(right + wrong))} |");
        text.AppendLine().AppendLine("| Kind of line | Lines | Given a voice | Right voice |").AppendLine("|---|--:|--:|--:|");
        foreach (var (kind, (right, wrong, unsure)) in total.ByKind.OrderBy(k => k.Key, StringComparer.Ordinal))
            text.AppendLine($"| {kind} | {right + wrong + unsure} | {Pct((right + wrong) / (double)(right + wrong + unsure))} | {Pct(right + wrong == 0 ? 1 : right / (double)(right + wrong))} |");
        text.AppendLine().AppendLine($"Lines not found as speech: {total.Missed}. Words voiced that aren't marked as speech: {total.Stray}. " +
            $"Unsure guesses that would have been right: {total.GuessRight} of {total.GuessRight + total.GuessWrong}.");
        return text.ToString();
    }
}

/// <summary>Who-says-what, scored against novels with every speaker marked by hand.</summary>
public class SpeakerScoreTests(ITestOutputHelper output)
{
    private static (List<(string, Score)> Rows, Score Total, Score Modern) Run(List<MarkedBook> books, Func<MarkedBook, List<Guess>> answer)
    {
        var rows = new List<(string, Score)>();
        var (classics, modern) = (new Score(), new Score());
        foreach (var book in books)
        {
            var score = Score.Of(book, answer(book));
            rows.Add((book.Name, score));
            var total = book.Modern ? modern : classics;
            total.Add(score);
            total.Mistakes.AddRange(score.Mistakes);
            total.Left.AddRange(score.Left);
        }
        return (rows, classics, modern);
    }

    /// <summary>The present-day-style scenes kept with the tests. The floors sit just under today's numbers: a rule
    /// change that gives fewer lines a voice, or more of them the wrong one, fails here.</summary>
    [Fact]
    public void The_rules_hold_their_score_on_the_present_day_scenes()
    {
        var (rows, total, modern) = Run(MarkedBook.LoadAll(null), b => SpeakerScore.Rules(b));
        output.WriteLine(SpeakerScore.Report(rows, total, modern));
        Assert.True(modern.Lines > 200, "the scenes are missing");
        // 2026-12: 53.1% of the lines given a voice, and 95.6% of those the right one.
        Assert.True(modern.Precision >= 0.94, $"right voice {modern.Precision:P1}");
        Assert.True(modern.Sure >= 0.50, $"given a voice {modern.Sure:P1}");
    }

    /// <summary>The whole corpus, when it's on this machine: FOLIO_SCORE_BOOKS is a folder made by Speakers/pdnc.py,
    /// FOLIO_SCORE_DATA a Folio data folder with the name finder's model (optional), FOLIO_SCORE_OUT where to write.</summary>
    [Fact]
    public async Task Whole_books_are_scored_when_asked()
    {
        if (Environment.GetEnvironmentVariable("FOLIO_SCORE_BOOKS") is not { Length: > 0 } dir) return;
        var books = MarkedBook.LoadAll(dir);
        var names = new Dictionary<string, IReadOnlyDictionary<string, int>>();
        if (Environment.GetEnvironmentVariable("FOLIO_SCORE_DATA") is { Length: > 0 } data)
        {
            using var finder = new OnnxNameFinder(Options.Create(new FolioOptions { DataPath = data }), null!, NullLogger<OnnxNameFinder>.Instance);
            foreach (var book in books) names[book.Name] = await finder.FindAsync([.. book.Chapters.SelectMany(c => c)], null, default);
        }
        var (rows, total, modern) = Run(books, b => SpeakerScore.Rules(b, names.GetValueOrDefault(b.Name)));
        var report = SpeakerScore.Report(rows, total, modern);
        total.Mistakes.AddRange(modern.Mistakes);
        total.Left.AddRange(modern.Left);
        output.WriteLine(report);
        if (Environment.GetEnvironmentVariable("FOLIO_SCORE_OUT") is { Length: > 0 } file)
        {
            File.WriteAllText(file, report);
            File.WriteAllLines(Path.ChangeExtension(file, ".mistakes.txt"), total.Mistakes);
            File.WriteAllLines(Path.ChangeExtension(file, ".left.txt"), total.Left);
        }
        // With all 28 novels there and no name finder (2026-12: 50.2% given a voice, 96.3% of those right).
        if (total.Lines < 48000 || names.Count > 0) return;
        Assert.True(total.Precision >= 0.955, $"classics, right voice {total.Precision:P1}");
        Assert.True(total.Sure >= 0.49, $"classics, given a voice {total.Sure:P1}");
    }
}
