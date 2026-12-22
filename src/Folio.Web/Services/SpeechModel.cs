namespace Folio.Web.Services;

/// <summary>One paragraph of speech, and everything the text around it says about who is talking.</summary>
public sealed class Utterance
{
    public int Paragraph;
    /// <summary>"said Tom": the name in a speech tag.</summary>
    public string? Tag;
    /// <summary>"I said": the narrator of a first-person book.</summary>
    public bool First;
    /// <summary>"the guard shouted": someone, but nobody with a name.</summary>
    public bool Unnamed;
    /// <summary>"she said", or "He paced. “…”": he or she, without a name.</summary>
    public string? Pronoun;
    /// <summary>Who the line is said to: “Careful, Varona.” ("" for the narrator: "he asked me").</summary>
    public string? To;
    /// <summary>Someone acting just before the speech, just after it, or in the short paragraph before.</summary>
    public string? Beat, AfterBeat, Actor;
    /// <summary>With "she said": the last person named before it in the same paragraph, or in the ones before.</summary>
    public string? Near, NearBefore;
    /// <summary>The last person named before the speech in its own paragraph, the first named after it, and the last named
    /// in a paragraph before that ends by leading into speech ("…when thus accosted by Miss Bingley,").</summary>
    public string? Lead, Tail, Intro;
    /// <summary>With he or she: the one named person in the scene it could be, when there is just one.</summary>
    public string? OnlyFit;
    /// <summary>He or she, and nobody named in the scene can be that.</summary>
    public bool NoFit;
    /// <summary>People named in this paragraph's narration, in the narration since the last speech, and inside the speech itself.</summary>
    public HashSet<string> Mentions = new(StringComparer.Ordinal), Between = new(StringComparer.Ordinal), Said = new(StringComparer.Ordinal);
    /// <summary>The speech of the paragraph before ran on with no closing quote mark: same person still talking.</summary>
    public bool Continues;
    /// <summary>0 when the speech before is in the paragraph right before; 1 when narration sits between.</summary>
    public int Gap;
    /// <summary>What a local model made of the line, when it was asked: the chance it gave each of the people offered.</summary>
    public IReadOnlyDictionary<string, double>? Picks;
    /// <summary>Who a reader said this is, when one did: a fact, and a clue for the lines around it. One of the conversation's People.</summary>
    public string? Fixed;

    /// <summary>The answer: who, how likely (0 to 1), and the clue that carried it.</summary>
    public string? Speaker;
    public double Sure;
    /// <summary>How likely each person of the conversation is (in the order of its People).</summary>
    public double[] Chances = [];
    public string Via = "";
}

/// <summary>
/// Places the lines of a conversation by weighing every clue together: speech tags, he and she, who is being
/// spoken to, who acts nearby, and the way speakers take turns. Each paragraph of speech gets the most likely
/// person and how likely that is, so the reader can leave the doubtful ones to the narrator. The weights were
/// fitted to novels with every speaker marked by hand (tests/Folio.Tests/Speakers).
/// </summary>
public static class SpeechModel
{
    /// <summary>Stands for anyone the text doesn't name: a guard, a voice, a stranger.</summary>
    public const string Other = "?";

    public enum F
    {
        Tag, Other, Narrator, Unnamed, First, GenderClash, GenderMatch, PronounNarrator, To, Beat, AfterBeat, Actor, Near, NearBefore,
        Mention, Between, Said, Carried, Share, Lead, Tail, Intro, Recent, OnlyFit, Cast, OtherNoFit,
        ContinuesSame, SameAdjacent, SameAfterNarration, Reply, BackTo, TurnAdjacent, TurnAfterNarration, OtherSame, OtherTurn, OtherBetween,
        SameBeat, Ai, AiOther,
        Count,
    }

    public static double[] Weights { get; set; } = Default();

    private static double[] Default()
    {
        var w = new double[(int)F.Count];
        w[(int)F.Tag] = 5.17; w[(int)F.Other] = 0.96; w[(int)F.Narrator] = 0.54; w[(int)F.Unnamed] = 0.85; w[(int)F.First] = 5.90;
        w[(int)F.GenderClash] = -1.84; w[(int)F.GenderMatch] = 1.33; w[(int)F.PronounNarrator] = -3.49; w[(int)F.To] = -2.60; w[(int)F.Beat] = 2.29;
        w[(int)F.AfterBeat] = 2.23; w[(int)F.Actor] = 0.31; w[(int)F.Near] = 0.56; w[(int)F.NearBefore] = 1.00; w[(int)F.Mention] = 0.59;
        w[(int)F.Between] = 0.99; w[(int)F.Said] = -1.97; w[(int)F.Carried] = -0.91; w[(int)F.Share] = -0.02; w[(int)F.Lead] = 0.36;
        w[(int)F.Tail] = -0.36; w[(int)F.Intro] = 0.95; w[(int)F.Recent] = 0.13; w[(int)F.OnlyFit] = 0.23; w[(int)F.Cast] = 1.26;
        w[(int)F.OtherNoFit] = 0.72; w[(int)F.ContinuesSame] = 3.86; w[(int)F.SameAdjacent] = 0.31; w[(int)F.SameAfterNarration] = 2.05;
        w[(int)F.Reply] = 1.28; w[(int)F.BackTo] = 0.38; w[(int)F.TurnAdjacent] = 2.69; w[(int)F.TurnAfterNarration] = 1.69;
        w[(int)F.OtherSame] = 1.47; w[(int)F.OtherTurn] = 2.20; w[(int)F.OtherBetween] = 0.75;
        w[(int)F.SameBeat] = -1.16; 
        // A local model's pick, fitted to Qwen3.5 2B's answers on 595 unsure lines (see Speakers/README.md).
        w[(int)F.Ai] = 0.50; w[(int)F.AiOther] = -0.50;
        // Two clues are surer than the marked-up books can show, because they are rare there: a paragraph that carries
        // on a speech has the same speaker, and "the guard said" is nobody on the list.
        w[(int)F.ContinuesSame] = Math.Max(w[(int)F.ContinuesSame], 6);
        w[(int)F.Unnamed] = Math.Max(w[(int)F.Unnamed], 4);
        return w;
    }

    /// <summary>A stretch of talk with no long narration in it, and the people who could be speaking.</summary>
    public sealed class Run
    {
        public List<Utterance> Items { get; } = [];
        /// <summary>Who could be speaking: <see cref="Other"/> first, then the narrator ("") in a first-person book, then names.</summary>
        public List<string> People { get; } = [Other];
        /// <summary>People only here because they were talking just before this stretch.</summary>
        public HashSet<string> Carried { get; } = new(StringComparer.Ordinal);
        public required Func<string, string, bool?> Fits { get; init; }    // (name, "he" or "she") → true, false, or null when unknown
        public required Func<string, double> Share { get; init; }           // how much of the book's tagged speech is theirs, 0 to 1
        /// <summary>People who spoke in the stretches of talk just before: 1 for the last one, less for earlier ones.</summary>
        public Dictionary<string, double> Recent { get; } = new(StringComparer.Ordinal);
        /// <summary>How much of the chapter's speech clues point at each person, from 0 to 1.</summary>
        public Dictionary<string, double> Cast { get; } = new(StringComparer.Ordinal);
    }

    private static double Add(double[] w, double[]? grad, double scale, F f, double value = 1)
    {
        if (grad is not null) grad[(int)f] += scale * value;
        return w[(int)f] * value;
    }

    private const double Ruled = -60;   // for everyone but the person a reader named: as good as impossible

    /// <summary>How well person <paramref name="c"/> fits utterance <paramref name="i"/> by itself.</summary>
    public static double Emit(Run run, int i, int c, double[] w, double[]? grad = null, double scale = 0)
    {
        var u = run.Items[i];
        var who = run.People[c];
        if (u.Fixed is not null && who != u.Fixed) return Ruled;
        double s = 0;
        // A paragraph that carries on someone's speech has that person's voice already: only what it says itself counts,
        // or a long speech would count the same leanings once for every paragraph.
        var fresh = !u.Continues;
        if (who == Other)
        {
            if (fresh) s += Add(w, grad, scale, F.Other);
            // The surer the model is of one of the people it was offered, the less likely it is none of them.
            if (u.Picks is { Count: > 1 } offered) s += Add(w, grad, scale, F.AiOther, Math.Clamp(Math.Log(offered.Values.Max() * offered.Count), 0, 3));
            if (u.Unnamed) s += Add(w, grad, scale, F.Unnamed);
            if (u.NoFit) s += Add(w, grad, scale, F.OtherNoFit);
            return s;
        }
        // The model's pick counts by how far it is from an even split between the people it was offered.
        if (u.Picks is { Count: > 1 } picks && picks.TryGetValue(who, out var picked)) s += Add(w, grad, scale, F.Ai, Math.Clamp(Math.Log(picked * picks.Count), -3, 3));
        if (who.Length == 0)
        {
            if (fresh) s += Add(w, grad, scale, F.Narrator);
            if (u.First) s += Add(w, grad, scale, F.First);
            if (u.Pronoun is not null) s += Add(w, grad, scale, F.PronounNarrator);
        }
        else
        {
            if (u.Tag == who) s += Add(w, grad, scale, F.Tag);
            if (u.Pronoun is not null && run.Fits(who, u.Pronoun) is { } fits) s += Add(w, grad, scale, fits ? F.GenderMatch : F.GenderClash);
            if (u.OnlyFit == who) s += Add(w, grad, scale, F.OnlyFit);
            if (u.Beat == who) s += Add(w, grad, scale, F.Beat);
            if (u.AfterBeat == who) s += Add(w, grad, scale, F.AfterBeat);
            if (u.Actor == who) s += Add(w, grad, scale, F.Actor);
            if (u.Pronoun is not null && u.Near == who) s += Add(w, grad, scale, F.Near);
            if (u.Pronoun is not null && u.NearBefore == who) s += Add(w, grad, scale, F.NearBefore);
            if (u.Mentions.Contains(who)) s += Add(w, grad, scale, F.Mention);
            if (u.Between.Contains(who)) s += Add(w, grad, scale, F.Between);
            if (u.Said.Contains(who)) s += Add(w, grad, scale, F.Said);
            if (u.Lead == who) s += Add(w, grad, scale, F.Lead);
            if (u.Tail == who) s += Add(w, grad, scale, F.Tail);
            if (u.Intro == who) s += Add(w, grad, scale, F.Intro);
            if (fresh)
            {
                if (run.Carried.Contains(who)) s += Add(w, grad, scale, F.Carried);
                if (run.Recent.TryGetValue(who, out var recent)) s += Add(w, grad, scale, F.Recent, recent);
                if (run.Cast.TryGetValue(who, out var cast)) s += Add(w, grad, scale, F.Cast, Math.Sqrt(cast));
                s += Add(w, grad, scale, F.Share, Math.Sqrt(run.Share(who)));
            }
        }
        if (u.To == who) s += Add(w, grad, scale, F.To);
        return s;
    }

    /// <summary>How well <paramref name="c"/> speaking utterance <paramref name="i"/> follows <paramref name="b"/> speaking the one before.</summary>
    public static double Step(Run run, int i, int b, int c, double[] w, double[]? grad = null, double scale = 0)
    {
        var u = run.Items[i];
        double s = 0;
        if (u.Continues) { if (b == c) s += Add(w, grad, scale, F.ContinuesSame); return s; }
        if (b == c) s += Add(w, grad, scale, c == 0 ? F.OtherSame : u.Gap == 0 ? F.SameAdjacent : F.SameAfterNarration);
        // "Martha sighed. “Fine.”": naming who acts is how a book says the same person is speaking again.
        if (b == c && c != 0 && (u.Beat == run.People[c] || u.AfterBeat == run.People[c])) s += Add(w, grad, scale, F.SameBeat);
        if (run.Items[i - 1].To is { } to && to == run.People[c]) s += Add(w, grad, scale, F.Reply);
        if (u.To is { } back && back == run.People[b]) s += Add(w, grad, scale, F.BackTo);
        return s;
    }

    /// <summary>Extra for A, B, A: <paramref name="c"/> at utterance <paramref name="i"/> also spoke two back.</summary>
    public static double Turn(Run run, int i, int a, int b, int c, double[] w, double[]? grad = null, double scale = 0)
    {
        if (run.Items[i].Continues || run.Items[i - 1].Continues) return 0;
        // A stranger between two lines of the same named person, or two named people around a stranger's line.
        if (b == 0 && a != 0 && c != 0) return Add(w, grad, scale, F.OtherBetween);
        if (a != c || b == c) return 0;
        if (c == 0) return Add(w, grad, scale, F.OtherTurn);
        return Add(w, grad, scale, run.Items[i].Gap == 0 && run.Items[i - 1].Gap == 0 ? F.TurnAdjacent : F.TurnAfterNarration);
    }

    private static double LogSum(double a, double b) => double.IsNegativeInfinity(a) ? b : double.IsNegativeInfinity(b) ? a : Math.Max(a, b) + Math.Log(1 + Math.Exp(-Math.Abs(a - b)));

    /// <summary>
    /// For each utterance, how likely each person is to be its speaker (rows sum to 1). With <paramref name="gold"/> and
    /// <paramref name="grad"/>, also adds the gradient of the log-likelihood of the true speakers and returns that likelihood.
    /// </summary>
    public static double[][] Infer(Run run, double[] w, int[]? gold, double[]? grad, out double likelihood)
    {
        int n = run.Items.Count, k = run.People.Count;
        var emit = new double[n][];
        for (var i = 0; i < n; i++) { emit[i] = new double[k]; for (var c = 0; c < k; c++) emit[i][c] = Emit(run, i, c, w); }
        var post = new double[n][];
        for (var i = 0; i < n; i++) post[i] = new double[k];
        likelihood = 0;
        if (n == 1)
        {
            var z = double.NegativeInfinity;
            for (var c = 0; c < k; c++) z = LogSum(z, emit[0][c]);
            for (var c = 0; c < k; c++) post[0][c] = Math.Exp(emit[0][c] - z);
            if (gold is not null && grad is not null)
            {
                likelihood = emit[0][gold[0]] - z;
                Emit(run, 0, gold[0], w, grad, 1);
                for (var c = 0; c < k; c++) Emit(run, 0, c, w, grad, -post[0][c]);
            }
            return post;
        }
        // Pairs (who spoke before, who speaks now), so that A, B, A can count for something.
        var step = new double[n][,];
        for (var i = 1; i < n; i++) { step[i] = new double[k, k]; for (var b = 0; b < k; b++) for (var c = 0; c < k; c++) step[i][b, c] = Step(run, i, b, c, w) + emit[i][c]; }
        var alpha = new double[n][,];
        var beta = new double[n][,];
        alpha[1] = new double[k, k];
        for (var a = 0; a < k; a++) for (var b = 0; b < k; b++) alpha[1][a, b] = emit[0][a] + step[1][a, b];
        for (var i = 2; i < n; i++)
        {
            alpha[i] = new double[k, k];
            for (var b = 0; b < k; b++)
                for (var c = 0; c < k; c++)
                {
                    var sum = double.NegativeInfinity;
                    for (var a = 0; a < k; a++) sum = LogSum(sum, alpha[i - 1][a, b] + Turn(run, i, a, b, c, w));
                    alpha[i][b, c] = sum + step[i][b, c];
                }
        }
        beta[n - 1] = new double[k, k];
        for (var i = n - 1; i >= 2; i--)
        {
            beta[i - 1] = new double[k, k];
            for (var a = 0; a < k; a++)
                for (var b = 0; b < k; b++)
                {
                    var sum = double.NegativeInfinity;
                    for (var c = 0; c < k; c++) sum = LogSum(sum, beta[i][b, c] + Turn(run, i, a, b, c, w) + step[i][b, c]);
                    beta[i - 1][a, b] = sum;
                }
        }
        var total = double.NegativeInfinity;
        for (var b = 0; b < k; b++) for (var c = 0; c < k; c++) total = LogSum(total, alpha[n - 1][b, c]);
        for (var i = 1; i < n; i++)
            for (var b = 0; b < k; b++)
                for (var c = 0; c < k; c++)
                {
                    var p = Math.Exp(alpha[i][b, c] + beta[i][b, c] - total);
                    post[i][c] += p;
                    if (i == 1) post[0][b] += p;
                }
        if (gold is null || grad is null) return post;

        // What the true speakers scored, and the gradient: the clues seen with the truth, less the clues the model expected.
        double score = Emit(run, 0, gold[0], w, grad, 1);
        for (var i = 1; i < n; i++)
        {
            score += Emit(run, i, gold[i], w, grad, 1) + Step(run, i, gold[i - 1], gold[i], w, grad, 1);
            if (i >= 2) score += Turn(run, i, gold[i - 2], gold[i - 1], gold[i], w, grad, 1);
        }
        likelihood = score - total;
        for (var i = 0; i < n; i++) for (var c = 0; c < k; c++) if (post[i][c] > 1e-9) Emit(run, i, c, w, grad, -post[i][c]);
        for (var i = 1; i < n; i++)
            for (var b = 0; b < k; b++)
                for (var c = 0; c < k; c++)
                {
                    var p = Math.Exp(alpha[i][b, c] + beta[i][b, c] - total);
                    if (p > 1e-9) Step(run, i, b, c, w, grad, -p);
                    if (i < 2) continue;
                    for (var a = 0; a < k; a++)
                    {
                        if (!(a == c && b != c) && !(b == 0 && a != 0 && c != 0)) continue;
                        var t = Turn(run, i, a, b, c, w);
                        var p3 = Math.Exp(alpha[i - 1][a, b] + t + step[i][b, c] + beta[i][b, c] - total);
                        if (p3 > 1e-9) Turn(run, i, a, b, c, w, grad, -p3);
                    }
                }
        return post;
    }

    /// <summary>Fills in each utterance's most likely speaker and how sure that is.</summary>
    public static void Place(Run run, double[]? weights = null)
    {
        var post = Infer(run, weights ?? Weights, null, null, out _);
        for (var i = 0; i < run.Items.Count; i++)
        {
            var best = 0;
            for (var c = 1; c < run.People.Count; c++) if (post[i][c] > post[i][best]) best = c;
            var u = run.Items[i];
            u.Chances = post[i];
            u.Sure = post[i][best];
            u.Speaker = best == 0 ? null : run.People[best];
        }
    }
}
