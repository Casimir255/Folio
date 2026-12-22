using System.Diagnostics;
using System.Text;
using Folio.Web.Services;
using Xunit.Abstractions;

namespace Folio.Tests;

/// <summary>
/// Fits the weights of <see cref="SpeechModel"/> to the marked-up novels, and shows what each confidence cutoff would
/// give. Only runs when asked: FOLIO_SCORE_BOOKS is the folder of books, FOLIO_FIT_OUT where to write the result.
/// </summary>
public class SpeakerFitTests(ITestOutputHelper output)
{
    internal sealed record Sample(SpeechModel.Run Run, int[] Truth, int Chapter = 0);

    /// <summary>Every stretch of talk in a book with the true speaker of each paragraph, as an index into the run's people (0: none of them).</summary>
    private static readonly List<string> Missing = [];

    internal static List<Sample> Samples(MarkedBook book, IReadOnlyList<Dictionary<int, Dictionary<string, double>>?>? picks = null)
    {
        var runs = new List<List<SpeechModel.Run>>();
        SpeechRules.ResolveBook(book.Chapters, null, null, runs, picks);
        var starts = book.Quotes.Select(q => q.Start).ToArray();
        var samples = new List<Sample>();
        for (var c = 0; c < runs.Count; c++)
            foreach (var run in runs[c])
            {
                var truth = new int[run.Items.Count];
                for (var i = 0; i < truth.Length; i++)
                {
                    var u = run.Items[i];
                    var map = book.Offsets[c][u.Paragraph];
                    var at = Array.BinarySearch(starts, map[0]);
                    if (at < 0) at = ~at;
                    if (at >= starts.Length || starts[at] > map[^1]) continue;   // not marked as speech: nobody's
                    var marked = book.Quotes[at].Speaker;
                    var fits = Enumerable.Range(1, run.People.Count - 1).Where(p => book.Same(run.People[p], marked)).ToList();
                    // Where two of our names are the same marked person, the one this paragraph's own clues point at.
                    string?[] clues = [u.Tag, u.Beat, u.AfterBeat, u.Near, u.NearBefore, u.Actor, u.Lead];
                    truth[i] = fits.Count == 0 ? 0 : clues.Where(n => n is not null).Select(n => fits.FirstOrDefault(p => run.People[p] == n)).FirstOrDefault(p => p > 0) is > 0 and var pointed ? pointed : fits[0];
                    if (fits.Count == 0) lock (Missing) Missing.Add($"{book.Name} @{map[0]} [{(u.Tag is not null ? "tagged" : u.Unnamed ? "unnamed" : u.First ? "first" : u.Pronoun is not null ? "pronoun" : "bare")}] {string.Join(",", run.People)} ≠ {marked}: {book.Chapters[c][u.Paragraph][..Math.Min(90, book.Chapters[c][u.Paragraph].Length)]}");
                }
                samples.Add(new Sample(run, truth, c));
            }
        return samples;
    }

    private static double[] Fit(List<Sample> samples, double[] start, int rounds, Action<string>? log = null)
    {
        var w = (double[])start.Clone();
        double[] m = new double[w.Length], v = new double[w.Length];
        var lines = samples.Sum(s => s.Truth.Length);
        for (var round = 1; round <= rounds; round++)
        {
            var grad = new double[w.Length];
            double likelihood = 0;
            var gate = new object();
            Parallel.ForEach(samples, () => (Grad: new double[w.Length], L: 0.0), (s, _, local) =>
            {
                SpeechModel.Infer(s.Run, w, s.Truth, local.Grad, out var l);
                return (local.Grad, local.L + l);
            }, local => { lock (gate) { likelihood += local.L; for (var k = 0; k < grad.Length; k++) grad[k] += local.Grad[k]; } });
            for (var k = 0; k < w.Length; k++)
            {
                var g = grad[k] / lines - 0.00002 * w[k];   // a light pull towards zero keeps rare clues from running away
                m[k] = 0.9 * m[k] + 0.1 * g;
                v[k] = 0.999 * v[k] + 0.001 * g * g;
                w[k] += 0.05 * (m[k] / (1 - Math.Pow(0.9, round))) / (Math.Sqrt(v[k] / (1 - Math.Pow(0.999, round))) + 1e-8);
            }
            if (round % 50 == 0 || round == rounds) log?.Invoke($"round {round}: likelihood per line {likelihood / lines:0.0000}");
        }
        return w;
    }

    /// <summary>What share of lines get a voice, and how many of those are right, at each confidence cutoff.</summary>
    private static string Curve(List<MarkedBook> books)
    {
        var all = new List<(double Chance, bool Right, bool Voiced)>();
        var lines = 0;
        foreach (var book in books)
        {
            var placed = new List<List<RuleQuote>>();
            SpeechRules.ResolveBook(book.Chapters, null, placed);
            var guesses = new List<Guess>();
            for (var c = 0; c < placed.Count; c++)
                foreach (var q in placed[c])
                    guesses.Add(new Guess(book.Offsets[c][q.Paragraph][q.Start], book.Offsets[c][q.Paragraph][q.End - 1] + 1, q.Speaker, "", q.Chance));
            guesses.Sort((a, b) => a.Start.CompareTo(b.Start));
            var from = 0;
            foreach (var quote in book.Quotes)
            {
                lines++;
                while (from < guesses.Count && guesses[from].End <= quote.Start) from++;
                if (from >= guesses.Count || guesses[from].Start >= quote.End || guesses[from].Speaker is not { } who) continue;
                var right = book.Same(who, quote.Speaker);
                all.Add((guesses[from].Chance, right, who.Length > 0 || right));
            }
        }
        var text = new StringBuilder("| Cutoff | Given a voice | Right voice |\n|--:|--:|--:|\n");
        foreach (var cut in new[] { 0.5, 0.6, 0.7, 0.8, 0.85, 0.9, 0.93, 0.95, 0.97, 0.98, 0.99 })
        {
            var kept = all.Where(a => a.Chance >= cut && a.Voiced).ToList();
            text.AppendLine($"| {cut:0.00} | {kept.Count * 100.0 / lines:0.0}% | {kept.Count(a => a.Right) * 100.0 / Math.Max(1, kept.Count):0.0}% |");
        }
        return text.ToString();
    }

    [Fact]
    public void The_model_is_fitted_when_asked()
    {
        if (Environment.GetEnvironmentVariable("FOLIO_FIT_OUT") is not { Length: > 0 } file) return;
        var books = MarkedBook.LoadAll(Environment.GetEnvironmentVariable("FOLIO_SCORE_BOOKS")!);
        var report = new StringBuilder();
        void Log(string line) { report.AppendLine(line); output.WriteLine(line); File.WriteAllText(file, report.ToString()); }
        var start = SpeechModel.Weights;
        var rounds = int.Parse(Environment.GetEnvironmentVariable("FOLIO_FIT_ROUNDS") ?? "300");
        var clock = Stopwatch.StartNew();
        // The present-day scenes are few next to the classics, so each counts ten times.
        var samples = books.Select(b => b.Modern ? [.. Enumerable.Repeat(Samples(b), 10).SelectMany(x => x)] : Samples(b)).ToList();
        Log($"{samples.Sum(s => s.Count)} stretches of talk, {samples.Sum(s => s.Sum(x => x.Truth.Length))} paragraphs of speech, {clock.Elapsed.TotalSeconds:0.0}s to read");
        Log($"speaker among the people considered: {samples.Sum(s => s.Sum(x => x.Truth.Count(t => t > 0))) * 100.0 / samples.Sum(s => s.Sum(x => x.Truth.Length)):0.0}%");
        File.WriteAllLines(Path.ChangeExtension(file, ".missing.txt"), Missing);
        if (rounds == 0)
        {
            // How speakers really follow one another, to see what the turn-taking clues are worth.
            var counts = new SortedDictionary<string, int>();
            foreach (var s in samples.SelectMany(x => x))
                for (var i = 1; i < s.Truth.Length; i++)
                {
                    var u = s.Run.Items[i];
                    int b0 = s.Truth[i - 1], c0 = s.Truth[i];
                    var kind = u.Continues ? "continues" : u.Gap == 0 ? "adjacent" : "narration between";
                    var what = b0 == 0 || c0 == 0 ? "other involved" : b0 == c0 ? "same" : "different";
                    counts[$"{kind}: {what}"] = counts.GetValueOrDefault($"{kind}: {what}") + 1;
                    if (i >= 2 && !u.Continues && b0 != 0 && c0 != 0 && b0 != c0 && s.Truth[i - 2] != 0)
                        counts[$"after a change: {(s.Truth[i - 2] == c0 ? "A B A" : "A B C")}"] = counts.GetValueOrDefault($"after a change: {(s.Truth[i - 2] == c0 ? "A B A" : "A B C")}") + 1;
                }
            foreach (var (k, n) in counts) Log($"{k}: {n}");
            // How often each clue points at the true speaker, book by book (lines without a name tag only).
            Log("book: beat | after-beat | actor | lead | near | near-before | intro   (right/seen)");
            for (var bi = 0; bi <= books.Count; bi++)
            {
                var set = bi < books.Count ? samples[bi] : [.. samples.SelectMany(x => x)];
                string Rate(Func<Utterance, string?> clue)
                {
                    int seen = 0, right = 0;
                    foreach (var s in set)
                        for (var i = 0; i < s.Truth.Length; i++)
                        {
                            var u = s.Run.Items[i];
                            if (u.Tag is not null || u.First || clue(u) is not { } name) continue;
                            seen++;
                            if (s.Truth[i] > 0 && s.Run.People[s.Truth[i]] == name) right++;
                        }
                    return seen == 0 ? "-" : $"{right * 100 / seen}% of {seen}";
                }
                Log($"{(bi < books.Count ? books[bi].Name : "ALL")}: {Rate(u => u.Beat)} | {Rate(u => u.AfterBeat)} | {Rate(u => u.Actor)} | {Rate(u => u.Lead)} | {Rate(u => u.Near)} | {Rate(u => u.NearBefore)} | {Rate(u => u.Intro)}");
            }
            Log($"people per stretch: {samples.SelectMany(x => x).Average(s => s.Run.People.Count):0.0}; lines per stretch: {samples.SelectMany(x => x).Average(s => s.Truth.Length):0.0}");
            return;
        }
        Log("## Before fitting\n" + Curve(books));
        // Fitted on half the books and scored on the other half, both ways: what to expect on a book it has never seen.
        for (var half = 0; half < 2 && Environment.GetEnvironmentVariable("FOLIO_FIT_HALVES") == "1"; half++)
        {
            SpeechModel.Weights = Fit([.. samples.Where((_, i) => i % 2 == half).SelectMany(s => s)], start, rounds);
            Log($"## Fitted on half {half}, scored on the other\n" + Curve([.. books.Where((_, i) => i % 2 != half)]));
        }
        var w = Fit([.. samples.SelectMany(s => s)], start, rounds, Log);
        SpeechModel.Weights = w;
        Log("## Fitted on all: classics\n" + Curve([.. books.Where(b => !b.Modern)]));
        Log("## Fitted on all: present-day style\n" + Curve([.. books.Where(b => b.Modern)]));
        Log(string.Join("\n", Enumerable.Range(0, w.Length).Select(k => $"w[(int)F.{(SpeechModel.F)k}] = {w[k]:0.00};")));
        Log($"{clock.Elapsed.TotalSeconds:0}s");
        SpeechModel.Weights = start;
    }
}
