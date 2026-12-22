using System.Text;

namespace Folio.Web.Services;

/// <summary>
/// Puts the lines the clues couldn't settle to a local model: the scene written out like a script, with the speakers
/// that are already sure filled in, and for each open line a short list of who it could be.
/// </summary>
public static class SpeechAsk
{
    public const string System = "You are a careful reader of novels. You work out who speaks each line of dialogue from the text around it: " +
        "who is named, who was just spoken to, who would say such a thing, and how the conversation goes back and forth.";

    private const string Intro = "Part of a novel, one paragraph per line. Paragraphs with speech are numbered. " +
        "Where the speaker is known the name comes first; ??? means it isn't known yet.";

    /// <summary>
    /// Whether a model's picks are worth having. Only models that were scored on the marked-up books are asked: the
    /// weight their answer gets next to the other clues was fitted to them, and a weaker model's answers at that
    /// weight would do harm (Qwen2.5 1.5B is right on fewer than half of these lines; Phi-4 mini is sure and often wrong).
    /// </summary>
    public static bool CanAsk(string modelName) => Measured.Any(m => modelName.Contains(m, StringComparison.OrdinalIgnoreCase));
    private static readonly string[] Measured = ["qwen3.5-2b"];

    public const int MaxNames = 5;         // names offered for a line
    private const int Before = 5, After = 2;   // paragraphs shown around the lines asked about
    private const int Span = 14;           // lines further apart than this many paragraphs are asked about separately
    private const int LongParagraph = 700;

    /// <param name="Items">Which of the run's paragraphs each question is about.</param>
    /// <param name="People">For each question, the run's people its letters stand for.</param>
    public record Asked(string Shared, List<int> Items, List<ChoiceQuestion> Questions, List<List<int>> People);

    /// <summary>The questions for one stretch of talk, in groups that share the text they are about.</summary>
    /// <param name="open">The paragraphs of the run to ask about (see <see cref="Worth"/>), as indexes into its items, in order.</param>
    public static List<Asked> Build(IReadOnlyList<string> paras, SpeechModel.Run run, IReadOnlyList<int> open, string? narratorName = null, double? sureEnough = null)
    {
        var ask = open.Where(i => Askable(run, i)).ToList();
        var groups = new List<Asked>();
        var at = 0;
        while (at < ask.Count)
        {
            var group = new List<int> { ask[at++] };
            while (at < ask.Count && run.Items[ask[at]].Paragraph - run.Items[group[0]].Paragraph <= Span) group.Add(ask[at++]);
            groups.Add(Group(paras, run, group, narratorName, sureEnough ?? SpeechRules.SureEnough));
        }
        return groups;
    }

    /// <summary>One person it could be is no question: whether it's them at all is for the clues to say.</summary>
    public static bool Askable(SpeechModel.Run run, int item) => Offered(run, item).Count >= 2;

    /// <summary>
    /// The open lines worth a question: those where some answer could give a line a voice. Where the clues are split
    /// three ways, or "nobody on the list" is likely, the line stays with the narrator whatever the model says, and
    /// asking would only cost time. Tried with the surest answer the model can give: for all the lines at once, then
    /// for each other line on top of those (answers lean on each other through the turn-taking). On the scored
    /// books this drops a third of the questions and keeps 80 of the 85 lines the answers gave a voice.
    /// </summary>
    public static List<int> Worth(SpeechModel.Run run, IReadOnlyList<int> open, double? sureEnough = null)
    {
        var cutoff = sureEnough ?? SpeechRules.SureEnough;
        var ask = open.Where(i => Askable(run, i)).ToList();
        if (ask.Count == 0) return ask;
        var asking = ask.ToHashSet();
        var before = ask.Select(i => run.Items[i].Picks).ToList();
        var w = SpeechModel.Weights;
        Dictionary<string, double> Certain(int i, int person) => Offered(run, i).ToDictionary(p => run.People[p], p => p == person ? 1.0 : 1e-9);
        // The open lines that would get a voice with the answers now pencilled in.
        List<int> Voiced()
        {
            var post = SpeechModel.Infer(run, w, null, null, out _);
            return [.. open.Where(i =>
            {
                var best = Array.IndexOf(post[i], post[i].Max());
                return best != 0 && !run.Items[i].Unnamed && post[i][best] >= (asking.Contains(i) ? SpeechRules.AiSureEnoughAt(cutoff) : cutoff);
            })];
        }
        var worth = new HashSet<int>();
        try
        {
            int Top(int i) => Offered(run, i).MaxBy(p => run.Items[i].Chances[p]);
            foreach (var i in ask) run.Items[i].Picks = Certain(i, Top(i));
            worth.UnionWith(Voiced().Where(ask.Contains));
            // Then each remaining line on top of the answers already worth having, until nothing more is added.
            for (var added = true; added;)
            {
                added = false;
                foreach (var i in ask) run.Items[i].Picks = worth.Contains(i) ? Certain(i, Top(i)) : null;
                var already = Voiced().Count;
                foreach (var i in ask.Where(i => !worth.Contains(i)))
                {
                    foreach (var person in Offered(run, i))
                    {
                        run.Items[i].Picks = Certain(i, person);
                        if (Voiced().Count > already) { worth.Add(i); added = true; break; }
                    }
                    run.Items[i].Picks = null;
                }
            }
        }
        finally { for (var k = 0; k < ask.Count; k++) run.Items[ask[k]].Picks = before[k]; }
        return [.. ask.Where(worth.Contains)];
    }

    /// <summary>Who a line could be: the few people the clues give a real chance, in the order the scene's people are kept, so the list's order says nothing.</summary>
    private static List<int> Offered(SpeechModel.Run run, int item)
    {
        var chances = run.Items[item].Chances;
        return [.. Enumerable.Range(1, run.People.Count - 1).Where(c => chances[c] >= 0.02).OrderByDescending(c => chances[c]).Take(MaxNames).Order()];
    }

    private static string NameOf(string person, string? narratorName) =>
        person.Length > 0 ? person : narratorName is { Length: > 0 } ? $"{narratorName} (the narrator, “I”)" : "the narrator (“I”)";

    private static Asked Group(IReadOnlyList<string> paras, SpeechModel.Run run, List<int> group, string? narratorName, double cutoff)
    {
        int first = Math.Max(0, run.Items[group[0]].Paragraph - Before), last = Math.Min(paras.Count - 1, run.Items[group[^1]].Paragraph + After);
        var byParagraph = run.Items.Select((u, i) => (u, i)).ToDictionary(x => x.u.Paragraph, x => x.i);
        var text = new StringBuilder(Intro).Append("\n\n");
        for (var p = first; p <= last; p++)
        {
            var para = paras[p].ReplaceLineEndings(" ");
            if (para.Length > LongParagraph) para = para[..400] + " […] " + para[^250..];
            if (byParagraph.TryGetValue(p, out var i))
            {
                var u = run.Items[i];
                var known = !group.Contains(i) && u.Speaker is not null && u.Sure >= cutoff && !u.Unnamed;
                text.Append($"[{i + 1}] {(known ? NameOf(u.Speaker!, narratorName) : "???")}: ");
            }
            text.Append(para).Append('\n');
        }
        var questions = new List<ChoiceQuestion>();
        var people = new List<List<int>>();
        foreach (var i in group)
        {
            var offered = Offered(run, i);
            var para = paras[run.Items[i].Paragraph];
            var quote = Dialogue.Quotes(para) is [var (s, e), ..] ? para[s..e].ReplaceLineEndings(" ") : "";
            if (quote.Length > 90) quote = quote[..90] + "…";
            // The names go with the question: a small model loses track of a list it read further up.
            var q = new StringBuilder($"Who is speaking in paragraph [{i + 1}]: {quote}\n");
            for (var o = 0; o < offered.Count; o++) q.Append($"{(char)('A' + o)}) {NameOf(run.People[offered[o]], narratorName)}\n");
            q.Append("Answer with the letter only.");
            questions.Add(new ChoiceQuestion(q.ToString(), offered.Count));
            people.Add(offered);
        }
        return new Asked(text.ToString().TrimEnd(), group, questions, people);
    }
}
