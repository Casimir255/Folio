using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Services;

/// <summary>One line of dialogue the local model labelled: who says it and how.</summary>
public record SpokenLine(string Speaker, string Tone);

/// <summary>What the model made of a character's voice, for automatic casting.</summary>
public record CharacterVoice(string Name, int Lines, string? Gender, string? Age, string? Voice);

public record PronunciationTip(string Word, string Say);

/// <summary>
/// Quotes in plain text, split the same way as the reader's speakers.js does, with the same stable key,
/// so labels made here line up with the passages the reader speaks.
/// </summary>
public static partial class Dialogue
{
    private static readonly Dictionary<char, char> Open = new() { ['“'] = '”', ['"'] = '"', ['«'] = '»', ['„'] = '“', ['‘'] = '’' };

    /// <summary>The quoted runs of a paragraph, as (start, end) offsets, quote marks included.</summary>
    public static List<(int Start, int End)> Quotes(string text)
    {
        var quotes = new List<(int, int)>();
        var i = 0;
        while (i < text.Length)
        {
            var ch = text[i];
            if (!Open.TryGetValue(ch, out var close) || (ch == '‘' && i > 0 && !" \t\n(—–-".Contains(text[i - 1]))) { i++; continue; }
            var j = i + 1;
            for (; j < text.Length; j++)
            {
                if (text[j] != close) continue;
                if (close == '’' && j + 1 < text.Length && char.IsLetter(text[j + 1])) continue;
                break;
            }
            var end = Math.Min(text.Length, j + 1);
            if (text.AsSpan(i, end - i).ContainsAnyExcept(" \t\n“”\"'‘’«»„.,!?—–-…")) quotes.Add((i, end));
            i = end;
        }
        return quotes;
    }

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex NotWord();

    /// <summary>Same as quoteKey() in speakers.js: FNV-1a of the lower-cased words, in base 36, then the length.</summary>
    public static string Key(string quote)
    {
        var t = NotWord().Replace(quote.ToLowerInvariant(), " ").Trim();
        if (t.Length > 120) t = t[..120];
        var h = 2166136261u;
        foreach (var c in t) { h ^= c; h = unchecked(h * 16777619u); }
        return Base36(h) + "." + t.Length;
    }

    private static string Base36(uint n)
    {
        if (n == 0) return "0";
        var sb = new StringBuilder();
        while (n > 0) { sb.Insert(0, "0123456789abcdefghijklmnopqrstuvwxyz"[(int)(n % 36)]); n /= 36; }
        return sb.ToString();
    }
}

/// <summary>
/// Local-model help for listen mode, made once per book in the background and shared by its readers:
/// who speaks each line the rules couldn't place (and how: angry, whispered…), what the main characters
/// sound like (for automatic voices), and how to say unusual names.
/// </summary>
public partial class ListenAiService(ApplicationDbContext db, ITextGenerator ai, AiSettings settings, BookStorage storage, ILogger<ListenAiService> logger)
{
    public const string SpeakersKind = "speakers", CharactersKind = "characters", PronounceKind = "pronounce";
    public static readonly string[] Tones = ["neutral", "angry", "shouting", "whisper", "excited", "sad", "fearful", "laughing"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private const string SpeakerSystem = "You label dialogue in novels. For each numbered quote, say which character speaks it and the tone it is said in. " +
        "Use the character's name exactly as the text writes it. If the text doesn't make the speaker clear, write unknown. Never invent names. " +
        "Answer only with one line per quote: number | speaker | tone. Tone is one of: neutral, angry, shouting, whisper, excited, sad, fearful, laughing. " +
        "Most lines are neutral: only use another tone when the text shows it, such as \"she shouted\", \"he whispered\", tears, laughter or an exclamation mark.";

    /// <summary>Labels every chapter not labelled yet, then describes the main characters and finds names to pronounce.</summary>
    public async Task AnalyzeAsync(Book book, JobContext? context, CancellationToken ct)
    {
        if (book.Format != BookFormat.Epub) throw new InvalidOperationException("Speaker detection works with EPUB books.");
        var model = (await settings.GetAsync()).ModelName;
        await db.BookInsights.Where(i => i.BookId == book.Id && i.Model != model).ExecuteDeleteAsync(ct);

        var chapters = new List<(string Href, string Chapter, List<string> Paragraphs)>();
        await foreach (var c in EpubHandler.ReadParagraphsAsync(storage.BookPath(book.Id, book.Format)).WithCancellation(ct)) chapters.Add(c);
        var done = (await db.BookInsights.Where(i => i.BookId == book.Id && i.Kind == SpeakersKind).Select(i => i.Key).ToListAsync(ct)).ToHashSet();
        var names = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var json in await db.BookInsights.Where(i => i.BookId == book.Id && i.Kind == SpeakersKind).Select(i => i.Json).ToListAsync(ct))
            Count(names, JsonSerializer.Deserialize<Dictionary<string, SpokenLine>>(json, Json)!);

        var (people, _) = await FindNamesJob.LoadAsync(db, book.Id, ct);
        var rules = SpeechRules.Context.Learn(chapters.SelectMany(c => c.Paragraphs), people);
        var steps = chapters.Count + 2;
        for (var c = 0; c < chapters.Count; c++)
        {
            var (href, title, paras) = chapters[c];
            if (done.Contains(href)) continue;
            if (context is not null)
            {
                if (await context.UrgentWaitingAsync()) throw JobContext.Yield();
                await context.ReportAsync((double)c / steps, $"Finding speakers in “{title}” ({c + 1} of {chapters.Count})");
            }
            var lines = await LabelChapterAsync(paras, names, ct, rules);
            Count(names, lines);
            db.BookInsights.Add(new BookInsight { BookId = book.Id, Kind = SpeakersKind, Key = Truncate(href, 300), Json = JsonSerializer.Serialize(lines, Json), Model = model });
            await db.SaveChangesAsync(ct);
        }

        if (context is not null) await context.ReportAsync((double)chapters.Count / steps, "Picturing the main characters' voices");
        var cast = await DescribeCharactersAsync(chapters, names, ct);
        await SaveAsync(book.Id, CharactersKind, cast, model, ct);

        if (context is not null) await context.ReportAsync((double)(chapters.Count + 1) / steps, "Finding names that are hard to say");
        var tips = await SuggestPronunciationsAsync(chapters, names, ct);
        await SaveAsync(book.Id, PronounceKind, tips, model, ct);
    }

    /// <summary>
    /// A book's cast (saved per reader) without what was found automatically: the scanned character list and
    /// their genders. keepChoices keeps the voices you picked, your line fixes and your settings; otherwise those go too.
    /// </summary>
    public static string ForgetFound(string json, bool keepChoices)
    {
        if (System.Text.Json.Nodes.JsonNode.Parse(json) is not System.Text.Json.Nodes.JsonObject o) return "{}";
        foreach (var k in new[] { "scan", "gender", "scanned" }) o.Remove(k);
        if (!keepChoices) foreach (var k in new[] { "characters", "fixes" }) o.Remove(k);
        return o.ToJsonString();
    }

    private static void Count(Dictionary<string, int> names, Dictionary<string, SpokenLine> lines)
    {
        foreach (var l in lines.Values) if (l.Speaker.Length > 0) names[l.Speaker] = names.GetValueOrDefault(l.Speaker) + 1;
    }

    private async Task SaveAsync<T>(Guid bookId, string kind, T value, string model, CancellationToken ct)
    {
        await db.BookInsights.Where(i => i.BookId == bookId && i.Kind == kind).ExecuteDeleteAsync(ct);
        db.BookInsights.Add(new BookInsight { BookId = bookId, Kind = kind, Key = "", Json = JsonSerializer.Serialize(value, Json), Model = model });
        await db.SaveChangesAsync(ct);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    private const int BatchQuotes = 6;        // unplaced lines the model labels at once
    private const int ParaChars = 900;        // a long paragraph is cut to the part around its quotes

    /// <summary>
    /// Who says each quote in a chapter: quote key → speaker and tone. The rules place what they can (tags,
    /// beats, turns); the model only sees the lines left over, a few at a time with the paragraphs around
    /// them and a short list of who could be speaking. A batch that fails is skipped, not the book.
    /// </summary>
    public async Task<Dictionary<string, SpokenLine>> LabelChapterAsync(List<string> paras, Dictionary<string, int> known, CancellationToken ct,
        SpeechRules.Context? rules = null)
    {
        var result = new Dictionary<string, SpokenLine>();
        var quotes = SpeechRules.Resolve(paras, known.Keys, rules);
        foreach (var q in quotes.Where(q => q.Speaker is not null))
            result[Dialogue.Key(q.Text)] = new SpokenLine(q.Speaker!, q.Tone);

        var open = quotes.Where(q => q.Speaker is null).ToList();
        var i = 0;
        while (i < open.Count)
        {
            // Lines close together go in one batch.
            var batch = new List<RuleQuote> { open[i++] };
            while (i < open.Count && batch.Count < BatchQuotes && open[i].Paragraph - batch[0].Paragraph <= 8) batch.Add(open[i++]);
            try { await LabelBatchAsync(paras, quotes, batch, known, result, ct); }
            catch (Exception e) when (e is not OperationCanceledException and not AiNotReadyException and not JobYieldException)
            {
                logger.LogWarning(e, "Skipped {Count} lines the model couldn't label", batch.Count);
            }
        }
        return result;
    }

    private async Task LabelBatchAsync(List<string> paras, List<RuleQuote> all, List<RuleQuote> batch, Dictionary<string, int> known,
        Dictionary<string, SpokenLine> result, CancellationToken ct)
    {
        int first = Math.Max(0, batch[0].Paragraph - 2), last = Math.Min(paras.Count - 1, batch[^1].Paragraph + 1);
        var text = new StringBuilder();
        for (var p = first; p <= last; p++)
        {
            var para = paras[p];
            var marks = batch.Where(q => q.Paragraph == p).OrderBy(q => q.Start).ToList();
            // Keep long paragraphs short: the text around the marked quotes, or the start when none are marked.
            int from = 0, to = para.Length;
            if (para.Length > ParaChars)
            {
                if (marks.Count > 0) { from = Math.Max(0, marks[0].Start - 250); to = Math.Min(para.Length, Math.Max(marks[^1].End + 250, from + ParaChars)); }
                else to = ParaChars;
            }
            var line = new StringBuilder(from > 0 ? "…" : "");
            var at = from;
            foreach (var q in marks)
            {
                if (q.Start < at || q.End > to) continue;
                line.Append(para, at, q.Start - at).Append($"[Q{batch.IndexOf(q) + 1}]").Append(para, q.Start, q.End - q.Start);
                at = q.End;
            }
            line.Append(para, at, to - at);
            if (to < para.Length) line.Append('…');
            text.Append(line).Append("\n\n");
        }
        var window = text.ToString();

        // Who could be speaking: people the rules placed nearby, then known speakers named in the window.
        var nearby = all.Where(q => q.Speaker is not null && Math.Abs(q.Paragraph - batch[0].Paragraph) <= 12).Select(q => q.Speaker!);
        var named = known.Keys.Where(k => window.Contains(k, StringComparison.Ordinal));
        var candidates = nearby.Concat(named).Distinct().Take(8).ToList();
        if (candidates.Count == 0) candidates = known.OrderByDescending(k => k.Value).Take(6).Select(k => k.Key).ToList();

        var prompt = (candidates.Count > 0 ? $"Possible speakers: {string.Join(", ", candidates)}. Pick one of them, another character named in the text, or unknown.\n\n" : "") +
            $"Text:\n{window.Trim()}\n\nLabel Q1 to Q{batch.Count}, one line each: number | speaker | tone";
        var reply = await ai.CompleteAsync(SpeakerSystem, prompt, 12 * batch.Count + 16, ct);
        var allowed = new Dictionary<string, int>(known);
        foreach (var c in candidates) allowed.TryAdd(c, 0);
        foreach (var (n, speaker, tone) in ParseLabels(reply))
        {
            if (n < 1 || n > batch.Count) continue;
            var q = batch[n - 1];
            var name = CleanSpeaker(speaker, window, allowed);
            if (name is null) continue;
            var para = paras[q.Paragraph];
            var around = para[Math.Max(0, q.Start - 60)..Math.Min(para.Length, q.End + 90)];
            result[Dialogue.Key(q.Text)] = new SpokenLine(name, q.Tone != "neutral" ? q.Tone : CheckTone(tone, around));
        }
    }

    private static readonly Dictionary<string, Regex> ToneCues = new()
    {
        ["angry"] = new(@"!|snap|growl|snarl|angr|furious|rage|hiss|glar|spat|bark", RegexOptions.IgnoreCase),
        ["shouting"] = new(@"!|shout|yell|scream|roar|bellow|cried out|hollered", RegexOptions.IgnoreCase),
        ["whisper"] = new(@"whisper|murmur|breath|under (his|her|their) breath|softly|hush|quietly|mutter", RegexOptions.IgnoreCase),
        ["excited"] = new(@"!|excit|eager|beam|thrill|delight", RegexOptions.IgnoreCase),
        ["sad"] = new(@"\bsob|tear|wept|weep|\bsad|sigh|grief|mourn|choked", RegexOptions.IgnoreCase),
        ["fearful"] = new(@"fear|afraid|trembl|shak|stammer|stutter|scared|terrif|panic", RegexOptions.IgnoreCase),
        ["laughing"] = new(@"laugh|chuckl|giggl|grin|snicker|cackl", RegexOptions.IgnoreCase),
    };

    /// <summary>A small model hears moods everywhere: keep one only when the text near the quote backs it up.</summary>
    public static string CheckTone(string tone, string around) =>
        ToneCues.TryGetValue(tone, out var cue) && cue.IsMatch(around) ? tone : "neutral";

    [GeneratedRegex(@"^\W*Q?(\d+)\W*[|:\-–]\s*([^|]+?)\s*(?:\|\s*([A-Za-z]+))?\s*$", RegexOptions.Multiline)]
    private static partial Regex LabelLine();

    public static IEnumerable<(int N, string Speaker, string Tone)> ParseLabels(string reply)
    {
        foreach (Match m in LabelLine().Matches(reply))
            yield return (int.Parse(m.Groups[1].Value), m.Groups[2].Value.Trim().Trim('"', '*', '.'), m.Groups[3].Success ? m.Groups[3].Value.ToLowerInvariant() : "neutral");
    }

    private static readonly HashSet<string> NotSpeakers = new(StringComparer.OrdinalIgnoreCase)
    {
        "unknown", "narrator", "none", "n/a", "na", "nobody", "someone", "he", "she", "they", "i", "we", "you", "it", "unclear", "unnamed", "voice", "speaker",
    };

    /// <summary>A name the model gave, if it's one the text actually uses (so made-up names are dropped).</summary>
    public static string? CleanSpeaker(string speaker, string window, Dictionary<string, int> known)
    {
        var s = Regex.Replace(Regex.Replace(speaker, @"\s+", " ").Trim(), @"['’]s$", "");
        if (s.Length is < 2 or > 40 || NotSpeakers.Contains(s)) return null;
        var same = known.Keys.FirstOrDefault(k => string.Equals(k, s, StringComparison.OrdinalIgnoreCase));
        if (same is not null) return same;
        return char.IsUpper(s[0]) && window.Contains(s, StringComparison.Ordinal) ? s : null;
    }

    private const string CastingSystem = "You help cast voice actors for audiobooks. From a few passages about a character, describe how they should sound. " +
        "Answer with exactly one line: gender | age | voice. gender is male, female or unknown. age is child, young, adult or old. " +
        "voice is one or two words such as deep, gravelly, bright, soft, warm, crisp, gentle, harsh, husky.";

    /// <summary>The main speakers (most lines first) with what the model thinks they sound like.</summary>
    private async Task<List<CharacterVoice>> DescribeCharactersAsync(List<(string Href, string Chapter, List<string> Paragraphs)> chapters, Dictionary<string, int> names, CancellationToken ct)
    {
        var main = names.Where(n => n.Value >= 3).OrderByDescending(n => n.Value).Take(12).ToList();
        var all = chapters.SelectMany(c => c.Paragraphs).ToList();
        var cast = new List<CharacterVoice>();
        foreach (var (name, lines) in main)
        {
            // The first few paragraphs that mention them: where books usually describe a character.
            var first = name.Split(' ')[0];
            var mentions = all.Where(p => p.Contains(first, StringComparison.Ordinal)).Take(5).Select(p => p.Length > 500 ? p[..500] + "…" : p).ToList();
            if (mentions.Count == 0) { cast.Add(new CharacterVoice(name, lines, null, null, null)); continue; }
            var reply = await ai.CompleteAsync(CastingSystem, $"Character: {name}\n\nPassages:\n{string.Join("\n\n", mentions)}\n\nAnswer: gender | age | voice", 24, ct);
            var parts = reply.Split('\n')[0].Split('|').Select(x => x.Trim().ToLowerInvariant().Trim('.', '*')).ToArray();
            string? Pick(int i, params string[] allowed) => parts.Length > i && allowed.Contains(parts[i]) ? parts[i] : null;
            var voice = parts.Length > 2 && Regex.IsMatch(parts[2], @"^[a-z][a-z ,-]{1,30}$") ? parts[2] : null;
            cast.Add(new CharacterVoice(name, lines, Pick(0, "male", "female"), Pick(1, "child", "young", "adult", "old"), voice));
        }
        return cast;
    }

    private const string PronounceSystem = "You help audiobook narrators say unusual names. For each name, give a simple English respelling with hyphens between syllables " +
        "and the stressed syllable in capitals, for example: Hermione -> her-MY-oh-nee, Daenerys -> deh-NAIR-iss. " +
        "If an English speaker would say it correctly without help (Martha, Tom, Abbott, Lily, ordinary words), write ok. Most names are ok. " +
        "Answer only with lines: name -> respelling or ok. Example:\nMartha -> ok\nHermione -> her-MY-oh-nee\nLily -> ok\nSiobhan -> shiv-AWN";

    [GeneratedRegex(@"\b([A-Z][a-z]{3,}(?:[’'][A-Za-z]+)?)\b")]
    private static partial Regex CapitalWord();

    private static readonly HashSet<string> CommonWords = new(StringComparer.Ordinal)
    {
        "That", "This", "There", "Then", "They", "Their", "What", "When", "Where", "Which", "While", "With", "Would", "Could", "Should", "After", "Before",
        "Chapter", "Part", "Book", "Some", "Even", "Just", "Still", "Only", "Perhaps", "Maybe", "Yes", "Well", "Once", "Every", "Nothing", "Something", "Everyone",
        "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday", "January", "February", "March", "April", "June", "July", "August",
        "September", "October", "November", "December", "Mister", "Lady", "Lord", "Sir", "Captain", "Doctor", "Professor", "King", "Queen", "Prince", "Princess",
        "Mother", "Father", "God", "Christmas", "English", "London", "America", "Inside", "Outside", "Later", "Again", "Because", "Though", "Although",
        "Into", "From", "About", "Over", "Under", "Never", "Always", "Nobody", "Somebody", "Anyway", "Instead", "Besides", "Meanwhile", "Suddenly",
    };

    /// <summary>Respellings for names the voice may get wrong: character names and other capitalised words the book repeats.</summary>
    private async Task<List<PronunciationTip>> SuggestPronunciationsAsync(List<(string Href, string Chapter, List<string> Paragraphs)> chapters, Dictionary<string, int> names, CancellationToken ct)
    {
        var text = string.Join("\n", chapters.SelectMany(c => c.Paragraphs));
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (Match m in CapitalWord().Matches(text)) counts[m.Value] = counts.GetValueOrDefault(m.Value) + 1;
        var candidates = names.Keys.SelectMany(n => n.Split(' ')).Where(w => w.Length >= 4 && char.IsUpper(w[0]))
            .Concat(counts.Where(c => c.Value >= 3).OrderByDescending(c => c.Value).Select(c => c.Key))
            .Distinct().Where(w => !CommonWords.Contains(w) && LooksUnusual(w) && IsNameOnly(w, text)).Take(30).ToList();
        if (candidates.Count == 0) return [];
        var reply = await ai.CompleteAsync(PronounceSystem, string.Join("\n", candidates), 12 * candidates.Count + 20, ct);
        var tips = new List<PronunciationTip>();
        foreach (var line in reply.Split('\n'))
        {
            var m = Regex.Match(line, @"^\W*([A-Z][\p{L}’'-]+)\s*(?:->|→|:|=|–|-)\s*([A-Za-z][A-Za-z -]{1,40}?)\s*\.?$");
            if (!m.Success || !candidates.Contains(m.Groups[1].Value)) continue;
            var say = m.Groups[2].Value.Trim();
            if (say.Equals("ok", StringComparison.OrdinalIgnoreCase) || !say.Contains('-')) continue;
            // A respelling that's the word itself, near enough, adds nothing ("AB-bot" for Abbott).
            if (Distance(say.Replace("-", "").ToLowerInvariant(), m.Groups[1].Value.ToLowerInvariant()) <= 1) continue;
            tips.Add(new PronunciationTip(m.Groups[1].Value, say));
        }
        return tips;
    }

    private static int Distance(string a, string b)
    {
        var d = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) d[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            var prev = d[0]; d[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var keep = d[j];
                d[j] = Math.Min(Math.Min(d[j] + 1, d[j - 1] + 1), prev + (a[i - 1] == b[j - 1] ? 0 : 1));
                prev = keep;
            }
        }
        return d[b.Length];
    }

    [GeneratedRegex("[aeiouy]+", RegexOptions.IgnoreCase)]
    private static partial Regex VowelGroup();
    [GeneratedRegex("ae|oe|ii|uu|aa|yy|[^aeiouy]{4}|q(?!u)|[xzjkvw][^aeiouyhr]|dh|bh|kh|zh|gh(?!t)|ij|y[^aeiou\\s]|[’']", RegexOptions.IgnoreCase)]
    private static partial Regex RareSpelling();
    [GeneratedRegex("^(?!(?:ch|sh|th|ph|wh|bl|br|cl|cr|dr|fl|fr|gl|gr|pl|pr|sc|sk|sl|sm|sn|sp|st|sw|tr|tw|kn|wr|gn|qu))[^aeiouy]{2}", RegexOptions.IgnoreCase)]
    private static partial Regex RareStart();

    /// <summary>Names worth asking about: long ones or ones spelled in an unusual way. "Martha" and "Abbott" are fine as they are.</summary>
    public static bool LooksUnusual(string word) =>
        VowelGroup().Matches(word).Count >= 3 || RareSpelling().IsMatch(word[1..]) || RareStart().IsMatch(word);

    /// <summary>True when a word only ever appears capitalised: a name, not an ordinary word that started a sentence.</summary>
    private static bool IsNameOnly(string word, string text) =>
        !Regex.IsMatch(text, $@"(?<![\p{{L}}]){Regex.Escape(char.ToLowerInvariant(word[0]) + word[1..])}(?![\p{{L}}])");

    /// <summary>Everything made so far for a book, for the reader.</summary>
    public async Task<object> ResultsAsync(Guid bookId, CancellationToken ct)
    {
        var rows = await db.BookInsights.Where(i => i.BookId == bookId && (i.Kind == SpeakersKind || i.Kind == CharactersKind || i.Kind == PronounceKind)).ToListAsync(ct);
        var lines = new Dictionary<string, SpokenLine>();
        foreach (var r in rows.Where(r => r.Kind == SpeakersKind))
            foreach (var (k, v) in JsonSerializer.Deserialize<Dictionary<string, SpokenLine>>(r.Json, Json)!) lines[k] = v;
        var cast = rows.FirstOrDefault(r => r.Kind == CharactersKind) is { } c ? JsonSerializer.Deserialize<List<CharacterVoice>>(c.Json, Json) : null;
        var tips = rows.FirstOrDefault(r => r.Kind == PronounceKind) is { } t ? JsonSerializer.Deserialize<List<PronunciationTip>>(t.Json, Json) : null;
        return new
        {
            chapters = rows.Count(r => r.Kind == SpeakersKind),
            // Compact: quote key → [speaker, tone].
            lines = lines.ToDictionary(l => l.Key, l => new[] { l.Value.Speaker, l.Value.Tone }),
            characters = cast ?? [],
            pronounce = tips ?? [],
            complete = cast is not null,
        };
    }
}

/// <summary>Runs the listening AI over one book.</summary>
public class ListenAiJob(ListenAiService listen, ApplicationDbContext db) : IJobHandler
{
    public string Kind => JobKinds.ListenAi;
    public JobLane Lane => JobLane.Ai;

    public async Task<string?> RunAsync(Job job, JobContext context, CancellationToken ct)
    {
        var book = await db.Books.FindAsync([job.BookId!.Value], ct) ?? throw new InvalidOperationException("The book is gone.");
        await listen.AnalyzeAsync(book, context, ct);
        return null;
    }
}
