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
        "joked", "teased", "went on", "piped up", "spoke", "confirmed", "corrected", "promised", "reminded", "ordered", "commanded", "begged",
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

    /// <summary>Every quote in a chapter, with the rules' speaker where they can tell (null where they can't).</summary>
    public static List<RuleQuote> Resolve(List<string> paras, IEnumerable<string>? knownNames = null)
    {
        var all = new List<RuleQuote>();
        var speakers = new HashSet<string>(knownNames ?? [], StringComparer.Ordinal);   // names seen in a real tag
        // "…,” she said: the nearest name before it that belongs to someone who speaks.
        // Someone named earlier in the same paragraph comes first ("Hermione looked up. “Hi,” she said.").
        (string? Name, bool Here) Nearest(int p, int upTo)
        {
            for (int q = p, end = upTo; q >= Math.Max(0, p - 3); q--, end = int.MaxValue)
            {
                // Only the narration counts, not names said inside the quotes.
                var text = paras[q].ToCharArray();
                foreach (var (s, e) in Dialogue.Quotes(paras[q])) Array.Fill(text, ' ', s, e - s);
                var hits = NameActing.Matches(new string(text, 0, Math.Min(end, text.Length))).Select(m => Clean(m.Groups[m.Groups[1].Success ? 1 : 2].Value))
                    .Where(n => n is not null).ToList();
                // Someone who has spoken before beats a name that might be a place or a thing.
                if (hits.LastOrDefault(speakers.Contains) is { } known) return (known, q == p);
                if (hits.Count > 0) return (hits[^1], q == p);
            }
            return (null, false);
        }
        var recent = new List<string>();   // speakers of the last quoted paragraphs, newest first
        for (var p = 0; p < paras.Count; p++)
        {
            var text = paras[p];
            var spans = Dialogue.Quotes(text);
            if (spans.Count == 0) { if (text.Length > 200) recent.Clear(); continue; }
            var quotes = new List<RuleQuote>();
            string? paraSpeaker = null;
            var via = "paragraph";
            for (var i = 0; i < spans.Count; i++)
            {
                var (s, e) = spans[i];
                var after = text[e..(i + 1 < spans.Count ? spans[i + 1].Start : text.Length)];
                var before = text[(i > 0 ? spans[i - 1].End : 0)..s];
                string? who = null, verb = null;
                if (TagAfter.Match(after) is { Success: true } m1) { who = Clean(m1.Groups[1].Value); verb = Regex.Match(after, VerbRe).Value; }
                else if (TagAfterName.Match(after) is { Success: true } m2) { who = Clean(m2.Groups[1].Value); verb = m2.Groups[2].Value; }
                else if (TagBefore.Match(before) is { Success: true } m3) { who = Clean(m3.Groups[1].Value); verb = m3.Groups[2].Value; }
                var how = "tag";
                if (who is null && PronounTag.Match(after) is { Success: true } m5)
                {
                    verb = m5.Groups[1].Success ? m5.Groups[1].Value : m5.Groups[2].Value;
                    var (near, here) = Nearest(p, s);
                    // In a back-and-forth, "she snapped" after Ron spoke is the other one, unless she's named right here.
                    who = !here && near is not null && recent.Count >= 2 && recent[0] == near ? recent[1] : near;
                    how = "pronoun";
                }
                else if (who is null && VerbAfter.Match(after) is { Success: true } m4) verb = m4.Groups[1].Value;   // the tone, at least
                if (who is not null)
                {
                    if (how == "tag") speakers.Add(who);
                    paraSpeaker ??= who; via = how;
                }
                quotes.Add(new RuleQuote(p, s, e, text[s..e], who, who is null ? "" : how, ToneOf(verb)));
            }
            // "Martha sighed. “…”"
            if (paraSpeaker is null && Beat.Match(text[..spans[0].Start]) is { Success: true } beat && Clean(beat.Groups[1].Value) is { } b) { paraSpeaker = b; via = "beat"; }
            // Two people taking turns: an untagged line goes to whoever didn't speak last.
            if (paraSpeaker is null && recent.Count >= 2 && recent[0] != recent[1]) { paraSpeaker = recent[1]; via = "turns"; }
            quotes = quotes.Select(q => q.Speaker is null && paraSpeaker is not null ? q with { Speaker = paraSpeaker, Via = via } : q).ToList();
            var spoke = quotes.FirstOrDefault(q => q.Speaker is not null)?.Speaker;
            if (spoke is not null) { recent.Remove(spoke); recent.Insert(0, spoke); if (recent.Count > 4) recent.RemoveAt(4); }
            else recent.Clear();   // someone unknown spoke: the turn-taking is lost
            all.AddRange(quotes);
        }
        return all;
    }
}
