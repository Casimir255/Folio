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
/// What the local model made of one chapter's unsure lines: for each paragraph it was asked about, the chance it
/// gave each person offered (nothing when the question failed), and the mood it heard where the text hints at one.
/// </summary>
/// <param name="V">The <see cref="SpeechRules.Version"/> the questions were made with: other versions are asked again.</param>
/// <param name="Done">False when the job was interrupted part-way through the chapter.</param>
/// <param name="Asked">False when the model wasn't asked who is speaking (the setting was off, or the model isn't one that was scored).</param>
/// <param name="Moods">False when moods were switched off, so the lines asked about have none.</param>
public record ChapterPicks(int V, Dictionary<int, Dictionary<string, double>> Lines, Dictionary<int, string> Tones, bool Done, bool Asked = true, bool Moods = true);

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
    public const string SpeakersKind = "speakers", PicksKind = "picks", CharactersKind = "characters", PronounceKind = "pronounce";
    private static readonly string[] Mine = [SpeakersKind, PicksKind, CharactersKind, PronounceKind];
    public static readonly string[] Tones = ["neutral", "angry", "shouting", "whisper", "excited", "sad", "fearful", "laughing"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Labels every chapter not labelled yet, then describes the main characters and finds names to pronounce.</summary>
    /// <param name="startHref">The chapter to start with (where a reader is); the ones before it come last.</param>
    /// <param name="onCast">Called when the chapters are done and the voices are next.</param>
    public async Task AnalyzeAsync(Book book, JobContext? context, CancellationToken ct, string? startHref = null, Func<Task>? onCast = null)
    {
        if (book.Format != BookFormat.Epub) throw new InvalidOperationException("Speaker detection works with EPUB books.");
        var config = await settings.GetAsync();
        var model = config.ModelName;
        // Only when an admin has turned it on, and only a model whose picks were scored, is asked who is speaking.
        var ask = config.UsePicks && SpeechAsk.CanAsk(model);
        var moods = config.Has(AiFeature.Moods);
        // A chapter is finished unless the model may now be asked something it wasn't then: who is speaking, or in what mood.
        bool Finished(ChapterPicks? p) => p is { Done: true } && (!ask || p.Asked && (p.Moods || !moods));
        // What another model made of this book goes; the name finder's list and the glossary are not this job's to clear.
        await db.BookInsights.Where(i => i.BookId == book.Id && i.Model != model && Mine.Contains(i.Kind)).ExecuteDeleteAsync(ct);

        var chapters = new List<(string Href, string Chapter, List<string> Paragraphs)>();
        await foreach (var c in EpubHandler.ReadParagraphsAsync(storage.BookPath(book.Id, book.Format)).WithCancellation(ct)) chapters.Add(c);
        // A chapter is done when the model's answers for it were made with today's rules and it got to the end.
        var picked = new Dictionary<string, ChapterPicks>();
        // (Read without tracking: a chapter that is gone over again gets new rows under the same keys.)
        foreach (var row in await db.BookInsights.AsNoTracking().Where(i => i.BookId == book.Id && i.Kind == PicksKind).ToListAsync(ct))
            if (JsonSerializer.Deserialize<ChapterPicks>(row.Json, Json) is { V: SpeechRules.Version } p) picked[row.Key] = p;
        var names = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in await db.BookInsights.AsNoTracking().Where(i => i.BookId == book.Id && i.Kind == SpeakersKind).ToListAsync(ct))
            if (Finished(picked.GetValueOrDefault(row.Key))) Count(names, JsonSerializer.Deserialize<Dictionary<string, SpokenLine>>(row.Json, Json)!);

        var (people, _) = await FindNamesJob.LoadAsync(db, book.Id, ct);
        // The same view of the book as the reader gets, so only lines that are unsure there are asked about.
        var (rules, speakers) = SpeechRules.Study([.. chapters.Select(c => c.Paragraphs)], people);
        var steps = chapters.Count + 2;
        var start = startHref is null ? 0 : Math.Max(0, RecapService.PartIndexFor([.. chapters.Select((x, i) => new BookPart(i, x.Chapter, [x.Href], ""))], startHref));
        for (var n = 0; n < chapters.Count; n++)
        {
            var c = (start + n) % chapters.Count;
            var (href, title, paras) = chapters[c];
            var key = Truncate(href, 300);
            if (Finished(picked.GetValueOrDefault(key))) continue;
            if (context is not null)
            {
                if (await context.UrgentWaitingAsync()) throw JobContext.Yield();
                await context.ReportAsync((double)n / steps, $"Finding speakers in “{title}” ({n + 1} of {chapters.Count})");
            }
            // Lines asked about without their moods are asked about again, now that moods are wanted.
            var resume = picked.GetValueOrDefault(key) is { } p && (p.Moods || !moods) ? p : null;
            var (lines, picks) = await LabelChapterAsync(paras, speakers, ct, rules, resume, context is null ? null : context.UrgentWaitingAsync, ask, moods, config.SureEnough);
            await db.BookInsights.Where(i => i.BookId == book.Id && i.Key == key && (i.Kind == SpeakersKind || i.Kind == PicksKind)).ExecuteDeleteAsync(ct);
            db.BookInsights.Add(new BookInsight { BookId = book.Id, Kind = SpeakersKind, Key = key, Json = JsonSerializer.Serialize(lines, Json), Model = model });
            db.BookInsights.Add(new BookInsight { BookId = book.Id, Kind = PicksKind, Key = key, Json = JsonSerializer.Serialize(picks, Json), Model = model });
            await db.SaveChangesAsync(ct);
            // Someone needs the model now: what this chapter has so far is saved, and the job carries on from there later.
            if (!picks.Done) throw JobContext.Yield();
            Count(names, lines);
        }

        if (onCast is not null) await onCast();
        if (context is not null) await context.ReportAsync((double)chapters.Count / steps, "Picturing the main characters' voices");
        var cast = await DescribeCharactersAsync(chapters, names, rules, ct);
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

    /// <summary>
    /// What the model was told about each chapter's unsure lines, by chapter address, and a stamp that changes when they
    /// do. Nothing while the setting is off: picks made earlier wait, unused, until it is turned on again.
    /// </summary>
    public static async Task<(Dictionary<string, Dictionary<int, Dictionary<string, double>>> Picks, string Stamp)> LoadPicksAsync(ApplicationDbContext db, Guid bookId, AiConfig config, CancellationToken ct)
    {
        var picks = new Dictionary<string, Dictionary<int, Dictionary<string, double>>>();
        if (!config.UsePicks) return (picks, "");
        var rows = await db.BookInsights.AsNoTracking().Where(i => i.BookId == bookId && i.Kind == PicksKind).ToListAsync(ct);
        foreach (var row in rows)
            if (SpeechAsk.CanAsk(row.Model) && JsonSerializer.Deserialize<ChapterPicks>(row.Json, Json) is { V: SpeechRules.Version } p) picks[row.Key] = p.Lines;
        return (picks, rows.Count == 0 ? "" : $"{rows.Count}.{rows.Max(r => r.CreatedAt).Ticks}");
    }

    private const string MoodSystem = "You are a careful reader of novels. You say how a line of dialogue is spoken, going only by what the text shows.";

    /// <summary>
    /// Who says each quote in a chapter: quote key → speaker and tone. The clues place what they can; for the lines
    /// they leave unsure, the model is shown the scene and picks from the few people it could be, and its picks are
    /// weighed in with the other clues. A question that fails is skipped, not the book.
    /// </summary>
    /// <param name="resume">What an interrupted run already asked about this chapter.</param>
    /// <param name="pause">Asked between scenes: true stops here, to carry on later.</param>
    /// <param name="ask">False when the model isn't to be asked who is speaking: the clues alone decide then.</param>
    /// <param name="moods">False when moods are switched off: only who is speaking is asked.</param>
    /// <param name="sureEnough">How likely a line must be to count as sure; <see cref="SpeechRules.SureEnough"/> when left out.</param>
    public async Task<(Dictionary<string, SpokenLine> Lines, ChapterPicks Picks)> LabelChapterAsync(List<string> paras, IReadOnlyCollection<string> known, CancellationToken ct,
        SpeechRules.Context? rules = null, ChapterPicks? resume = null, Func<Task<bool>>? pause = null, bool ask = true,
        bool moods = true, double? sureEnough = null)
    {
        rules ??= SpeechRules.Context.Learn(paras);
        var picks = resume is { V: SpeechRules.Version } ? resume with { Done = true, Asked = ask, Moods = moods } : new ChapterPicks(SpeechRules.Version, [], [], true, ask, moods);
        var runs = new List<SpeechModel.Run>();
        var cutoff = sureEnough ?? SpeechRules.SureEnough;
        SpeechRules.Resolve(paras, known, rules, runs, sureEnough: cutoff);
        foreach (var run in ask ? runs : [])
        {
            var open = Enumerable.Range(0, run.Items.Count).Where(i => run.Items[i] is { Unnamed: false } u && (u.Speaker is null || u.Sure < cutoff)
                && !picks.Lines.ContainsKey(u.Paragraph)).ToList();
            // Lines no answer could settle aren't asked about; they are noted as looked at, so a later run doesn't try again.
            var worth = SpeechAsk.Worth(run, open, cutoff);
            foreach (var i in open.Where(i => SpeechAsk.Askable(run, i) && !worth.Contains(i))) picks.Lines[run.Items[i].Paragraph] = [];
            foreach (var asked in SpeechAsk.Build(paras, run, worth, rules.NarratorName, cutoff))
            {
                if (pause is not null && await pause()) return (Lines(paras, known, rules, picks, cutoff), picks with { Done = false });
                try
                {
                    var answers = await ai.ChooseAsync(SpeechAsk.System, asked.Shared, asked.Questions, ct);
                    for (var q = 0; q < asked.Items.Count; q++)
                        picks.Lines[run.Items[asked.Items[q]].Paragraph] = asked.People[q].Select((c, k) => (Name: run.People[c], Chance: Math.Round(answers[q][k], 4))).ToDictionary(x => x.Name, x => x.Chance);
                    if (moods) await HearMoodsAsync(paras, run, asked, picks, ct);
                }
                catch (Exception e) when (e is not OperationCanceledException and not AiNotReadyException and not JobYieldException)
                {
                    logger.LogWarning(e, "Skipped {Count} lines the model couldn't place", asked.Items.Count);
                    // Not asked again: nothing says a second try would go better.
                    foreach (var i in asked.Items) picks.Lines.TryAdd(run.Items[i].Paragraph, []);
                }
            }
        }
        return (Lines(paras, known, rules, picks, cutoff), picks);
    }

    /// <summary>The chapter's lines with the model's picks weighed in: every quote whose speaker is sure. (The guesses are in the rules' own answer.)</summary>
    private static Dictionary<string, SpokenLine> Lines(List<string> paras, IReadOnlyCollection<string> known, SpeechRules.Context rules, ChapterPicks picks, double cutoff)
    {
        var result = new Dictionary<string, SpokenLine>();
        foreach (var q in SpeechRules.Resolve(paras, known, rules, null, picks.Lines, sureEnough: cutoff).Where(q => q.Speaker is not null && q.Via != "nearby"))
            result[Dialogue.Key(q.Text)] = new SpokenLine(q.Speaker!, q.Tone != "neutral" ? q.Tone : picks.Tones.GetValueOrDefault(q.Paragraph, "neutral"));
        return result;
    }

    /// <summary>
    /// The mood of the lines just asked about, where the text near them hints at one ("!", tears, a whisper): the
    /// model chooses between plain and the moods hinted at, having already read the scene.
    /// </summary>
    private async Task HearMoodsAsync(List<string> paras, SpeechModel.Run run, SpeechAsk.Asked asked, ChapterPicks picks, CancellationToken ct)
    {
        var questions = new List<ChoiceQuestion>();
        var about = new List<(int Paragraph, List<string> Tones)>();
        foreach (var i in asked.Items)
        {
            var p = run.Items[i].Paragraph;
            if (Dialogue.Quotes(paras[p]) is not [var (s, e), ..]) continue;
            var around = paras[p][Math.Max(0, s - 60)..Math.Min(paras[p].Length, e + 90)];
            var hinted = ToneCues.Where(c => c.Value.IsMatch(around)).Select(c => c.Key).ToList();
            if (hinted.Count == 0) continue;
            var q = new StringBuilder($"How is the speech in paragraph [{i + 1}] said?\nA) in an ordinary voice\n");
            for (var o = 0; o < hinted.Count; o++) q.Append($"{(char)('B' + o)}) {ToneWords[hinted[o]]}\n");
            questions.Add(new ChoiceQuestion(q.Append("Answer with the letter only.").ToString(), hinted.Count + 1));
            about.Add((p, hinted));
        }
        if (questions.Count == 0) return;
        var answers = await ai.ChooseAsync(MoodSystem, asked.Shared, questions, ct);
        for (var q = 0; q < questions.Count; q++)
        {
            var best = Array.IndexOf(answers[q], answers[q].Max());
            if (best > 0 && answers[q][best] >= 0.6) picks.Tones[about[q].Paragraph] = about[q].Tones[best - 1];
        }
    }

    private static readonly Dictionary<string, string> ToneWords = new()
    {
        ["angry"] = "angrily", ["shouting"] = "shouted", ["whisper"] = "whispered or under the breath", ["excited"] = "excitedly",
        ["sad"] = "sadly", ["fearful"] = "afraid", ["laughing"] = "laughing",
    };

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

    private const string CastingSystem = "You help cast voice actors for audiobooks. From a few passages about a character, describe how they should sound. " +
        "Answer with exactly one line: gender | age | voice. gender is male, female or unknown. age is child, young, adult or old. " +
        "voice is one or two words such as deep, gravelly, bright, soft, warm, crisp, gentle, harsh, husky.";

    /// <summary>The main speakers (most lines first) with what the model thinks they sound like.</summary>
    private async Task<List<CharacterVoice>> DescribeCharactersAsync(List<(string Href, string Chapter, List<string> Paragraphs)> chapters, Dictionary<string, int> names, SpeechRules.Context rules, CancellationToken ct)
    {
        // "He said" and "she said" in the book itself say more about who is a man or a woman than the model's reading of a few passages.
        string? Told(string name) => rules.GenderOf(name) switch { 'm' => "male", 'f' => "female", _ => null };
        var main = names.Where(n => n.Value >= 3).OrderByDescending(n => n.Value).Take(12).ToList();
        var all = chapters.SelectMany(c => c.Paragraphs).ToList();
        // The first few paragraphs that mention each of them: where books usually describe a character.
        var passages = main.Select(m => all.Where(p => p.Contains(m.Key.Split(' ')[0], StringComparison.Ordinal)).Take(5).Select(p => p.Length > 500 ? p[..500] + "…" : p).ToList()).ToList();
        // Asked about together: the few words each answer takes are written side by side.
        var asked = Enumerable.Range(0, main.Count).Where(i => passages[i].Count > 0).ToList();
        var replies = await ai.AskAsync(CastingSystem, "", [.. asked.Select(i => new AiAsk($"Character: {main[i].Key}\n\nPassages:\n{string.Join("\n\n", passages[i])}\n\nAnswer: gender | age | voice", 24))], ct);
        var cast = new List<CharacterVoice>();
        for (var i = 0; i < main.Count; i++)
        {
            var (name, lines) = main[i];
            if (asked.IndexOf(i) is not (>= 0 and var at)) { cast.Add(new CharacterVoice(name, lines, Told(name), null, null)); continue; }
            var parts = replies[at].Text.Split('\n')[0].Split('|').Select(x => x.Trim().ToLowerInvariant().Trim('.', '*')).ToArray();
            string? Pick(int k, params string[] allowed) => parts.Length > k && allowed.Contains(parts[k]) ? parts[k] : null;
            var voice = parts.Length > 2 && Regex.IsMatch(parts[2], @"^[a-z][a-z ,-]{1,30}$") ? parts[2] : null;
            cast.Add(new CharacterVoice(name, lines, Told(name) ?? Pick(0, "male", "female"), Pick(1, "child", "young", "adult", "old"), voice));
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
        // A few names to each ask, the asks written side by side: quicker than one long list.
        var replies = await ai.AskAsync(PronounceSystem, "", [.. candidates.Chunk(8).Select(group => new AiAsk(string.Join("\n", group), 12 * group.Length + 20))], ct);
        var tips = new List<PronunciationTip>();
        foreach (var line in replies.SelectMany(r => r.Text.Split('\n')))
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
