using System.Text.RegularExpressions;

namespace Folio.Web.Services;

/// <summary>One quote in a chapter and who the rules think says it.</summary>
public record RuleQuote(int Paragraph, int Start, int End, string Text, string? Speaker, string Via, string Tone, string? Pronoun = null);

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
    private const string Name = @"((?:(?:Mr|Mrs|Ms|Miss|Dr|Prof|Professor|Sir|Lady|Lord|Madam|Madame|Captain|Uncle|Aunt|King|Queen|Prince|Princess|Father|Mother|Master)\.?\s+)?\p{Lu}[\p{L}'’-]+(?:\s+\p{Lu}[\p{L}'’-]+){0,2})";
    private static readonly HashSet<string> NotNames = new(StringComparer.Ordinal)
    {
        "He", "She", "They", "I", "We", "You", "It", "The", "A", "An", "But", "And", "Then", "So", "Or", "His", "Her", "Their", "My", "Our", "Your",
        "This", "That", "There", "Here", "What", "When", "Where", "Why", "How", "Who", "Yes", "No", "Oh", "Well", "Now", "Still", "Just", "Even",
        "If", "As", "At", "In", "On", "Of", "For", "With", "After", "Before", "Someone", "Somebody", "Everyone", "Nobody", "One", "Another",
        "Mum", "Mom", "Dad", "Sir", "Madam", "God", "Chapter", "Part", "Book", "Mr", "Mrs",
    };

    private static readonly Regex TagAfter = new($@"^[\s,;:—–-]*(?:{VerbRe})\s+{Name}", RegexOptions.Compiled);
    private static readonly Regex TagAfterName = new($@"^[\s,;:—–-]*{Name}\s+(?:\p{{L}}+ly\s+)?({VerbRe})\b", RegexOptions.Compiled);
    private static readonly Regex VerbAfter = new($@"^[\s,;:—–-]*(?:\p{{L}}+\s+){{0,3}}?({VerbRe})\b", RegexOptions.Compiled);
    private static readonly Regex TagBefore = new($@"{Name}\s+(?:\p{{L}}+ly\s+)?({VerbRe})(?:\s+\p{{L}}+){{0,4}}[\s,:—–-]*$", RegexOptions.Compiled);
    private static readonly Regex PronounTag = new($@"^[\s,;:—–-]*(?:(?:he|she)\s+(?:\p{{L}}+ly\s+)?({VerbRe})|({VerbRe})\s+(?:he|she))\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // A name doing something: "Ron looked up", "said Tom".
    private static readonly Regex NameActing = new($@"{Name}(?=\s+\p{{Ll}})|(?<=(?:{VerbRe})\s+){Name}", RegexOptions.Compiled);
    // "“Halt!” the guard shouted." / "said a voice": someone speaks, but not one of the named characters.
    private const string Det = @"(?:the|a|an|another|someone|somebody|one\s+of\s+the|his|her|my|their|our|its)";
    private static readonly Regex DescribedAfter = new($@"^[\s,;:—–-]*(?:{Det}\b(?:\s+[\p{{L}}'’-]+){{0,4}}?\s+(?:{VerbRe})|(?:{VerbRe})\s+{Det})\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DescribedBefore = new($@"\b{Det}\b(?:\s+[\p{{L}}'’-]+){{0,4}}?\s+(?:{VerbRe})[\s,:—–-]*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // "The note read, “Meet me at dawn.”" / "a word called “duty”": written or quoted words, not someone speaking.
    private static readonly Regex Written = new(@"(?:\b(?:note|letter|sign|message|text|screen|card|label|page|headline|inscription|caption|plaque|banner|email|e-mail|telegram|paper|poster|title|display|readout|it)\s+(?:\p{L}+ly\s+)?(?:read|reads|said|says|ran)|(?<![-\p{L}])(?:called|titled|named|entitled|labell?ed|marked|spelled|the\s+words?|the\s+phrase|the\s+term|the\s+name))[\s,:—–-]*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // "“Are you coming?” Nico didn't answer.": the name after the quote is the listener.
    private static readonly Regex Listening = new(@"\b(answer\w*|repl(?:y|ied|ies)|respon\w+|said\s+nothing|silen\w+|ignored|listened|waited|heard|thought|considered|pondered|wondered)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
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

    /// <summary>A capitalised word that's surely not a name ("The", "However", "She").</summary>
    public static bool IsCommonWord(string word) => NotNames.Contains(word) || CommonWords.Contains(word) || Titles.Contains(word);

    /// <summary>The character a name in the text means, or null if it isn't one: "To Reina" → Reina, "Rhodes" → Libby, "Magic" → null.</summary>
    public static string? NameOf(string raw, Context ctx) => Clean(raw) is { } n && ctx.Canon(n) is var c && ctx.Plausible(c) ? c : null;

    private static string? Clean(string? n)
    {
        if (n is null) return null;
        n = Regex.Replace(Regex.Replace(n, @"['’]s$|['’]$", ""), @"\s+", " ").Trim();
        // "To Reina", "Distantly Nico", "Whereas Nico": drop the words in front that aren't part of a name.
        var words = n.Split(' ').ToList();
        while (words.Count > 1 && !Titles.Contains(words[0].TrimEnd('.')) && (CommonWords.Contains(words[0]) || NotNames.Contains(words[0]) || words[0].EndsWith("ly", StringComparison.Ordinal)))
            words.RemoveAt(0);
        n = string.Join(' ', words);
        if (words.Any(w => CommonWords.Contains(w) || Regex.IsMatch(w, @"['’](d|ll|re|ve|m|t)$", RegexOptions.IgnoreCase))) return null;
        if (words.Count == 1 && n.EndsWith("ly", StringComparison.Ordinal) && n.Length > 4) return null;
        var first = n.Split(' ')[0].TrimEnd('.');
        if (NotNames.Contains(n) || (NotNames.Contains(first) && !Regex.IsMatch(first, "^(Mr|Mrs|Ms|Miss|Dr|Sir|Lady|Lord|Madam)$"))) return null;
        return n.Length is < 2 or > 40 ? null : n;
    }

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
    // "Libby Rhodes", "Nico de Varona": a first name and the surname people call them by.
    private static readonly Regex FullName = new(@"(?<!\p{L}[.!?]\s)\b(\p{Lu}\p{Ll}+)\s+(?:(?:de|da|di|du|del|della|van|von|der|le|la|al|el|bin|ibn|ben)\s+)?(\p{Lu}\p{Ll}{2,})\b(?!\s+\p{Lu})", RegexOptions.Compiled);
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

    /// <summary>
    /// What the rules learn from the whole book before placing lines: which surnames belong to whom
    /// ("Rhodes" is Libby), so "said Rhodes" and “Careful, Varona” point at the right people.
    /// </summary>
    public sealed class Context
    {
        public Dictionary<string, string> Aliases { get; } = new(StringComparer.Ordinal);
        /// <summary>Capitalised words seen mid-sentence ("asked Ron", "smoke, Rhodes"), so likely names, not "Very" or "Morning".</summary>
        public HashSet<string> Names { get; } = new(StringComparer.Ordinal);
        /// <summary>How often each word appears in lowercase ("magic", "will"): a capitalised one is then most likely just a sentence start.</summary>
        public Dictionary<string, int> Lower { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, int> Mid { get; } = new(StringComparer.Ordinal);

        /// <summary>Whether a name looks like a real person in this book, not a word that happened to start a sentence.</summary>
        public bool Plausible(string name)
        {
            foreach (var w in name.Split(' '))
            {
                if (Titles.Contains(w.TrimEnd('.'))) continue;
                // With the name finder's list, that decides; the capital-letter guesses are the fallback.
                // A name it saw only once still has to pass the lowercase test below ("Magic" once, "magic" often: no).
                // A name it missed (it doesn't know "M-Bot") still counts if the book uses it like a name, mid-sentence, a few times.
                if (Persons is not null)
                {
                    if (!Persons.Contains(w) && Mid.GetValueOrDefault(w) < 2) return false;
                    if (SurePersons.GetValueOrDefault(w)) continue;
                }
                var lower = Lower.GetValueOrDefault(w.ToLowerInvariant());
                if (lower > 0 && lower >= 2 * Math.Max(1, Mid.GetValueOrDefault(w))) return false;
            }
            return true;
        }

        /// <summary>In a first-person book, the narrator's own name ("Spensa"): people say it to "me", and it never has a speech tag of its own.</summary>
        public string? NarratorName { get; private set; }

        /// <summary>Words the name finder model marked as people's names; null when it hasn't run on this book.</summary>
        public HashSet<string>? Persons { get; private set; }
        private Dictionary<string, bool> SurePersons { get; } = new(StringComparer.Ordinal);

        /// <param name="people">What the name finder found ("Libby Rhodes" → 3), when it has run: then only its people count as names.</param>
        public static Context Learn(IEnumerable<string> text, IReadOnlyDictionary<string, int>? people = null)
        {
            var paragraphs = text as IReadOnlyList<string> ?? text.ToList();
            var ctx = new Context();
            if (people is not null)
            {
                ctx.Persons = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (name, n) in people)
                    foreach (var w in name.Split(' ').Where(w => w.Length > 1 && char.IsUpper(w[0])))
                    {
                        ctx.Persons.Add(w);
                        // A full name, or seen at least twice, is surely someone.
                        ctx.SurePersons.TryGetValue(w, out var sure);
                        ctx.SurePersons[w] = sure || n >= 2 || name.Contains(' ');
                    }
            }
            int firstTags = 0, allTags = 0;
            var tagged = new HashSet<string>(StringComparer.Ordinal);
            var calledOut = new Dictionary<string, int>(StringComparer.Ordinal);
            var pairs = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);   // surname → first names
            var alone = new Dictionary<string, int>(StringComparer.Ordinal);              // first name used on its own
            foreach (var para in paragraphs)
            {
                foreach (Match m in FullName.Matches(para))
                {
                    string first = m.Groups[1].Value, last = m.Groups[2].Value;
                    if (NotNames.Contains(first) || NotNames.Contains(last) || Titles.Contains(first)) continue;
                    if (ctx.Persons is not null && !(ctx.Persons.Contains(first) && ctx.Persons.Contains(last))) continue;
                    (pairs.TryGetValue(last, out var set) ? set : pairs[last] = []).Add(first);
                }
                foreach (Match m in Regex.Matches(para, @"\b(\p{Lu}\p{Ll}+)\b(?!\s+\p{Lu})")) alone[m.Groups[1].Value] = alone.GetValueOrDefault(m.Groups[1].Value) + 1;
                foreach (Match m in Regex.Matches(para, @"(?<=[\p{Ll},;”’""]\s+)(\p{Lu}\p{Ll}*(?:-\p{Lu}?\p{Ll}+)+|\p{Lu}\p{Ll}+)\b"))
                {
                    var w = m.Groups[1].Value;
                    if (NotNames.Contains(w) || Titles.Contains(w) || CommonWords.Contains(w)) continue;
                    ctx.Names.Add(w);
                    ctx.Mid[w] = ctx.Mid.GetValueOrDefault(w) + 1;
                }
                foreach (Match m in Regex.Matches(para, @"(?<![\p{L}'’])(\p{Ll}+)\b")) ctx.Lower[m.Groups[1].Value] = ctx.Lower.GetValueOrDefault(m.Groups[1].Value) + 1;
                // Speech tags and names called out, to tell a first-person book and its narrator's name.
                var spans = Dialogue.Quotes(para);
                for (var i = 0; i < spans.Count; i++)
                {
                    var after = para[spans[i].End..(i + 1 < spans.Count ? spans[i + 1].Start : para.Length)];
                    if (FirstTagAfter.IsMatch(after)) { firstTags++; allTags++; }
                    else if (TagAfter.Match(after) is { Success: true } t1 && Clean(t1.Groups[1].Value) is { } n1) { tagged.Add(n1); allTags++; }
                    else if (TagAfterName.Match(after) is { Success: true } t2 && Clean(t2.Groups[1].Value) is { } n2) { tagged.Add(n2); allTags++; }
                    else if (PronounTag.IsMatch(after)) allTags++;
                    if (Vocative.Match(para[spans[i].Start..spans[i].End]) is { Success: true } v && Clean(v.Groups[1].Success ? v.Groups[1].Value : v.Groups[2].Value) is { } to)
                        calledOut[to] = calledOut.GetValueOrDefault(to) + 1;
                }
            }
            if (firstTags > 0 && firstTags >= allTags / 10)
                ctx.NarratorName = calledOut.Where(kv => !tagged.Contains(kv.Key)).OrderByDescending(kv => kv.Value).Select(kv => kv.Key).FirstOrDefault();
            foreach (var (last, firsts) in pairs)
            {
                // Two Weasleys: "Weasley" alone could be either of them.
                var real = firsts.Where(f => alone.GetValueOrDefault(f) >= (ctx.Persons is null ? 2 : 1)).ToList();
                if (real.Count != 1) continue;
                ctx.Aliases[last] = real[0];
                ctx.Aliases[$"{real[0]} {last}"] = real[0];
            }
            // "Nico ran a hand through his hair": the first he/she/his after a name in the same sentence.
            foreach (var para in paragraphs)
                foreach (Match m in NameThenPronoun.Matches(Narration(para)))
                {
                    // Another person named in between: the pronoun could be theirs.
                    if (Capital.Matches(m.Groups[2].Value).Any(x => !IsCommonWord(x.Value))) continue;
                    var who = ctx.Canon(Regex.Replace(m.Groups[1].Value, @"['’]s$", ""));
                    var (he, she) = ctx.Pronouns.GetValueOrDefault(who);
                    ctx.Pronouns[who] = m.Groups[3].Value == "she" ? (he, she + 1) : (he + 1, she);
                }
            return ctx;
        }

        /// <summary>How often the narration calls each name "he" or "she".</summary>
        public Dictionary<string, (int He, int She)> Pronouns { get; } = new(StringComparer.Ordinal);

        /// <summary>Whether "he" (or "she") could be this person: false only when the book clearly calls them the other one.</summary>
        public bool CanBe(string name, string pronoun)
        {
            var (he, she) = Pronouns.GetValueOrDefault(name);
            return pronoun == "he" ? she <= he * 2 : he <= she * 2;
        }

        public string Canon(string name) => Aliases.TryGetValue(name, out var n) ? n : name;
    }

    private static readonly HashSet<string> Titles = new(StringComparer.Ordinal)
    {
        "Mr", "Mrs", "Ms", "Miss", "Dr", "Prof", "Professor", "Sir", "Lady", "Lord", "Madam", "Madame", "Captain", "Uncle", "Aunt",
        "King", "Queen", "Prince", "Princess", "Father", "Mother", "Master", "Old", "Young", "Little", "Big", "Saint", "St",
    };

    private sealed class Para(int p, List<Line> lines, string? speaker, string via)
    {
        public int P = p;
        public List<Line> Lines = lines;
        public string? Speaker = speaker;
        public string Via = via;
        public bool Continues;             // carries on the speech of the paragraph before (it had no closing quote mark)
        public bool Frozen;                // "the guard said": someone we can't name, so the turns leave it alone
    }

    private sealed class Line(RuleQuote q)
    {
        public RuleQuote Q = q;
        public bool Aside;                 // quoted words or writing, read by the narrator
        public bool Complete;              // the quote ends its own sentence ("…late." not "…late,")
        public string? To;                 // who the line is spoken to
        public string? Pronoun;            // "she said": we know it's a tag, not who
    }

    /// <summary>Bumped when the rules change, so cached results are worked out again.</summary>
    public const int Version = 9;

    /// <summary>Every placed line in a book (quote key → [speaker, tone]) and the people who speak them, busiest first.</summary>
    public static async Task<BookSpeakers> ResolveBookAsync(string epubPath, IReadOnlyDictionary<string, int>? people, CancellationToken ct)
    {
        var chapters = new List<List<string>>();
        await foreach (var c in EpubHandler.ReadParagraphsAsync(epubPath).WithCancellation(ct)) chapters.Add(c.Paragraphs);
        return ResolveBook(chapters, people);
    }

    /// <param name="Lines">Quote key → [speaker, tone, how]: only quotes that have one answer wherever they appear in the book.</param>
    /// <param name="Context">"key~key of the quote before" → the same, for words different people say ("Yes.", "What?").</param>
    public record BookSpeakers(Dictionary<string, string[]> Lines, Dictionary<string, string[]> Context, List<RulePerson> People);

    /// <summary>The lookup key for a quote in its place: its own key and the key of the quote before it in the chapter.</summary>
    public static string ContextKey(string key, string? previous) => $"{key}~{previous}";

    public static BookSpeakers ResolveBook(List<List<string>> chapters, IReadOnlyDictionary<string, int>? found = null)
    {
        var ctx = Context.Learn(chapters.SelectMany(c => c), found);
        var known = new HashSet<string>(StringComparer.Ordinal);
        var lines = new Dictionary<string, string[]>();
        var count = new Dictionary<string, int>(StringComparer.Ordinal);
        var votes = new Dictionary<string, (int He, int She)>(StringComparer.Ordinal);
        void Vote(string who, string pronoun)
        {
            var (he, she) = votes.GetValueOrDefault(who);
            votes[who] = pronoun is "he" or "his" or "him" ? (he + 1, she) : (he, she + 1);
        }
        // The same words can be different people's in different places, so collect every answer for a key first.
        var byKey = new Dictionary<string, List<string[]?>>(StringComparer.Ordinal);
        var byContext = new Dictionary<string, List<string[]?>>(StringComparer.Ordinal);
        static void Note(Dictionary<string, List<string[]?>> map, string key, string[]? value) => (map.TryGetValue(key, out var l) ? l : map[key] = []).Add(value);
        foreach (var paras in chapters)
        {
            string? previous = null;
            foreach (var q in Resolve(paras, known, ctx))
            {
                var key = Dialogue.Key(q.Text);
                string[]? value = q.Speaker is null ? null : [q.Speaker, q.Tone, q.Via];
                Note(byKey, key, value);
                Note(byContext, ContextKey(key, previous), value);
                previous = key;
                if (q.Speaker is null) continue;
                if (q.Speaker == Narrator) continue;   // "I said": the narrator, not a character
                known.Add(q.Speaker);
                count[q.Speaker] = count.GetValueOrDefault(q.Speaker) + 1;
                // "…,” she said, placed by a name nearby or the turns: a vote for she.
                if (q.Pronoun is not null && q.Via is "pronoun" or "nearby" or "turns" or "spoken to") Vote(q.Speaker, q.Pronoun);
            }
        }
        // One answer everywhere: by the words alone. Otherwise by the words and the quote before them, where that settles it.
        static string[]? Agreed(List<string[]?> all) => all[0] is { } first && all.All(v => v is not null && v[0] == first[0]) ? (all.Any(v => v![2] == "nearby") ? [first[0], first[1], "nearby"] : first) : null;
        var context = new Dictionary<string, string[]>();
        foreach (var (key, all) in byKey) if (Agreed(all) is { } one) lines[key] = one;
        foreach (var (key, all) in byContext) if (!lines.ContainsKey(key[..key.IndexOf('~')]) && Agreed(all) is { } one) context[key] = one;
        string? GenderOf(string who)
        {
            var (he, she) = votes.GetValueOrDefault(who);
            var (he2, she2) = ctx.Pronouns.GetValueOrDefault(who);   // from the narration
            he += he2; she += she2;
            if (he + she < 2) return null;
            return he > she * 2 ? "m" : she > he * 2 ? "f" : null;
        }
        var people = count.Where(kv => kv.Value >= 1).OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new RulePerson(kv.Key, kv.Value, GenderOf(kv.Key))).ToList();
        return new BookSpeakers(lines, context, people);
    }

    /// <summary>Every quote in a chapter, with the rules' speaker where they can tell (null where they can't).</summary>
    public static List<RuleQuote> Resolve(List<string> paras, IEnumerable<string>? knownNames = null, Context? ctx = null)
    {
        ctx ??= Context.Learn(paras);
        var speakers = new HashSet<string>((knownNames ?? []).Select(ctx.Canon), StringComparer.Ordinal);
        string? Canon(string? n) => n is null ? null : ctx.Canon(n);
        string? Person(string? raw) => Canon(Clean(raw)) is { } n && ctx.Plausible(n) ? n : null;
        bool Likely(string? n) => n is not null && (speakers.Contains(n) || ctx.Names.Contains(n.Split(' ')[0]) || ctx.Aliases.ContainsKey(n));

        // "…,” she said: the nearest name doing something in the narration before it.
        (string? Name, bool Here) Nearest(int p, int upTo)
        {
            for (int q = p, end = upTo; q >= Math.Max(0, p - 3); q--, end = int.MaxValue)
            {
                var text = paras[q].ToCharArray();
                foreach (var (s, e) in Dialogue.Quotes(paras[q])) Array.Fill(text, ' ', s, e - s);
                var hits = NameActing.Matches(new string(text, 0, Math.Min(end, text.Length))).Select(m => Person(m.Groups[m.Groups[1].Success ? 1 : 2].Value))
                    .Where(n => n is not null).ToList();
                if (hits.LastOrDefault(speakers.Contains) is { } known) return (known, q == p);
                if (hits.Count > 0) return (hits[^1], q == p);
            }
            return (null, false);
        }

        // Pass 1, one paragraph at a time: tags, beats, who's being spoken to.
        var paraLines = new List<Para>();
        var extra = new List<RuleQuote>();   // lines settled on their own, outside the back-and-forth: thoughts, notes, quoted words
        var unclosedAt = -2;                  // the last paragraph whose speech ran on with no closing quote mark
        string? actor = null;   // "Libby broke off." just before: the next untagged line is hers
        var runs = new List<int>();   // index into paraLines where each conversation starts
        for (var p = 0; p < paras.Count; p++)
        {
            var text = paras[p];
            var spans = Dialogue.Quotes(text);
            if (spans.Count == 0)
            {
                if (text.Length > 200) { runs.Add(paraLines.Count); actor = null; }   // long narration ends a conversation
                else
                {
                    // The last person doing something in the paragraph: "I pulled on my boots. M-Bot hovered up to eye level."
                    actor = null;
                    foreach (var sentence in Sentences.Split(text))
                        if (Acts.Match(sentence) is { Success: true } a && Person(a.Groups[1].Value) is { } who && Likely(who)) actor = who;
                }
                continue;
            }
            var lines = new List<Line>();
            string? paraSpeaker = null;
            var via = "";
            bool frozen = false, thought = false;
            var continues = unclosedAt == p - 1 && spans[0].Start == text.Length - text.TrimStart().Length;
            unclosedAt = spans[^1].End == text.Length && !Closers.Contains(text[^1]) ? p : -2;
            for (var i = 0; i < spans.Count; i++)
            {
                var (s, e) = spans[i];
                var after = text[e..(i + 1 < spans.Count ? spans[i + 1].Start : text.Length)];
                var before = text[(i > 0 ? spans[i - 1].End : 0)..s];
                string? who = null, verb = null, pronoun = null;
                if (TagAfter.Match(after) is { Success: true } m1) { who = Person(m1.Groups[1].Value); verb = Regex.Match(after, VerbRe).Value; }
                else if (TagAfterName.Match(after) is { Success: true } m2) { who = Person(m2.Groups[1].Value); verb = m2.Groups[2].Value; }
                else if (TagBefore.Match(before) is { Success: true } m3) { who = Person(m3.Groups[1].Value); verb = m3.Groups[2].Value; }
                var first = false;
                if (who is null && (FirstTagAfter.Match(after) is { Success: true } f1 ? f1 : FirstTagBefore.Match(before)) is { Success: true } f)
                {
                    verb = f.Groups[1].Success ? f.Groups[1].Value : f.Groups[2].Value;
                    first = true;
                }
                else if (who is null && PronounTag.Match(after) is { Success: true } m5)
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
                    else if (DescribedAfter.IsMatch(after) || DescribedBefore.IsMatch(before)) frozen = true;
                    else if (verb is null && inner.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 5 && !Regex.IsMatch(inner, @"[,.!?…—–-]$")
                        && (Regex.IsMatch(before, @"[\p{L}\p{N}]\s*$") || Regex.IsMatch(after, @"^\s+\p{Ll}"))) aside = "words";
                }
                who = first || aside is not null ? Narrator : Canon(who);
                if (who is not null && aside is null) { if (!first) speakers.Add(who); paraSpeaker ??= who; via = "tag"; }
                var line = new Line(new RuleQuote(p, s, e, quote, who, aside ?? (who is null ? "" : "tag"), ToneOf(verb), pronoun)) { Pronoun = pronoun, Aside = aside is not null, Complete = complete };
                if (aside is null && Vocative.Match(quote) is { Success: true } v && Person(v.Groups[1].Success ? v.Groups[1].Value : v.Groups[2].Value) is { } to && Likely(to)) line.To = to;
                if (aside is null && (ToMe.IsMatch(after) || (line.To is not null && line.To == ctx.NarratorName))) line.To = Narrator;
                // "“Fine.” He shrugged.": acting right after a finished line.
                if (aside is null && complete && pronoun is null && who is null && !Listening.IsMatch(after) && AnyPronounBeat.Match(after) is { Success: true } ab)
                    line.Pronoun = ab.Groups[1].Value.ToLowerInvariant();
                lines.Add(line);
            }
            var all = lines;
            lines = all.Where(l => !l.Aside).ToList();
            if (lines.Count == 0) { extra.AddRange(all.Select(l => l.Q)); actor = null; continue; }
            // The speech of the paragraph before ran on with no closing quote mark: the same person is still talking.
            if (paraSpeaker is null && continues && paraLines.Count > 0 && paraLines[^1].P == p - 1 && paraLines[^1].Speaker is { } same) { paraSpeaker = same; via = "continued"; }
            // "He buzzed back and forth. “I am angry, Spensa!”": a pronoun acting before the quote.
            if (PronounBeat.Match(text[..spans[0].Start]) is { Success: true } pb)
                foreach (var l in lines) l.Pronoun ??= pb.Groups[1].Value.ToLowerInvariant();
            // A pronoun tag with someone named earlier in this same paragraph: "Hermione looked up. “Hi,” she said."
            if (paraSpeaker is null && lines.FirstOrDefault(l => l.Pronoun is not null) is { } pl && Nearest(p, pl.Q.Start) is ({ } near, true))
            { paraSpeaker = near; via = "pronoun"; }
            // "Martha sighed. “…”"
            if (paraSpeaker is null && Beat.Match(text[..spans[0].Start]) is { Success: true } beat && Person(beat.Groups[1].Value) is { } b && !b.StartsWith("Old ")) { paraSpeaker = b; via = "beat"; }
            // "“Fine.” Nico shrugged.": the action right after a finished line (unless it's about someone not answering).
            if (paraSpeaker is null)
                for (var i = 0; i < spans.Count && paraSpeaker is null; i++)
                {
                    var l = all[i];
                    if (l.Aside || !l.Complete) continue;
                    var after = text[spans[i].End..(i + 1 < spans.Count ? spans[i + 1].Start : text.Length)];
                    if (Listening.IsMatch(after)) continue;
                    if (Beat.Match(after) is { Success: true } ba && Person(ba.Groups[1].Value) is { } who && Likely(who)) { paraSpeaker = who; via = "beat"; }
                }
            // "“No, from—” / Libby broke off, counting to three. / “He's a project manager now.”"
            // Also "M-Bot hovered up to eye level. / “A jungle?” he asked." (he or she: the one just named).
            if (paraSpeaker is null && actor is not null && lines.All(l => l.Pronoun is null || ctx.CanBe(actor, l.Pronoun))) { paraSpeaker = actor; via = "beat"; }
            // He or she, and only one person it could be: named in the narration of this or the last two paragraphs,
            // or speaking there. (Never the "I" of a first-person book, nor whoever is being spoken to.)
            if (paraSpeaker is null && lines.FirstOrDefault(l => l.Pronoun is not null) is { } pron)
            {
                var to = lines.Select(l => l.To).FirstOrDefault(t => t is not null);
                var cands = new HashSet<string>(StringComparer.Ordinal);
                for (var q = p; q >= Math.Max(0, p - 2); q--)
                {
                    var narration = q == p ? Narration(paras[q])[..pron.Q.Start] : Narration(paras[q]);
                    foreach (Match m in Capital.Matches(narration))
                        if (Person(m.Value) is { } n && Likely(n)) cands.Add(n);
                    // Anyone doing something there counts too, known or not: more candidates only makes us less sure.
                    foreach (Match m in NameActing.Matches(narration))
                        if (Person(m.Groups[m.Groups[1].Success ? 1 : 2].Value) is { } n) cands.Add(n);
                }
                // Everyone speaking in this conversation so far could be the "he".
                foreach (var r in paraLines.Skip(runs.Count > 0 ? runs[^1] : 0).Where(r => r.P >= p - 12)) if (r.Speaker is not null) cands.Add(r.Speaker);
                cands.Remove(Narrator);
                if (ctx.NarratorName is not null) cands.Remove(ctx.NarratorName);
                if (to is not null) cands.Remove(to);
                cands.RemoveWhere(c => !ctx.CanBe(c, pron.Pronoun!));
                // The one who just spoke rarely speaks again in the next paragraph: that's for the turns to settle.
                if (cands.Count == 1 && (paraLines.Count == 0 || paraLines[^1].P != p - 1 || paraLines[^1].Speaker != cands.First())) { paraSpeaker = cands.First(); via = "pronoun"; }
            }
            if (paraSpeaker == lines.Select(l => l.To).FirstOrDefault(t => t is not null) && via != "tag") { paraSpeaker = null; via = ""; }   // you don't talk to yourself
            actor = null;
            if (thought)
            {
                extra.AddRange(all.Select(l => l.Q.Speaker is null && paraSpeaker is not null ? l.Q with { Speaker = paraSpeaker, Via = via } : l.Q));
                continue;
            }
            paraLines.Add(new Para(p, all, paraSpeaker, via) { Continues = continues, Frozen = frozen && paraSpeaker is null });
        }

        // Pass 2, one conversation at a time: when only two people are talking, lines go back and forth,
        // and a line spoken to one of them is the other's.
        runs.Add(paraLines.Count);
        var start = 0;
        foreach (var end in runs.Distinct().Order())
        {
            if (end <= start) continue;
            var run = paraLines.GetRange(start, end - start);
            var speakerOf = run.Select(r => r.Speaker).ToArray();
            var viaOf = run.Select(r => r.Via).ToArray();
            List<string> People() => speakerOf.Concat(run.SelectMany(r => r.Lines.Select(l => l.To))).OfType<string>().Distinct().ToList();
            string? ToOf(int i) => run[i].Lines.Select(l => l.To).FirstOrDefault(t => t is not null);
            for (var round = 0; round < 2; round++)
            {
                // One speech over several paragraphs: the same person, whichever end we know.
                for (var changed = true; changed;)
                {
                    changed = false;
                    for (var i = 1; i < run.Count; i++)
                    {
                        if (!run[i].Continues || run[i].P != run[i - 1].P + 1) continue;
                        if (speakerOf[i] is null && speakerOf[i - 1] is { } before) { speakerOf[i] = before; viaOf[i] = "continued"; changed = true; }
                        else if (speakerOf[i - 1] is null && speakerOf[i] is { } after && !run[i - 1].Frozen) { speakerOf[i - 1] = after; viaOf[i - 1] = "continued"; changed = true; }
                    }
                }
                var people = People();
                if (people.Count == 2)
                {
                    string Other(string who) => who == people[0] ? people[1] : people[0];
                    for (var i = 0; i < run.Count; i++)
                        if (speakerOf[i] is null && !run[i].Frozen && ToOf(i) is { } to && people.Contains(to)) { speakerOf[i] = Other(to); viaOf[i] = "spoken to"; }
                    for (var changed = true; changed;)
                    {
                        changed = false;
                        for (var i = 0; i < run.Count; i++)
                        {
                            if (speakerOf[i] is not null || run[i].Frozen) continue;
                            // Carrying on a speech isn't a new turn; and an unnamed voice just before or after breaks the pattern.
                            if (run[i].Continues) { if (i > 0 && speakerOf[i - 1] is { } same) { speakerOf[i] = same; viaOf[i] = "continued"; changed = true; } continue; }
                            if (i > 0 && run[i - 1].Frozen) continue;
                            if (i > 0 && speakerOf[i - 1] is { } prev) { speakerOf[i] = Other(prev); viaOf[i] = "turns"; changed = true; }
                            else if (i + 1 < run.Count && !run[i + 1].Frozen && speakerOf[i + 1] is { } next)
                            { speakerOf[i] = run[i + 1].Continues ? next : Other(next); viaOf[i] = run[i + 1].Continues ? "continued" : "turns"; changed = true; }
                        }
                    }
                }
                // A pronoun tag the turns couldn't place: the nearest name before it, unless that's who just spoke.
                for (var i = 0; i < run.Count; i++)
                {
                    if (speakerOf[i] is not null || run[i].Frozen || run[i].Lines.FirstOrDefault(l => l.Pronoun is not null) is not { } pl) continue;
                    if (Nearest(run[i].P, pl.Q.Start).Name is not { } near) continue;
                    var prev = i > 0 ? speakerOf[i - 1] : null;
                    if (near == prev && People().FirstOrDefault(x => x != prev && x != ToOf(i)) is { } other) near = other;
                    if (near == ToOf(i)) continue;
                    speakerOf[i] = near; viaOf[i] = "nearby";   // a guess: the reader can leave it to the narrator
                }
            }
            for (var i = 0; i < run.Count; i++)
                foreach (var l in run[i].Lines)
                    if (l.Q.Speaker is null && speakerOf[i] is not null) l.Q = l.Q with { Speaker = speakerOf[i], Via = viaOf[i] };
            start = end;
        }
        return paraLines.SelectMany(r => r.Lines.Select(l => l.Q)).Concat(extra).OrderBy(q => q.Paragraph).ThenBy(q => q.Start).ToList();
    }
}
