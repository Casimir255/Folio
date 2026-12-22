using System.Diagnostics;
using System.Text;
using Folio.Web.Services;
using LLama;
using LLama.Common;
using Xunit.Abstractions;

namespace Folio.Tests;

/// <summary>
/// Compares local models on the lines the clues leave unsure: how often each picks the right speaker, how sure it is
/// when it does, and how long it takes. Only runs when asked: FOLIO_SCORE_BOOKS is the folder of marked-up books,
/// FOLIO_AI_MODELS the model files (separated by ';'), FOLIO_AI_OUT where to write, FOLIO_AI_LINES how many lines.
/// </summary>
public class SpeakerAiTests(ITestOutputHelper output)
{
    private sealed record Open(MarkedBook Book, SpeakerFitTests.Sample Sample, List<int> Items);

    [Fact]
    public void Local_models_are_compared_when_asked()
    {
        if (Environment.GetEnvironmentVariable("FOLIO_AI_MODELS") is not { Length: > 0 } models) return;
        var file = Environment.GetEnvironmentVariable("FOLIO_AI_OUT") ?? Path.Combine(Path.GetTempPath(), "speaker-ai.md");
        var want = int.Parse(Environment.GetEnvironmentVariable("FOLIO_AI_LINES") ?? "400");
        var books = MarkedBook.LoadAll(Environment.GetEnvironmentVariable("FOLIO_SCORE_BOOKS"));
        var system = Environment.GetEnvironmentVariable("FOLIO_AI_SYSTEM") is { Length: > 0 } other ? File.ReadAllText(other) : SpeechAsk.System;
        var report = new StringBuilder();
        void Log(string line) { report.AppendLine(line); output.WriteLine(line); File.WriteAllText(file, report.ToString()); }

        // The same unsure lines for every model: all of the present-day scenes', and an even spread over the classics.
        var all = new List<Open>();
        foreach (var book in books)
            foreach (var s in SpeakerFitTests.Samples(book))
            {
                var open = Enumerable.Range(0, s.Truth.Length).Where(i => s.Run.Items[i] is { Unnamed: false } u && (u.Speaker is null || u.Sure < SpeechRules.SureEnough)).ToList();
                if (open.Count > 0) all.Add(new Open(book, s, open));
            }
        var classics = all.Where(o => !o.Book.Modern).ToList();
        var step = Math.Max(1, classics.Sum(o => o.Items.Count) / Math.Max(1, want));
        var picked = all.Where(o => o.Book.Modern).Concat(classics.Where((_, i) => i % step == 0)).ToList();
        Log($"{picked.Where(o => o.Book.Modern).Sum(o => o.Items.Count)} unsure present-day lines, {picked.Where(o => !o.Book.Modern).Sum(o => o.Items.Count)} unsure lines from the classics (of {classics.Sum(o => o.Items.Count)})");

        foreach (var path in models.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var before = Process.GetCurrentProcess().WorkingSet64;
            LLamaWeights weights;
            LlamaEngine chooser;
            double[][] Choose(string shared, IReadOnlyList<ChoiceQuestion> questions) =>
                [.. chooser.AskAsync(system, shared, [.. questions.Select(q => new AiAsk(q.Text, Options: q.Options))], default).GetAwaiter().GetResult().Select(a => a.Chances)];
            try
            {
                weights = LLamaWeights.LoadFromFile(new ModelParams(path) { GpuLayerCount = 0 });
                chooser = new LlamaEngine(weights, path, 4096, 0, Math.Max(1, Environment.ProcessorCount), int.Parse(Environment.GetEnvironmentVariable("FOLIO_AI_PARALLEL") ?? "4"));
                Choose("A test.", [new ChoiceQuestion("Is this a test?\nA) yes\nB) no\nAnswer with the letter only.", 2)]);
            }
            catch (Exception e) { Log($"## {Path.GetFileName(path)}\ncould not be used: {e.GetType().Name}: {e.Message}\n"); continue; }
            using var _ = weights;
            using var __ = chooser;
            var clock = Stopwatch.StartNew();
            var rows = new List<(bool Modern, bool Right, double Chance, bool RulesRight, double RulesChance, bool BothRight, double BothChance)>();
            var skipped = 0;
            var picks = new List<string>();
            var show = int.Parse(Environment.GetEnvironmentVariable("FOLIO_AI_SHOW") ?? "0");
            foreach (var o in picked)
            {
                var paras = o.Book.Chapters[o.Sample.Chapter];
                foreach (var asked in SpeechAsk.Build(paras, o.Sample.Run, o.Items, o.Book.Narrator))
                {
                    double[][] answers;
                    try { answers = Choose(asked.Shared, asked.Questions); }
                    catch (PromptTooLongException) { skipped += asked.Items.Count; continue; }
                    if (show-- > 0)
                        Log($"----\n{asked.Shared}\n" + string.Join("\n", asked.Questions.Select((x, q) => $"{x.Text}\n  -> {string.Join(" ", answers[q].Select(c => c.ToString("0.00")))}  truth: {(o.Sample.Truth[asked.Items[q]] is > 0 and var t ? o.Sample.Run.People[t] : "?")}")));
                    for (var q = 0; q < asked.Items.Count; q++)
                    {
                        var u = o.Sample.Run.Items[asked.Items[q]];
                        var truth = o.Sample.Truth[asked.Items[q]];
                        var offered = asked.People[q];
                        picks.Add($"{o.Book.Name}\t{o.Sample.Chapter}\t{u.Paragraph}\t{string.Join(";", offered.Select((c, k) => $"{o.Sample.Run.People[c]}={answers[q][k]:0.0000}"))}");
                        var right = offered.IndexOf(truth);   // -1: the true speaker isn't among the names offered
                        var best = Array.IndexOf(answers[q], answers[q].Max());
                        // The clues' own chances for the same names (what is left over is "none of them"), and the two together.
                        var rules = offered.Select(c => u.Chances[c]).ToArray();
                        var both = rules.Zip(answers[q], (a, b) => a * b).ToArray();
                        var scale = rules.Sum() / both.Sum();
                        for (var k = 0; k < both.Length; k++) both[k] *= scale;
                        int rulesBest = Array.IndexOf(rules, rules.Max()), bothBest = Array.IndexOf(both, both.Max());
                        rows.Add((o.Book.Modern, best == right, answers[q][best], rulesBest == right, rules[rulesBest], bothBest == right, both[bothBest]));
                    }
                }
            }
            var seconds = clock.Elapsed.TotalSeconds;
            File.WriteAllLines(Path.ChangeExtension(file, $".{Path.GetFileNameWithoutExtension(path)}.picks.tsv"), picks);
            Log($"## {Path.GetFileName(path)}");
            Log($"{new FileInfo(path).Length / 1e9:0.00} GB file, about {(Process.GetCurrentProcess().WorkingSet64 - before) / 1e9:0.0} GB of memory, {seconds / Math.Max(1, rows.Count):0.00} s per line " +
                $"({rows.Count} lines in {seconds:0} s; {chooser.Stats.Read} tokens read, {chooser.Stats.Reused} not read again; {skipped} skipped as too long)");
            foreach (var modern in new[] { true, false })
            {
                var set = rows.Where(r => r.Modern == modern).ToList();
                if (set.Count == 0) continue;
                Log($"\n{(modern ? "Present-day scenes" : "Classics")}, {set.Count} unsure lines:\n");
                Log("| Sure at least | Model alone: voiced | right | Clues alone: voiced | right | Together: voiced | right |\n|--:|--:|--:|--:|--:|--:|--:|");
                foreach (var cut in new[] { 0.0, 0.5, 0.7, 0.8, 0.85, 0.9, 0.95 })
                {
                    string Cell(Func<(bool Modern, bool Right, double Chance, bool RulesRight, double RulesChance, bool BothRight, double BothChance), (bool Right, double Chance)> pick)
                    {
                        var kept = set.Select(pick).Where(x => x.Chance > 0 && x.Chance >= cut).ToList();
                        return $"{kept.Count * 100.0 / set.Count:0}% | {(kept.Count == 0 ? "-" : $"{kept.Count(x => x.Right) * 100.0 / kept.Count:0}%")}";
                    }
                    Log($"| {cut:0.00} | {Cell(r => (r.Right, r.Chance))} | {Cell(r => (r.RulesRight, r.RulesChance))} | {Cell(r => (r.BothRight, r.BothChance))} |");
                }
            }
            Log("");
        }
    }

    /// <summary>The model's answers saved by the comparison (FOLIO_AI_PICKS), read back as each book's chapter → paragraph → chances.</summary>
    internal static Dictionary<string, Dictionary<int, Dictionary<string, double>>?[]> LoadPicks(string file, List<MarkedBook> books)
    {
        var all = books.ToDictionary(b => b.Name, b => new Dictionary<int, Dictionary<string, double>>?[b.Chapters.Count]);
        foreach (var f in File.ReadAllLines(file).Select(l => l.Split('\t')).Where(f => f.Length == 4 && all.ContainsKey(f[0])))
        {
            var chapter = all[f[0]][int.Parse(f[1])] ??= [];
            chapter[int.Parse(f[2])] = f[3].Split(';').Select(x => (Name: x[..x.LastIndexOf('=')], Chance: double.Parse(x[(x.LastIndexOf('=') + 1)..], System.Globalization.CultureInfo.InvariantCulture)))
                .ToDictionary(x => x.Name, x => x.Chance);
        }
        return all;
    }

    /// <summary>
    /// Finds how much the model's pick should count next to the other clues (FOLIO_AI_PICKS: its saved answers), on half
    /// the asked lines, and shows what that gives on the other half.
    /// </summary>
    [Fact]
    public void The_weight_of_the_models_pick_is_fitted_when_asked()
    {
        if (Environment.GetEnvironmentVariable("FOLIO_AI_PICKS") is not { Length: > 0 } saved) return;
        var file = Environment.GetEnvironmentVariable("FOLIO_AI_OUT") ?? Path.Combine(Path.GetTempPath(), "speaker-ai-fit.md");
        var books = MarkedBook.LoadAll(Environment.GetEnvironmentVariable("FOLIO_SCORE_BOOKS"));
        var picks = LoadPicks(saved, books);
        var report = new StringBuilder();
        void Log(string line) { report.AppendLine(line); output.WriteLine(line); File.WriteAllText(file, report.ToString()); }
        // Only stretches of talk with an asked line in them say anything about the weight.
        var samples = books.Where(b => picks[b.Name].Any(c => c is not null))
            .SelectMany(b => SpeakerFitTests.Samples(b, picks[b.Name]).Where(s => s.Run.Items.Any(u => u.Picks is not null)).Select(s => (Book: b, Sample: s))).ToList();
        var start = SpeechModel.Weights;
        double[] With((double Ai, double Other) weight)
        {
            var w = (double[])start.Clone();
            w[(int)SpeechModel.F.Ai] = weight.Ai;
            w[(int)SpeechModel.F.AiOther] = weight.Other;
            return w;
        }
        double Likelihood(List<SpeakerFitTests.Sample> set, (double Ai, double Other) weight)
        {
            var w = With(weight);
            double total = 0;
            foreach (var s in set) { SpeechModel.Infer(s.Run, w, s.Truth, new double[w.Length], out var l); total += l; }
            return total;
        }
        (double Ai, double Other) Best(IEnumerable<SpeakerFitTests.Sample> samples)
        {
            var set = samples.ToList();
            return Enumerable.Range(0, 13).SelectMany(a => Enumerable.Range(0, 9).Select(o => (Ai: a * 0.25, Other: -o * 0.5))).AsParallel().MaxBy(x => Likelihood(set, x));
        }
        string Curve(List<(MarkedBook Book, SpeakerFitTests.Sample Sample)> set, (double Ai, double Other) weight)
        {
            var w = With(weight);
            var rows = new List<(bool Asked, bool Right, double Chance)>();
            foreach (var (_, s) in set)
            {
                var post = SpeechModel.Infer(s.Run, w, null, null, out _);
                for (var i = 0; i < s.Truth.Length; i++)
                {
                    var u = s.Run.Items[i];
                    var best = Array.IndexOf(post[i], post[i].Max());
                    if (best == 0 || u.Unnamed) continue;
                    rows.Add((u.Picks is not null, best == s.Truth[i], u.Tag is not null && post[i][best] >= 0.2 ? 1 : post[i][best]));
                }
            }
            var asked = set.Sum(x => x.Sample.Run.Items.Count(u => u.Picks is not null));
            var text = new StringBuilder();
            foreach (var cut in new[] { 0.7, 0.8, 0.85, 0.9, 0.95 })
            {
                var kept = rows.Where(r => r.Asked && r.Chance >= cut).ToList();
                var others = rows.Where(r => !r.Asked && r.Chance >= cut).ToList();
                text.AppendLine($"| {cut:0.00} | {kept.Count * 100.0 / asked:0.0}% | {(kept.Count == 0 ? "-" : $"{kept.Count(r => r.Right) * 100.0 / kept.Count:0.0}%")} | {others.Count} | {(others.Count == 0 ? "-" : $"{others.Count(r => r.Right) * 100.0 / others.Count:0.0}%")} |");
            }
            return text.ToString();
        }
        const string head = "| Sure at least | Asked lines given a voice | right | Other lines in the same scenes given a voice | right |\n|--:|--:|--:|--:|--:|\n";
        Log($"{samples.Count} stretches of talk with {samples.Sum(x => x.Sample.Run.Items.Count(u => u.Picks is not null))} asked lines");
        foreach (var modern in new[] { false, true })
        {
            var set = samples.Where(x => x.Book.Modern == modern).ToList();
            if (set.Count == 0) continue;
            Log($"\n## {(modern ? "Present-day scenes" : "Classics")}\n\nWithout the model's pick:\n\n{head}{Curve(set, (0, 0))}");
            for (var half = 0; half < 2; half++)
            {
                var weight = Best(set.Where((_, i) => i % 2 == half).Select(x => x.Sample));
                Log($"Weights {weight.Ai:0.00} and {weight.Other:0.00} (found on one half), scored on the other half:\n\n{head}{Curve([.. set.Where((_, i) => i % 2 != half)], weight)}");
            }
        }
        var all = Best(samples.Where(x => !x.Book.Modern).Select(x => x.Sample));
        Log($"\nBest weights on all the classics' asked lines: {all}; with the present-day lines too: {Best(samples.Select(x => x.Sample))}");
        // Asking only where an answer could matter: how many questions that saves, and what it costs in lines voiced.
        Log("\n## Asking only where an answer could give a line a voice\n\n| | Questions | Asked lines given a voice | right |\n|---|--:|--:|--:|");
        foreach (var modern in new[] { false, true })
        {
            int questions = 0, kept = 0, voiced = 0, right = 0, voicedKept = 0, rightKept = 0;
            foreach (var (_, s) in samples.Where(x => x.Book.Modern == modern))
            {
                var asked = Enumerable.Range(0, s.Run.Items.Count).Where(i => s.Run.Items[i].Picks is not null).ToList();
                var answers = asked.Select(i => s.Run.Items[i].Picks).ToList();
                (int Voiced, int Right) Count()
                {
                    var post = SpeechModel.Infer(s.Run, SpeechModel.Weights, null, null, out _);
                    var got = asked.Select(i => (i, Best: Array.IndexOf(post[i], post[i].Max()))).Where(x => x.Best != 0 && !s.Run.Items[x.i].Unnamed
                        && post[x.i][x.Best] >= (s.Run.Items[x.i].Picks is not null ? SpeechRules.AiSureEnough : SpeechRules.SureEnough)).ToList();
                    return (got.Count, got.Count(x => x.Best == s.Truth[x.i]));
                }
                var (v, r) = Count();
                foreach (var i in asked) s.Run.Items[i].Picks = null;
                // What the clues alone make of the scene: the chances the questions are chosen from.
                SpeechModel.Place(s.Run);
                var worth = SpeechAsk.Worth(s.Run, asked);
                for (var k = 0; k < asked.Count; k++) s.Run.Items[asked[k]].Picks = worth.Contains(asked[k]) ? answers[k] : new Dictionary<string, double>();
                var (vk, rk) = Count();
                for (var k = 0; k < asked.Count; k++) s.Run.Items[asked[k]].Picks = answers[k];
                questions += asked.Count; kept += worth.Count; voiced += v; right += r; voicedKept += vk; rightKept += rk;
            }
            if (questions == 0) continue;
            var name = modern ? "Present-day scenes" : "Classics";
            Log($"| {name}, every question | {questions} | {voiced} | {(voiced == 0 ? "-" : $"{right * 100.0 / voiced:0.0}%")} |");
            Log($"| {name}, only those worth asking | {kept} ({kept * 100.0 / questions:0}%) | {voicedKept} | {(voicedKept == 0 ? "-" : $"{rightKept * 100.0 / voicedKept:0.0}%")} |");
        }
        Log($"\n## With those, every asked line\n\n### Classics\n\n{head}{Curve([.. samples.Where(x => !x.Book.Modern)], all)}\n### Present-day scenes\n\n{head}{Curve([.. samples.Where(x => x.Book.Modern)], all)}");
    }
}
