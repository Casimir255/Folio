using System.Text.RegularExpressions;

namespace Folio.Web.Services;

/// <summary>One quote in a chapter and who the rules think says it.</summary>
public record RuleQuote(int Paragraph, int Start, int End, string Text, string? Speaker, string Via, string Tone);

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
        "whined", "conceded", "snarled", "giggled", "wept",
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
    private static readonly Regex Beat = new($@"^\s*{Name}\s+\p{{Ll}}", RegexOptions.Compiled);

    private static string? Clean(string? n)
    {
        if (n is null) return null;
        n = Regex.Replace(Regex.Replace(n, @"['’]s$", ""), @"\s+", " ").Trim();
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
    private static readonly Regex Acts = new(@"^\s*(\p{Lu}\p{Ll}+)\s+(?:\p{Ll}+ly\s+)?\p{Ll}", RegexOptions.Compiled);

    /// <summary>
    /// What the rules learn from the whole book before placing lines: which surnames belong to whom
    /// ("Rhodes" is Libby), so "said Rhodes" and “Careful, Varona” point at the right people.
    /// </summary>
    public sealed class Context
    {
        public Dictionary<string, string> Aliases { get; } = new(StringComparer.Ordinal);
        /// <summary>Capitalised words seen mid-sentence ("asked Ron", "smoke, Rhodes"), so likely names, not "Very" or "Morning".</summary>
        public HashSet<string> Names { get; } = new(StringComparer.Ordinal);

        public static Context Learn(IEnumerable<string> paragraphs)
        {
            var ctx = new Context();
            var pairs = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);   // surname → first names
            var alone = new Dictionary<string, int>(StringComparer.Ordinal);              // first name used on its own
            foreach (var para in paragraphs)
            {
                foreach (Match m in FullName.Matches(para))
                {
                    string first = m.Groups[1].Value, last = m.Groups[2].Value;
                    if (NotNames.Contains(first) || NotNames.Contains(last) || Titles.Contains(first)) continue;
                    (pairs.TryGetValue(last, out var set) ? set : pairs[last] = []).Add(first);
                }
                foreach (Match m in Regex.Matches(para, @"\b(\p{Lu}\p{Ll}+)\b(?!\s+\p{Lu})")) alone[m.Groups[1].Value] = alone.GetValueOrDefault(m.Groups[1].Value) + 1;
                foreach (Match m in Regex.Matches(para, @"(?<=[\p{Ll},;]\s+)(\p{Lu}\p{Ll}+)\b"))
                    if (!NotNames.Contains(m.Groups[1].Value) && !Titles.Contains(m.Groups[1].Value)) ctx.Names.Add(m.Groups[1].Value);
            }
            foreach (var (last, firsts) in pairs)
            {
                // Two Weasleys: "Weasley" alone could be either of them.
                var real = firsts.Where(f => alone.GetValueOrDefault(f) >= 2).ToList();
                if (real.Count != 1) continue;
                ctx.Aliases[last] = real[0];
                ctx.Aliases[$"{real[0]} {last}"] = real[0];
            }
            return ctx;
        }

        public string Canon(string name) => Aliases.TryGetValue(name, out var n) ? n : name;
    }

    private static readonly HashSet<string> Titles = new(StringComparer.Ordinal)
    {
        "Mr", "Mrs", "Ms", "Miss", "Dr", "Prof", "Professor", "Sir", "Lady", "Lord", "Madam", "Madame", "Captain", "Uncle", "Aunt",
        "King", "Queen", "Prince", "Princess", "Father", "Mother", "Master", "Old", "Young", "Little", "Big", "Saint", "St",
    };

    private sealed class Line(RuleQuote q)
    {
        public RuleQuote Q = q;
        public string? To;                 // who the line is spoken to
        public string? Pronoun;            // "she said": we know it's a tag, not who
    }

    /// <summary>Bumped when the rules change, so cached results are worked out again.</summary>
    public const int Version = 2;

    /// <summary>Every placed line in a book: quote key → [speaker, tone].</summary>
    public static async Task<Dictionary<string, string[]>> ResolveBookAsync(string epubPath, CancellationToken ct)
    {
        var chapters = new List<List<string>>();
        await foreach (var c in EpubHandler.ReadParagraphsAsync(epubPath).WithCancellation(ct)) chapters.Add(c.Paragraphs);
        var ctx = Context.Learn(chapters.SelectMany(c => c));
        var known = new HashSet<string>(StringComparer.Ordinal);
        var lines = new Dictionary<string, string[]>();
        foreach (var paras in chapters)
            foreach (var q in Resolve(paras, known, ctx))
            {
                if (q.Speaker is null) continue;
                known.Add(q.Speaker);
                lines[Dialogue.Key(q.Text)] = [q.Speaker, q.Tone];
            }
        return lines;
    }

    /// <summary>Every quote in a chapter, with the rules' speaker where they can tell (null where they can't).</summary>
    public static List<RuleQuote> Resolve(List<string> paras, IEnumerable<string>? knownNames = null, Context? ctx = null)
    {
        ctx ??= Context.Learn(paras);
        var speakers = new HashSet<string>((knownNames ?? []).Select(ctx.Canon), StringComparer.Ordinal);
        string? Canon(string? n) => n is null ? null : ctx.Canon(n);
        bool Likely(string? n) => n is not null && (speakers.Contains(n) || ctx.Names.Contains(n.Split(' ')[0]) || ctx.Aliases.ContainsKey(n));

        // "…,” she said: the nearest name doing something in the narration before it.
        (string? Name, bool Here) Nearest(int p, int upTo)
        {
            for (int q = p, end = upTo; q >= Math.Max(0, p - 3); q--, end = int.MaxValue)
            {
                var text = paras[q].ToCharArray();
                foreach (var (s, e) in Dialogue.Quotes(paras[q])) Array.Fill(text, ' ', s, e - s);
                var hits = NameActing.Matches(new string(text, 0, Math.Min(end, text.Length))).Select(m => Canon(Clean(m.Groups[m.Groups[1].Success ? 1 : 2].Value)))
                    .Where(n => n is not null).ToList();
                if (hits.LastOrDefault(speakers.Contains) is { } known) return (known, q == p);
                if (hits.Count > 0) return (hits[^1], q == p);
            }
            return (null, false);
        }

        // Pass 1, one paragraph at a time: tags, beats, who's being spoken to.
        var paraLines = new List<(int P, List<Line> Lines, string? Speaker, string Via)>();
        string? actor = null;   // "Libby broke off." just before: the next untagged line is hers
        var runs = new List<int>();   // index into paraLines where each conversation starts
        for (var p = 0; p < paras.Count; p++)
        {
            var text = paras[p];
            var spans = Dialogue.Quotes(text);
            if (spans.Count == 0)
            {
                if (text.Length > 200) { runs.Add(paraLines.Count); actor = null; }   // long narration ends a conversation
                else actor = Acts.Match(text) is { Success: true } a && Canon(Clean(a.Groups[1].Value)) is { } who && Likely(who) ? who : null;
                continue;
            }
            var lines = new List<Line>();
            string? paraSpeaker = null;
            var via = "";
            for (var i = 0; i < spans.Count; i++)
            {
                var (s, e) = spans[i];
                var after = text[e..(i + 1 < spans.Count ? spans[i + 1].Start : text.Length)];
                var before = text[(i > 0 ? spans[i - 1].End : 0)..s];
                string? who = null, verb = null, pronoun = null;
                if (TagAfter.Match(after) is { Success: true } m1) { who = Clean(m1.Groups[1].Value); verb = Regex.Match(after, VerbRe).Value; }
                else if (TagAfterName.Match(after) is { Success: true } m2) { who = Clean(m2.Groups[1].Value); verb = m2.Groups[2].Value; }
                else if (TagBefore.Match(before) is { Success: true } m3) { who = Clean(m3.Groups[1].Value); verb = m3.Groups[2].Value; }
                if (who is null && PronounTag.Match(after) is { Success: true } m5)
                {
                    verb = m5.Groups[1].Success ? m5.Groups[1].Value : m5.Groups[2].Value;
                    pronoun = Regex.Match(m5.Value, @"\b(he|she)\b", RegexOptions.IgnoreCase).Value.ToLowerInvariant();
                }
                else if (who is null && VerbAfter.Match(after) is { Success: true } m4) verb = m4.Groups[1].Value;   // the tone, at least
                who = Canon(who);
                if (who is not null) { speakers.Add(who); paraSpeaker ??= who; via = "tag"; }
                var quote = text[s..e];
                var line = new Line(new RuleQuote(p, s, e, quote, who, who is null ? "" : "tag", ToneOf(verb))) { Pronoun = pronoun };
                if (Vocative.Match(quote) is { Success: true } v && Canon(Clean(v.Groups[1].Success ? v.Groups[1].Value : v.Groups[2].Value)) is { } to && Likely(to)) line.To = to;
                lines.Add(line);
            }
            // A pronoun tag with someone named earlier in this same paragraph: "Hermione looked up. “Hi,” she said."
            if (paraSpeaker is null && lines.FirstOrDefault(l => l.Pronoun is not null) is { } pl && Nearest(p, pl.Q.Start) is ({ } near, true))
            { paraSpeaker = near; via = "pronoun"; }
            // "Martha sighed. “…”"
            if (paraSpeaker is null && Beat.Match(text[..spans[0].Start]) is { Success: true } beat && Canon(Clean(beat.Groups[1].Value)) is { } b && !b.StartsWith("Old ")) { paraSpeaker = b; via = "beat"; }
            // "“No, from—” / Libby broke off, counting to three. / “He's a project manager now.”"
            if (paraSpeaker is null && actor is not null && lines.All(l => l.Pronoun is null)) { paraSpeaker = actor; via = "beat"; }
            if (paraSpeaker == lines.Select(l => l.To).FirstOrDefault(t => t is not null) && via != "tag") { paraSpeaker = null; via = ""; }   // you don't talk to yourself
            actor = null;
            paraLines.Add((p, lines, paraSpeaker, via));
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
                var people = People();
                if (people.Count == 2)
                {
                    string Other(string who) => who == people[0] ? people[1] : people[0];
                    for (var i = 0; i < run.Count; i++)
                        if (speakerOf[i] is null && ToOf(i) is { } to && people.Contains(to)) { speakerOf[i] = Other(to); viaOf[i] = "spoken to"; }
                    for (var changed = true; changed;)
                    {
                        changed = false;
                        for (var i = 0; i < run.Count; i++)
                        {
                            if (speakerOf[i] is not null) continue;
                            var from = (i > 0 ? speakerOf[i - 1] : null) ?? (i + 1 < run.Count ? speakerOf[i + 1] : null);
                            if (from is null) continue;
                            speakerOf[i] = Other(from); viaOf[i] = "turns"; changed = true;
                        }
                    }
                }
                // A pronoun tag the turns couldn't place: the nearest name before it, unless that's who just spoke.
                for (var i = 0; i < run.Count; i++)
                {
                    if (speakerOf[i] is not null || run[i].Lines.FirstOrDefault(l => l.Pronoun is not null) is not { } pl) continue;
                    if (Nearest(run[i].P, pl.Q.Start).Name is not { } near) continue;
                    var prev = i > 0 ? speakerOf[i - 1] : null;
                    if (near == prev && People().FirstOrDefault(x => x != prev && x != ToOf(i)) is { } other) near = other;
                    if (near == ToOf(i)) continue;
                    speakerOf[i] = near; viaOf[i] = "pronoun";
                }
            }
            for (var i = 0; i < run.Count; i++)
                foreach (var l in run[i].Lines)
                    if (l.Q.Speaker is null && speakerOf[i] is not null) l.Q = l.Q with { Speaker = speakerOf[i], Via = viaOf[i] };
            start = end;
        }
        return paraLines.SelectMany(r => r.Lines.Select(l => l.Q)).ToList();
    }
}
