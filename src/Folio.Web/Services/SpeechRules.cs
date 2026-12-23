using System.Text.RegularExpressions;

namespace Folio.Web.Services;

/// <summary>One quote in a chapter and who the rules think says it.</summary>
/// <param name="Chance">How likely the speaker is right, from 0 to 1.</param>
public record RuleQuote(int Paragraph, int Start, int End, string Text, string? Speaker, string Via, string Tone, string? Pronoun = null, double Chance = 1);

/// <summary>A character the rules found: how many lines they speak and, when the book makes it clear, he or she.</summary>
public record RulePerson(string Name, int Lines, string? Gender);

/// <summary>
/// The server's copy of the reader's speaker rules (speakers.js): speech tags ("said Tom", "Tom asked"),
/// action beats ("Martha sighed. “…”") and the back-and-forth of a two-person conversation. Whatever
/// these place doesn't need the model, which only gets the lines left over.
/// </summary>
public static partial class SpeechRules
{
    private static readonly string[] Verbs =
    [
        "said", "says", "asked", "asks", "replied", "replies", "answered", "answers", "shouted", "shouts", "whispered", "whispers", "cried", "cries",
        "called", "calls", "muttered", "mutters", "murmured", "murmurs", "yelled", "yells", "added", "adds", "continued", "continues", "began",
        "exclaimed", "exclaims", "snapped", "snaps", "growled", "growls", "sighed", "sighs", "laughed", "laughs", "told", "tells", "demanded",
        "demands", "insisted", "insists", "warned", "warns", "hissed", "hisses", "breathed", "screamed", "screams", "roared", "roars", "offered",
        "admitted", "agreed", "explained", "explains", "repeated", "suggested", "wondered", "mumbled", "protested", "interrupted", "gasped",
        "sobbed", "pleaded", "urged", "announced", "declared", "grumbled", "groaned", "chuckled", "shrieked", "bellowed", "stammered",
        "stuttered", "retorted", "responded", "remarked", "observed", "noted", "grunted", "whimpered", "barked", "spat", "drawled", "sneered",
        "joked", "teased", "went on", "piped up", "broke off", "trailed off", "cut off", "added quickly", "spoke", "confirmed", "corrected", "promised", "reminded", "ordered", "commanded", "begged",
        "whined", "conceded", "snarled", "giggled", "wept", "thought",
        "inquired", "inquires", "enquired", "enquires", "queried", "questioned", "reasoned", "countered", "objected", "mused", "ventured", "prompted", "pressed", "persisted", "interjected", "chimed in", "cut in", "argued", "boomed", "croaked", "rasped", "purred", "cooed", "lamented", "moaned", "wailed", "howled", "sang", "chanted", "recalled", "confessed", "assured", "accused", "scolded", "snorted", "scoffed", "huffed", "panted", "mouthed", "uttered", "proclaimed", "stated", "informed", "instructed", "advised", "cautioned", "assented", "concluded", "greeted", "hollered", "thundered", "quipped", "wheezed", "blurted", "blurted out", "murmured softly", "answered back", "shouted back", "called back", "asserted", "maintained", "rejoined", "returned", "pointed out",
    ];
    private static readonly string VerbRe = string.Join("|", Verbs.OrderByDescending(v => v.Length).Select(v => v.Replace(" ", @"\s+")));
    private const string NameWord = @"(?:\p{Lu}[\p{L}'’]+(?:-\p{L}[\p{L}'’]*)*|\p{Lu}(?:-\p{L}[\p{L}'’]*)+)";
    private const string Name = $@"((?:(?:{TitleRe})\.?\s+)?{NameWord}(?:\s+{NameWord}){{0,2}})";
    // "said the Hatter", "the Queen shouted": a character the book only ever calls "the …", with a capital letter.
    private const string The = @"(?<the>\b[Tt]he\s+)?";
    private static readonly HashSet<string> NotNames = new(StringComparer.Ordinal)
    {
        "He", "She", "They", "I", "We", "You", "It", "The", "A", "An", "But", "And", "Then", "So", "Or", "His", "Her", "Their", "My", "Our", "Your",
        "This", "That", "There", "Here", "What", "When", "Where", "Why", "How", "Who", "Yes", "No", "Oh", "Well", "Now", "Still", "Just", "Even",
        "If", "As", "At", "In", "On", "Of", "For", "With", "After", "Before", "Someone", "Somebody", "Everyone", "Nobody", "One", "Another",
        "Mum", "Mom", "Dad", "Sir", "Madam", "God", "Chapter", "Part", "Book", "Mr", "Mrs",
    };

    private static readonly Regex TagAfter = new($@"^[\s,;:—–-]*(?:{VerbRe})\s+{The}{Name}", RegexOptions.Compiled);
    private static readonly Regex TagAfterName = new($@"^[\s,;:—–-]*{The}{Name}\s+(?:\p{{L}}+ly\s+)?({VerbRe})\b", RegexOptions.Compiled);
    private static readonly Regex VerbAfter = new($@"^[\s,;:—–-]*(?:\p{{L}}+\s+){{0,3}}?({VerbRe})\b", RegexOptions.Compiled);
    private static readonly Regex TagBefore = new($@"{The}{Name}\s+(?:\p{{L}}+ly\s+)?({VerbRe})(?:\s+\p{{L}}+){{0,4}}[\s,:—–-]*$", RegexOptions.Compiled);
    private static readonly Regex PronounTag = new($@"^[\s,;:—–-]*(?:(?:he|she)\s+(?:\p{{L}}+ly\s+)?({VerbRe})|({VerbRe})\s+(?:he|she))\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // "To his astonishment, she replied: “There I cannot agree.”"
    private static readonly Regex PronounTagBefore = new($@"(?<![\p{{L}}'’])(?:he|she)\s+(?:\p{{L}}+ly\s+)?({VerbRe})(?:\s+\p{{L}}+){{0,4}}[\s,:—–-]*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // "“…,” she said to Tom", "…, turning to Miss Lucas": who is being spoken to.
    private static readonly Regex SaidTo = new($@"\b(?:(?:{VerbRe})\s+(?:\p{{L}}+ly\s+)?(?:to|at)|(?:turn|look|glanc|nodd|smil|bow|point|appeal)\p{{Ll}}*\s+(?:to|at|towards?))\s+(?:[Tt]he\s+)?{Name}", RegexOptions.Compiled);
    private static readonly Regex JustAName = new($@"^{Name}[.?!…—–-]*$", RegexOptions.Compiled);
    // A name doing something: "Ron looked up", "said Tom".
    private static readonly Regex NameActing = new($@"{Name}(?=\s+\p{{Ll}})|(?<=(?:{VerbRe})\s+){Name}", RegexOptions.Compiled);
    // "“Halt!” the guard shouted." / "said a voice": someone speaks, but not one of the named characters.
    private const string Det = @"(?:the|a|an|another|someone|somebody|one\s+of\s+the|his|her|my|their|our|its)";
    private static readonly Regex DescribedAfter = new($@"^[\s,;:—–-]*(?:{Det}\b(?:\s+[\p{{L}}'’-]+){{0,4}}?\s+(?:{VerbRe})|(?:{VerbRe})\s+{Det})\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DescribedBefore = new($@"\b{Det}\b(?:\s+[\p{{L}}'’-]+){{0,4}}?\s+(?:{VerbRe})[\s,:—–-]*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // "The note read, “Meet me at dawn.”" / "a word called “duty”": written or quoted words, not someone speaking.
    private static readonly Regex Written = new(@"(?:\b(?:note|letter|sign|message|text|screen|card|label|page|headline|inscription|caption|plaque|banner|email|e-mail|telegram|paper|poster|title|display|readout|it)\s+(?:\p{L}+ly\s+)?(?:read|reads|said|says|ran)|(?<![-\p{L}])(?:called|titled|named|entitled|labell?ed|marked|spelled|the\s+words?|the\s+phrase|the\s+term|the\s+name))[\s,:—–-]*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // "“Are you coming?” Nico didn't answer.": the name after the quote is the listener.
    private static readonly Regex Listening = new(@"\b(answer\w*|repl(?:y|ied|ies)|respon\w+|said\s+nothing|silen\w+|ignored|listened|waited|heard|thought|considered|pondered|wondered|nodded|shook\s+(?:his|her|their|its)\s+head|bowed|made\s+a\s+bow)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex AnyPronounBeat = new(@"^\s*(He|She)\s+(?:\p{Ll}+ly\s+)?\p{Ll}", RegexOptions.Compiled);
    private const string Closers = "”\"»’";

    // "He buzzed back and forth. “…”": someone acting before they speak, by pronoun.
    private static readonly Regex PronounBeat = new(@"^\s*(He|She)\s+(?:\p{Ll}+ly\s+)?\p{Ll}", RegexOptions.Compiled);
    private static readonly Regex NameThenPronoun = new(@"(?<![\p{L}])(\p{Lu}[\p{L}'’-]+)\b([^.!?;]{0,80}?)\b(he|she|his)\b", RegexOptions.Compiled);

    /// <summary>A paragraph with its quotes blanked out (same length, so offsets still fit).</summary>
    private static string Narration(string para)
    {
        var text = para.ToCharArray();
        foreach (var (s, e) in Dialogue.Quotes(para)) Array.Fill(text, ' ', s, e - s);
        return new string(text);
    }

    private static readonly Regex Capital = new(@"\b\p{Lu}\p{Ll}*(?:-\p{Lu}?\p{Ll}+)*(?:\s+\p{Lu}\p{Ll}+)?", RegexOptions.Compiled);
    private static readonly Regex Beat = new($@"^\s*{Name}\s+\p{{Ll}}", RegexOptions.Compiled);

    // Words that start sentences but aren't anyone: "Whereas Nico said", "Briefly, she…", "To Reina, he said".
    private static readonly HashSet<string> CommonWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "whereas", "whoever", "whatever", "whichever", "wherever", "whenever", "however", "once", "twice", "did", "do", "does", "done", "not",
        "to", "too", "more", "most", "less", "very", "because", "good", "bad", "something", "anything", "nothing", "everything", "somewhere",
        "stupid", "magic", "hell", "pleasure", "body", "layers", "surveillance", "kill", "would", "could", "should", "might", "must",
        "can", "shall", "may", "maybe", "perhaps", "surely", "certainly", "obviously", "clearly", "still", "yet", "also", "only", "even",
        "never", "always", "sometimes", "often", "again", "already", "almost", "finally", "suddenly", "instead", "meanwhile", "besides",
        "though", "although", "unless", "until", "while", "since", "whether", "either", "neither", "nor", "both", "each", "every", "all",
        "some", "any", "many", "much", "few", "several", "such", "other", "others", "next", "last", "first", "later", "soon", "now", "then",
        "today", "tonight", "tomorrow", "yesterday", "fine", "okay", "ok", "right", "sure", "please", "thanks", "thank", "sorry", "hello",
        "hey", "hi", "goodbye", "yeah", "yep", "nope", "ah", "uh", "um", "hmm", "huh", "god", "damn", "christ", "jesus", "fuck", "shit",
        "from", "into", "onto", "over", "under", "about", "above", "below", "between", "through", "during", "without", "within", "against",
        "toward", "towards", "upon", "by", "like", "unlike", "except", "behind", "beside", "beyond", "inside", "outside", "around", "across",
        "along", "among", "despite", "having", "being", "getting", "going", "looking", "thinking", "let", "lets", "let’s", "let's", "these",
        "those", "which", "whose", "whom", "everybody", "anybody", "anyone", "no one", "someone", "nobody", "people", "everything", "nor",
    };

    private static string ToneOf(string? verb) => verb?.ToLowerInvariant() switch
    {
        null => "neutral",
        var v when Regex.IsMatch(v, "^(whisper|murmur|breath|mutter|mumbl)") => "whisper",
        var v when Regex.IsMatch(v, "^(shout|yell|scream|roar|bellow|shriek|cried|cries)") => "shouting",
        var v when Regex.IsMatch(v, "^(snap|growl|hiss|snarl|bark|spat|sneer|demand)") => "angry",
        var v when Regex.IsMatch(v, "^(laugh|chuckl|giggl)") => "laughing",
        var v when Regex.IsMatch(v, "^(sob|wept|whimper|plead|begg)") => "sad",
        var v when Regex.IsMatch(v, "^(stammer|stutter|gasp)") => "fearful",
        var v when v.StartsWith("exclaim") => "excited",
        _ => "neutral",
    };

    // “Careful, Varona.” / “Rhodes, wait.”: someone being spoken to, so not the speaker.
    private static readonly Regex Vocative = new($@"(?:,\s*{Name}\s*[.?!,—–;:…]|^[“""«„‘]?\s*{Name},)", RegexOptions.Compiled);
    // "Libby broke off, tightening one fist.": a one-name paragraph about what someone does.
    private static readonly Regex Acts = new(@"^\s*(\p{Lu}\p{Ll}*(?:-\p{Lu}?\p{Ll}+)*)\s+(?:\p{Ll}+ly\s+)?\p{Ll}", RegexOptions.Compiled);
    private static readonly Regex Sentences = new(@"(?<=[.!?…][""”’)]*)\s+", RegexOptions.Compiled);
    // First-person books: "“Not sure,” I said." is the narrator speaking.
    private static readonly Regex FirstTagAfter = new($@"^[\s,;:—–-]*(?:I\s+(?:\p{{L}}+ly\s+)?({VerbRe})|({VerbRe})\s+I)\b", RegexOptions.Compiled);
    private static readonly Regex FirstTagBefore = new($@"(?:^|[.!?]\s+)I\s+(?:\p{{L}}+ly\s+)?({VerbRe})(?:\s+\p{{L}}+){{0,4}}[\s,:—–-]*$", RegexOptions.Compiled);
    // "“A jungle?” he asked me.": said to the narrator.
    private static readonly Regex ToMe = new($@"^[\s,;:—–-]*(?:(?:he|she|they)\s+(?:\p{{L}}+ly\s+)?(?:{VerbRe})|\p{{Lu}}[\p{{L}}'’-]+\s+(?:{VerbRe}))\s+(?:me|to\s+me)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>The speaker id for the book's narrator in a first-person book ("I said"): read in the narrator's own voice.</summary>
    public const string Narrator = "";

    private sealed class Line(RuleQuote q)
    {
        public RuleQuote Q = q;
        public bool Aside;                 // quoted words or writing, read by the narrator
        public bool Complete;              // the quote ends its own sentence ("…late." not "…late,")
        public string? To;                 // who the line is spoken to
        public string? Pronoun;            // "she said": we know it's a tag, not who
    }

    /// <summary>Bumped when the rules change, so cached results are worked out again.</summary>
    public const int Version = 10;

    /// <summary>Every placed line in a book (quote key → [speaker, tone]) and the people who speak them, busiest first.</summary>
    /// <param name="picks">What a local model made of each chapter's unsure lines, by the chapter's address in the book.</param>
    public static async Task<BookSpeakers> ResolveBookAsync(string epubPath, IReadOnlyDictionary<string, int>? people, CancellationToken ct,
        IReadOnlyDictionary<string, Dictionary<int, Dictionary<string, double>>>? picks = null, double? sureEnough = null)
    {
        var (chapters, asked) = await ChaptersAsync(epubPath, picks, ct);
        return ResolveBook(chapters, people, picks: asked, sureEnough: sureEnough);
    }

    /// <summary>The same, kept in a form that can take a reader's corrections (see <see cref="BookStudy.With"/>).</summary>
    public static async Task<BookStudy> StudyBookAsync(string epubPath, IReadOnlyDictionary<string, int>? people, CancellationToken ct,
        IReadOnlyDictionary<string, Dictionary<int, Dictionary<string, double>>>? picks = null, double? sureEnough = null)
    {
        var (chapters, asked) = await ChaptersAsync(epubPath, picks, ct);
        return StudyBook(chapters, people, asked, sureEnough);
    }

    /// <summary>A book's chapters as paragraphs, each with what a local model made of its unsure lines.</summary>
    private static async Task<(List<List<string>> Chapters, List<Dictionary<int, Dictionary<string, double>>?> Asked)> ChaptersAsync(
        string epubPath, IReadOnlyDictionary<string, Dictionary<int, Dictionary<string, double>>>? picks, CancellationToken ct)
    {
        var chapters = new List<List<string>>();
        var asked = new List<Dictionary<int, Dictionary<string, double>>?>();
        await foreach (var c in EpubHandler.ReadParagraphsAsync(epubPath).WithCancellation(ct))
        {
            chapters.Add(c.Paragraphs);
            asked.Add(picks?.GetValueOrDefault(c.Href.Length <= 300 ? c.Href : c.Href[..300]));
        }
        return (chapters, asked);
    }

    public static BookStudy StudyBook(List<List<string>> chapters, IReadOnlyDictionary<string, int>? people = null, IReadOnlyList<Dictionary<int, Dictionary<string, double>>?>? picks = null,
        double? sureEnough = null)
    {
        var study = new BookStudy { Chapters = chapters, Picks = picks ?? [.. chapters.Select(_ => (Dictionary<int, Dictionary<string, double>>?)null)], Cutoff = sureEnough };
        study.Speakers = ResolveBook(chapters, people, study.Placed, picks: picks, study: study, sureEnough: sureEnough);
        return study;
    }

    /// <summary>
    /// A resolved book with what it took to resolve it, so that when a reader corrects a line only the chapter it is
    /// in has to be worked out again: the correction is a fact there, and the lines around it are placed anew by it
    /// (in a back-and-forth, one corrected line puts the whole exchange right).
    /// </summary>
    public sealed class BookStudy
    {
        public required List<List<string>> Chapters { get; init; }
        public required IReadOnlyList<Dictionary<int, Dictionary<string, double>>?> Picks { get; init; }
        /// <summary>How sure a line had to be, so a corrected chapter is held to the same.</summary>
        public double? Cutoff { get; init; }
        public List<List<RuleQuote>> Placed { get; } = [];
        /// <summary>The names known as speakers when each chapter was resolved, so a chapter resolves the same way again.</summary>
        public List<HashSet<string>> Known { get; } = [];
        public Context Rules { get; set; } = null!;
        /// <summary>The book as it resolves with nobody's corrections.</summary>
        public BookSpeakers Speakers { get; set; } = null!;

        /// <summary>
        /// The book with a reader's corrections: quote key (or key in its place, see <see cref="ContextKey"/>) → a
        /// name, "" for the narrator, "?" for nobody known. Chapters no correction touches are left as they were.
        /// </summary>
        public BookSpeakers With(IReadOnlyDictionary<string, string> fixes)
        {
            if (fixes.Count == 0) return Speakers;
            List<List<RuleQuote>>? changed = null;
            lock (this)
            {
                for (var c = 0; c < Chapters.Count; c++)
                {
                    Dictionary<int, string>? named = null;
                    string? previous = null;
                    foreach (var q in Placed[c])
                    {
                        var key = Dialogue.Key(q.Text);
                        if (fixes.TryGetValue(ContextKey(key, previous), out var who) || fixes.TryGetValue(key, out who)) (named ??= [])[q.Paragraph] = who;
                        previous = key;
                    }
                    if (named is null) continue;
                    changed ??= [.. Placed];
                    changed[c] = Resolve(Chapters[c], Known[c], Rules, null, Picks[c], named, Cutoff);
                }
                return changed is null ? Speakers : Collect(changed, Rules);
            }
        }
    }

    /// <param name="Lines">Quote key → [speaker, tone, how]: only quotes that have one answer wherever they appear in the book.</param>
    /// <param name="Context">"key~key of the quote before" → the same, for words different people say ("Yes.", "What?").</param>
    public record BookSpeakers(Dictionary<string, string[]> Lines, Dictionary<string, string[]> Context, List<RulePerson> People);

    /// <summary>The lookup key for a quote in its place: its own key and the key of the quote before it in the chapter.</summary>
    public static string ContextKey(string key, string? previous) => $"{key}~{previous}";

    /// <summary>
    /// What a whole book teaches before any chapter is resolved: its names, who is heard speaking in it, and whose
    /// "he said" and "she said" lines are whose. Resolving a chapter with these gives the same answer anywhere.
    /// </summary>
    public static (Context Rules, HashSet<string> Speakers) Study(List<List<string>> chapters, IReadOnlyDictionary<string, int>? found = null)
    {
        var ctx = Context.Learn(chapters.SelectMany(c => c), found);
        var known = new HashSet<string>(StringComparer.Ordinal);
        // A first pass to learn who the book's "he said" and "she said" lines belong to, where that is clear;
        // then the pass that counts, with those he's and she's known.
        for (var pass = 0; pass < 2; pass++)
        {
            var heard = new List<(string Who, string Pronoun)>();
            foreach (var paras in chapters)
            {
                var first = new List<SpeechModel.Run>();
                Resolve(paras, known, ctx, first);
                foreach (var u in first.SelectMany(r => r.Items))
                {
                    if (u.Tag is not null) known.Add(u.Tag);
                    if (u.Pronoun is not null && u.Speaker is { Length: > 0 } who && u.Sure >= 0.6) heard.Add((who, u.Pronoun));
                }
            }
            ctx.Heard(heard);
        }
        return (ctx, known);
    }

    /// <param name="placed">Filled with every quote of each chapter as the rules left it, for scoring them against a marked-up book.</param>
    /// <param name="runs">Filled with each chapter's stretches of talk and their clues, for fitting the model.</param>
    /// <param name="picks">For each chapter, what a local model made of the lines it was asked about (see <see cref="Resolve"/>).</param>
    /// <param name="sureEnough">How likely a line must be to count as sure; <see cref="SureEnough"/> when left out.</param>
    public static BookSpeakers ResolveBook(List<List<string>> chapters, IReadOnlyDictionary<string, int>? found = null, List<List<RuleQuote>>? placed = null,
        List<List<SpeechModel.Run>>? runs = null, IReadOnlyList<Dictionary<int, Dictionary<string, double>>?>? picks = null, BookStudy? study = null, double? sureEnough = null)
    {
        var (ctx, known) = Study(chapters, found);
        if (study is not null) study.Rules = ctx;
        placed ??= [];
        for (var c = 0; c < chapters.Count; c++)
        {
            study?.Known.Add([.. known]);
            var trace = runs is null ? null : new List<SpeechModel.Run>();
            var quotes = Resolve(chapters[c], known, ctx, trace, picks?.ElementAtOrDefault(c), sureEnough: sureEnough);
            placed.Add(quotes);
            runs?.Add(trace!);
            // Whoever is heard speaking in one chapter is a likelier speaker in the next.
            foreach (var q in quotes) if (q.Speaker is { Length: > 0 } && q.Via != "nearby") known.Add(q.Speaker);
        }
        return Collect(placed, ctx);
    }

    /// <summary>Every chapter's placed quotes as the reader looks them up: by their words, or by their words and place.</summary>
    private static BookSpeakers Collect(List<List<RuleQuote>> placed, Context ctx)
    {
        var lines = new Dictionary<string, string[]>();
        var count = new Dictionary<string, int>(StringComparer.Ordinal);
        // The same words can be different people's in different places, so collect every answer for a key first.
        var byKey = new Dictionary<string, List<string[]?>>(StringComparer.Ordinal);
        var byContext = new Dictionary<string, List<string[]?>>(StringComparer.Ordinal);
        static void Note(Dictionary<string, List<string[]?>> map, string key, string[]? value) => (map.TryGetValue(key, out var l) ? l : map[key] = []).Add(value);
        foreach (var quotes in placed)
        {
            string? previous = null;
            foreach (var q in quotes)
            {
                var key = Dialogue.Key(q.Text);
                string[]? value = q.Speaker is null ? null : [q.Speaker, q.Tone, q.Via];
                Note(byKey, key, value);
                Note(byContext, ContextKey(key, previous), value);
                previous = key;
                if (q.Speaker is null) continue;
                if (q.Speaker == Narrator) continue;   // "I said": the narrator, not a character
                if (q.Via == "nearby") continue;       // a guess: not someone to list
                count[q.Speaker] = count.GetValueOrDefault(q.Speaker) + 1;
            }
        }
        // One answer everywhere: by the words alone. Otherwise by the words and the quote before them, where that settles it.
        static string[]? Agreed(List<string[]?> all) => all[0] is { } first && all.All(v => v is not null && v[0] == first[0]) ? (all.Any(v => v![2] == "nearby") ? [first[0], first[1], "nearby"] : first) : null;
        var context = new Dictionary<string, string[]>();
        foreach (var (key, all) in byKey) if (Agreed(all) is { } one) lines[key] = one;
        foreach (var (key, all) in byContext) if (!lines.ContainsKey(key[..key.IndexOf('~')]) && Agreed(all) is { } one) context[key] = one;
        string? GenderOf(string who) => ctx.GenderOf(who) switch { 'm' => "m", 'f' => "f", _ => null };
        var people = count.Where(kv => kv.Value >= 1).OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new RulePerson(kv.Key, kv.Value, GenderOf(kv.Key))).ToList();
        return new BookSpeakers(lines, context, people);
    }

    /// <summary>How likely a placed line has to be before it gets a character's voice; below it, it is only a guess.</summary>
    public static double SureEnough { get; set; } = 0.85;
    /// <summary>
    /// The same for a line the clues left unsure and a local model was asked about, or would have been if any answer
    /// could have settled it (an empty set of picks): the model is wrong more often than the other clues, so it takes more.
    /// </summary>
    public static double AiSureEnough => AiSureEnoughAt(SureEnough);
    public static double AiSureEnoughAt(double sureEnough) => Math.Min(0.99, sureEnough + 0.05);
    private const double GuessEnough = 0.5;
    public static double TagEnough { get; set; } = 0.2;

    /// <summary>Every quote in a chapter, with its speaker where the clues make that likely enough (null where they don't).</summary>
    /// <param name="trace">Filled with each stretch of talk and its clues, for fitting and checking the model.</param>
    /// <param name="picks">What a local model made of the lines it was asked about: paragraph → the chance it gave each person.</param>
    /// <param name="named">Who a reader said speaks in a paragraph: a name, "" for the narrator, "?" for nobody known.</param>
    /// <param name="sureEnough">How likely a line must be to count as sure; <see cref="SureEnough"/> when left out.</param>
    public static List<RuleQuote> Resolve(List<string> paras, IEnumerable<string>? knownNames = null, Context? ctx = null, List<SpeechModel.Run>? trace = null,
        IReadOnlyDictionary<int, Dictionary<string, double>>? picks = null, IReadOnlyDictionary<int, string>? named = null, double? sureEnough = null)
    {
        var cutoff = sureEnough ?? SureEnough;
        ctx ??= Context.Learn(paras);
        var speakers = new HashSet<string>((knownNames ?? []).Select(ctx.Canon), StringComparer.Ordinal);
        string? Person(string? raw, bool start = false) => ctx.Person(raw, start);
        bool Likely(string? n) => n is not null && (speakers.Contains(n) || ctx.Known(n));
        // People named in a stretch of text; places and things with capital letters don't count.
        IEnumerable<string> Named(string narration) => Capital.Matches(narration).Select(m => Person(m.Value, true)).Where(n => n is not null && (speakers.Contains(n) || ctx.IsPerson(n)))!;

        // "…,” she said: the nearest name doing something in the narration before it.
        (string? Name, bool Here) Nearest(int p, int upTo)
        {
            for (int q = p, end = upTo; q >= Math.Max(0, p - 3); q--, end = int.MaxValue)
            {
                var text = Narration(paras[q]);
                var hits = NameActing.Matches(text[..Math.Min(end, text.Length)]).Select(m => Person(m.Groups[m.Groups[1].Success ? 1 : 2].Value))
                    .OfType<string>().ToList();
                if (hits.LastOrDefault(speakers.Contains) is { } known) return (known, q == p);
                if (hits.Count > 0) return (hits[^1], q == p);
            }
            return (null, false);
        }

        // First, one paragraph at a time: what each says about its own speaker.
        var runs = new List<(SpeechModel.Run Run, List<List<Line>> Lines)>();
        var extra = new List<RuleQuote>();   // lines settled on their own, outside the back-and-forth: thoughts, notes, quoted words
        SpeechModel.Run? run = null;
        List<List<Line>>? runLines = null;
        var unclosedAt = -2;                 // the last paragraph whose speech ran on with no closing quote mark
        string? actor = null;                // "Libby broke off." just before: the next untagged line is likely hers
        var between = new HashSet<string>(StringComparer.Ordinal);
        var narration = 0;                   // paragraphs of narration since the last speech
        string? introTail = null;            // the end of the paragraph before, when it leads into speech: "…she turned to him and said,"
        for (var p = 0; p < paras.Count; p++)
        {
            var text = paras[p];
            var spans = Dialogue.Quotes(text);
            var intro = introTail;
            introTail = spans.Count == 0 && Regex.IsMatch(text, @"[,:;—–-]\s*$") ? Sentences.Split(text)[^1] : null;
            if (spans.Count == 0)
            {
                narration++;
                if (text.Length > 200 || narration > 2) { run = null; actor = null; between.Clear(); }   // long narration ends a conversation
                else
                {
                    // The last person doing something in the paragraph: "I pulled on my boots. M-Bot hovered up to eye level."
                    actor = null;
                    foreach (var sentence in Sentences.Split(text))
                        if (Acts.Match(sentence) is { Success: true } a && Person(a.Groups[1].Value, true) is { } who && Likely(who)) actor = who;
                    between.UnionWith(Named(text));
                }
                continue;
            }
            var lines = new List<Line>();
            var u = new Utterance { Paragraph = p };
            var thought = false;
            var continues = unclosedAt == p - 1 && spans[0].Start == text.Length - text.TrimStart().Length;
            unclosedAt = spans[^1].End == text.Length && !Closers.Contains(text[^1]) ? p : -2;
            for (var i = 0; i < spans.Count; i++)
            {
                var (s, e) = spans[i];
                var after = text[e..(i + 1 < spans.Count ? spans[i + 1].Start : text.Length)];
                var before = text[(i > 0 ? spans[i - 1].End : 0)..s];
                string? who = null, verb = null, pronoun = null;
                // The paragraph before ended "…and Elizabeth replied,": that is this line's tag.
                if (i == 0 && intro is not null && before.Trim().Length == 0) before = intro;
                if (TagAfter.Match(after) is { Success: true } m1) { who = ctx.Person(m1.Groups[1].Value, described: m1.Groups["the"].Success); verb = Regex.Match(after, VerbRe).Value; }
                else if (TagAfterName.Match(after) is { Success: true } m2) { who = ctx.Person(m2.Groups[1].Value, described: m2.Groups["the"].Success); verb = m2.Groups[2].Value; }
                else if (TagBefore.Match(before) is { Success: true } m3) { who = ctx.Person(m3.Groups[1].Value, start: !m3.Groups["the"].Success, described: m3.Groups["the"].Success); verb = m3.Groups[2].Value; }
                var first = false;
                if (who is null && (FirstTagAfter.Match(after) is { Success: true } f1 ? f1 : FirstTagBefore.Match(before)) is { Success: true } f)
                {
                    verb = f.Groups[1].Success ? f.Groups[1].Value : f.Groups[2].Value;
                    first = true;
                }
                else if (who is null && (PronounTag.Match(after) is { Success: true } t5 ? t5 : PronounTagBefore.Match(before)) is { Success: true } m5)
                {
                    verb = m5.Groups[1].Success ? m5.Groups[1].Value : m5.Groups[2].Value;
                    pronoun = Regex.Match(m5.Value, @"\b(he|she)\b", RegexOptions.IgnoreCase).Value.ToLowerInvariant();
                }
                else if (who is null && VerbAfter.Match(after) is { Success: true } m4) verb = m4.Groups[1].Value;   // the tone, at least
                var quote = text[s..e];
                var inner = quote.Trim().Trim('“', '”', '"', '«', '»', '„', '‘', '’').Trim();
                var complete = Regex.IsMatch(inner, @"[.!?…—–-]$");
                // "“Stupid,” she thought." is hers, but nobody hears it, so it isn't a turn in the conversation.
                if (string.Equals(verb, "thought", StringComparison.OrdinalIgnoreCase))
                {
                    if (Regex.IsMatch(inner, @"[,?!—–-]$") && (who is not null || first || pronoun is not null)) thought = true;
                    else { who = null; first = false; pronoun = null; }   // "“Go.” Tom thought about it.": not a tag
                    verb = null;
                }
                // Writing and quoted words, read by the narrator: "The note read, “Dawn.”", the so-called “experts”.
                var aside = (string?)null;
                if (who is null && !first && pronoun is null)
                {
                    if (Written.IsMatch(before)) aside = "written";
                    else if (DescribedAfter.IsMatch(after) || DescribedBefore.IsMatch(before)) u.Unnamed = true;
                    else if (verb is null && inner.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 5 && !Regex.IsMatch(inner, @"[,.!?…—–-]$")
                        && (Regex.IsMatch(before, @"[\p{L}\p{N}]\s*$") || Regex.IsMatch(after, @"^\s+\p{Ll}"))) aside = "words";
                }
                if (first || aside is not null) who = Narrator;
                if (who is not null && aside is null)
                {
                    if (first) u.First = true; else { speakers.Add(who); u.Tag ??= who; }
                }
                var line = new Line(new RuleQuote(p, s, e, quote, who, aside ?? (who is null ? "" : "tag"), ToneOf(verb), pronoun)) { Pronoun = pronoun, Aside = aside is not null, Complete = complete };
                if (aside is null)
                {
                    foreach (Match v in Vocative.Matches(quote))
                        if (Person(v.Groups[1].Success ? v.Groups[1].Value : v.Groups[2].Value, v.Groups[2].Success) is { } to && Likely(to)) { line.To ??= to; }
                    // "“Tally.”" / "“Arthur!”": nothing but a name is calling that person.
                    if (line.To is null && JustAName.Match(inner) is { Success: true } only && Person(only.Groups[1].Value) is { } called && Likely(called)) line.To = called;
                    if (ToMe.IsMatch(after) || (line.To is not null && line.To == ctx.NarratorName)) line.To = Narrator;
                    foreach (var n in Named(inner)) if (n != line.To) u.Said.Add(n);
                    // "“Fine.” He shrugged.": acting right after a finished line.
                    if (complete && pronoun is null && who is null && !Listening.IsMatch(after))
                    {
                        if (AnyPronounBeat.Match(after) is { Success: true } ab) line.Pronoun = ab.Groups[1].Value.ToLowerInvariant();
                        else if (u.AfterBeat is null && Beat.Match(after) is { Success: true } ba && Person(ba.Groups[1].Value, true) is { } acting && Likely(acting)) u.AfterBeat = acting;
                    }
                }
                lines.Add(line);
            }
            var spoken = lines.Where(l => !l.Aside).ToList();
            if (spoken.Count == 0) { extra.AddRange(lines.Select(l => l.Q)); actor = null; continue; }
            if (thought) { extra.AddRange(lines.Select(l => l.Q)); actor = null; continue; }
            // "He buzzed back and forth. “I am angry, Spensa!”": he or she acting before the quote.
            var lead = text[..spans[0].Start];
            if (PronounBeat.Match(lead) is { Success: true } pb) foreach (var l in spoken) l.Pronoun ??= pb.Groups[1].Value.ToLowerInvariant();
            // "Martha sighed. “…”": one person doing something, and then the speech straight away.
            else if (lead.Length <= 160 && Beat.Match(lead) is { Success: true } beat && Person(beat.Groups[1].Value, true) is { } b && !b.StartsWith("Old ")
                && Named(lead).Distinct().All(n => n == b)) u.Beat = b;
            u.Pronoun = spoken.Select(l => l.Pronoun).FirstOrDefault(x => x is not null);
            u.To = spoken.Select(l => l.To).FirstOrDefault(t => t is not null);
            if (u.Pronoun is not null && spoken.First(l => l.Pronoun is not null) is var pl)
            {
                var (near, here) = Nearest(p, pl.Q.Start);
                if (here) u.Near = near; else u.NearBefore = near;
            }
            u.Actor = actor;
            u.Mentions.UnionWith(Named(Narration(text)));
            u.Lead = Named(lead).LastOrDefault();
            u.Tail = Named(text[spans[^1].End..]).FirstOrDefault();
            if (intro is not null) u.Intro = Named(intro).LastOrDefault();
            if (u.To is null && SaidTo.Match(Narration(text)) is { Success: true } st && Person(st.Groups[1].Value) is { } listener && Likely(listener)) u.To = listener;
            u.Between.UnionWith(between);
            // "said a firm voice", "remarked the passenger": whoever was acting before isn't the one speaking.
            if (u.Unnamed) { u.Beat = null; u.AfterBeat = null; }
            u.Continues = continues && run is not null && run.Items[^1].Paragraph == p - 1;
            u.Gap = narration > 0 ? 1 : 0;
            actor = null; between.Clear(); narration = 0;
            if (run is null)
            {
                run = new SpeechModel.Run { Fits = Fits, Share = ctx.Share };
                runLines = [];
                runs.Add((run, runLines));
                if (ctx.FirstPerson) run.People.Add(Narrator);
            }
            run.Items.Add(u);
            runLines!.Add(lines);
        }
        bool? Fits(string name, string pronoun) => ctx.GenderOf(name) is { } g ? (g == 'm') == (pronoun == "he") : ctx.CanBe(name, pronoun) ? null : false;

        // Then one conversation at a time: everyone who could be speaking, and the likeliest person for each paragraph.
        var history = new List<(int End, List<string> Names)>();
        // Everyone the chapter's clues point at, busiest first: the chapter's cast.
        var cast = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (r, _) in runs)
            foreach (var u in r.Items)
            {
                void Count(string? name, double n) { if (name is { Length: > 0 } && name != ctx.NarratorName) cast[name] = cast.GetValueOrDefault(name) + n; }
                Count(u.Tag, 1); Count(u.To, 0.5); Count(u.Beat, 0.5); Count(u.AfterBeat, 0.5); Count(u.Actor, 0.5); Count(u.Near, 0.25); Count(u.NearBefore, 0.25);
            }
        var castTotal = Math.Max(1, cast.Values.Sum());
        var mainCast = cast.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).Take(8).Select(kv => kv.Key).ToList();
        foreach (var (r, _) in runs)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            void Could(string? name) { if (name is { Length: > 0 } && name != ctx.NarratorName && seen.Add(name)) r.People.Add(name); }
            foreach (var u in r.Items)
            {
                Could(u.Tag); Could(u.To); Could(u.Beat); Could(u.AfterBeat); Could(u.Actor); Could(u.Near); Could(u.NearBefore); Could(u.Lead); Could(u.Tail); Could(u.Intro);
                foreach (var n in u.Mentions) Could(n);
                foreach (var n in u.Between) Could(n);
            }
            // Whoever was talking in the last few stretches is likely still in the scene.
            for (var back = 0; back < history.Count; back++)
            {
                var (end, names) = history[history.Count - 1 - back];
                if (back >= 4 || r.Items[0].Paragraph - end > 40) break;
                foreach (var n in names)
                {
                    if (!r.Recent.ContainsKey(n)) r.Recent[n] = 1.0 / (back + 1);
                    if (seen.Add(n)) { r.People.Add(n); r.Carried.Add(n); }
                }
            }
            foreach (var n in mainCast) if (seen.Add(n)) { r.People.Add(n); r.Carried.Add(n); }
            if (r.People.Count > 14) r.People.RemoveRange(14, r.People.Count - 14);
            foreach (var n in r.People) if (cast.TryGetValue(n, out var share)) r.Cast[n] = share / castTotal;
            foreach (var u in r.Items)
            {
                if (u.Pronoun is null) continue;
                var could = r.People.Where(n => n != SpeechModel.Other && n.Length > 0 && n != u.To && Fits(n, u.Pronoun) != false).Take(2).ToList();
                if (could.Count == 1) u.OnlyFit = could[0];
                u.NoFit = could.Count == 0;
            }
            if (picks is not null) foreach (var u in r.Items) if (picks.TryGetValue(u.Paragraph, out var asked)) u.Picks = asked;
            if (named is not null)
                foreach (var u in r.Items)
                {
                    if (!named.TryGetValue(u.Paragraph, out var said)) continue;
                    // "The narrator reads it" is the narrator's own line in a first-person book, and otherwise nobody's.
                    var who = said == "?" || (said.Length == 0 && !r.People.Contains(Narrator)) ? SpeechModel.Other : said.Length == 0 ? Narrator : ctx.Canon(said);
                    if (!r.People.Contains(who)) r.People.Add(who);
                    u.Fixed = who;
                }
            SpeechModel.Place(r);
            history.Add((r.Items[^1].Paragraph, r.Items.SelectMany(u => new[] { u.Tag, u.To }).Where(n => n is { Length: > 0 } && n != ctx.NarratorName).Select(n => n!).Distinct().ToList()));
        }
        trace?.AddRange(runs.Select(r => r.Run));

        var placed = new List<RuleQuote>();
        foreach (var (r, allLines) in runs)
            for (var i = 0; i < r.Items.Count; i++)
            {
                var u = r.Items[i];
                var prev = i > 0 ? r.Items[i - 1] : null;
                u.Via = u.Speaker is null ? ""
                    : u.Fixed is not null ? "fixed"
                    : u.Sure < (u.Picks is not null ? AiSureEnoughAt(cutoff) : cutoff) ? "nearby"
                    : u.Speaker == u.Tag || (u.First && u.Speaker.Length == 0) ? "tag"
                    : u.Picks is { Count: > 1 } ? "ai"
                    : u.Continues && prev?.Speaker == u.Speaker ? "continued"
                    : u.Speaker == u.Beat || u.Speaker == u.AfterBeat || u.Speaker == u.Actor ? "beat"
                    : u.Pronoun is not null && (u.Speaker == u.Near || u.Speaker == u.NearBefore) ? "pronoun"
                    : prev?.To == u.Speaker ? "spoken to"
                    : "turns";
                foreach (var l in allLines[i])
                {
                    var q = l.Q;
                    if (l.Aside) { placed.Add(q); continue; }
                    // What a reader said about the line stands, whatever its own tag says.
                    if (u.Fixed is not null) q = q with { Speaker = u.Speaker, Via = u.Speaker is null ? q.Via : "fixed", Chance = 1 };
                    // A line with its own tag keeps it, but a tag everything else argues against is only a guess.
                    else if (q.Speaker is not null && r.People.IndexOf(q.Speaker) is >= 0 and var c) q = q with { Chance = u.Chances[c], Via = u.Chances[c] >= TagEnough ? "tag" : "nearby" };
                    else if (q.Speaker is null && u.Speaker is not null && u.Sure >= GuessEnough && !u.Unnamed) q = q with { Speaker = u.Speaker, Via = u.Via, Chance = u.Sure };
                    placed.Add(q);
                }
            }
        return placed.Concat(extra).OrderBy(q => q.Paragraph).ThenBy(q => q.Start).ToList();
    }
}
