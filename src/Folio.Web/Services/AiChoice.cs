using System.Text;
using LLama;
using LLama.Common;
using LLama.Native;

namespace Folio.Web.Services;

/// <summary>A question with lettered answers ("A) Tom", "B) Martha"…): <paramref name="Options"/> is how many letters it offers.</summary>
public record ChoiceQuestion(string Text, int Options);

/// <summary>
/// Has a local model pick one of a few lettered answers, and says how sure it is of each. Nothing is written out:
/// the model reads the prompt once and the chance of each letter is read straight from what it would say next,
/// which is many times quicker than letting it write an answer and gives a number instead of a word.
/// Questions about the same text share the reading of that text.
/// </summary>
public sealed class LlamaChooser : IDisposable
{
    private readonly LLamaWeights _weights;
    private readonly LLamaContext _context;
    private readonly List<LLamaToken> _read = [];      // what the model has read so far, to carry on from
    private readonly LLamaToken[][] _letters;          // the tokens that mean "A", "B", …
    private readonly int _window;
    private readonly int _batchSize;
    private string? _thinkSkip;                        // for models that think aloud first: the text that says "done thinking"
    /// <summary>How much of what the model expected next was one of the letters, in the last answer: low means the question wasn't understood.</summary>
    public double LastMass { get; private set; }

    public const int MaxOptions = 8;
    /// <summary>Tokens read from scratch and tokens reused from an earlier question, since this was made.</summary>
    public long TokensRead { get; private set; }
    public long TokensReused { get; private set; }

    public LlamaChooser(LLamaWeights weights, ModelParams p)
    {
        _weights = weights;
        _context = weights.CreateContext(p);
        _window = (int)_context.ContextSize;
        _batchSize = (int)Math.Max(32, Math.Min(p.BatchSize, 512));
        _letters = [.. Enumerable.Range(0, MaxOptions).Select(i => LettersFor((char)('A' + i)))];
    }

    private LLamaToken[] LettersFor(char letter) =>
        [.. new[] { $"{letter}", $" {letter}" }.Select(t => _weights.Tokenize(t, false, false, Encoding.UTF8)).Where(t => t.Length == 1).Select(t => t[0]).Distinct()];

    /// <summary>
    /// For each question, the chance of each of its answers (they add up to 1). <paramref name="shared"/> is the text
    /// every question is about; it is read once.
    /// </summary>
    public double[][] Choose(string system, string shared, IReadOnlyList<ChoiceQuestion> questions, CancellationToken ct = default)
    {
        var result = new double[questions.Count][];
        var prompts = questions.Select(q => Prompt(system, shared, q)).ToList();
        if (_noRewind && prompts.Count > 1) Remember(prompts);
        for (var q = 0; q < questions.Count; q++)
        {
            ct.ThrowIfCancellationRequested();
            var chances = Chances(Read(prompts[q]), questions[q].Options, out var mass, out var thinking);
            // A model that thinks aloud starts with "<think>" instead of a letter: hand it an empty thought and ask again.
            if (mass < 0.5 && _thinkSkip is null && thinking)
            {
                _thinkSkip = "<think>\n\n</think>\n\n";
                prompts = [.. questions.Select(x => Prompt(system, shared, x))];
                chances = Chances(Read(prompts[q]), questions[q].Options, out _, out _);
            }
            result[q] = chances;
        }
        _kept?.Dispose();
        _kept = null;
        return result;
    }

    private LLamaToken[] Prompt(string system, string shared, ChoiceQuestion question)
    {
        var template = new LLamaTemplate(_weights) { AddAssistant = true };
        template.Add("system", system);
        template.Add("user", shared + "\n\n" + question.Text);
        var tokens = _weights.Tokenize(Encoding.UTF8.GetString(template.Apply()) + _thinkSkip, true, true, Encoding.UTF8);
        if (tokens.Length + 4 >= _window) throw new PromptTooLongException($"The prompt is {tokens.Length} tokens; the model's window is {_window}.");
        return tokens;
    }

    // Some models can't go back to the middle of what they have read. For those, the part the questions share is
    // read once and kept as a snapshot to start each question from.
    private bool _noRewind;
    private LLamaContext.State? _kept;
    private int _keptLength;

    private void Remember(List<LLamaToken[]> prompts)
    {
        var shared = prompts[0].Length - 1;
        foreach (var p in prompts.Skip(1)) { var n = 0; while (n < shared && n < p.Length - 1 && p[n] == prompts[0][n]) n++; shared = n; }
        _kept?.Dispose();
        _kept = null;
        if (shared < 32) return;
        Forget();
        Decode(prompts[0], 0, shared, false);
        _kept = _context.GetState();
        _keptLength = shared;
    }

    /// <summary>Has the model read a prompt, reusing whatever start it shares with the last one, and gives what it expects next.</summary>
    private ReadOnlySpan<float> Read(LLamaToken[] tokens)
    {
        var same = 0;
        while (same < tokens.Length - 1 && same < _read.Count && tokens[same] == _read[same]) same++;
        if (same < _read.Count)
        {
            if (_kept is not null && same >= _keptLength)
            {
                // Back to the snapshot of the shared part.
                _context.LoadState(_kept);
                _read.RemoveRange(_keptLength, _read.Count - _keptLength);
                same = _keptLength;
            }
            else if (!_noRewind && Rewind(same)) _read.RemoveRange(same, _read.Count - same);
            else { _noRewind = true; Forget(); same = 0; }
        }
        TokensReused += same;
        return Decode(tokens, same, tokens.Length, true);
    }

    /// <summary>Drops everything read after the first <paramref name="keep"/> tokens. False when this model can't do that.</summary>
    private bool Rewind(int keep)
    {
        _context.NativeHandle.MemorySequenceRemove(LLamaSeqId.Zero, keep, -1);
        return _context.NativeHandle.MemorySequenceMaxPosition(LLamaSeqId.Zero).Value == keep - 1;
    }

    private ReadOnlySpan<float> Decode(LLamaToken[] tokens, int from, int to, bool wantLast)
    {
        TokensRead += to - from;
        var batch = new LLamaBatch();
        var last = -1;
        for (var i = from; i < to; i++)
        {
            var index = batch.Add(tokens[i], i, LLamaSeqId.Zero, wantLast && i == to - 1);
            if (i == to - 1) last = index;
            if (batch.TokenCount < _batchSize && i < to - 1) continue;
            var status = _context.Decode(batch);
            if (status != DecodeResult.Ok) { Forget(); throw new InvalidOperationException($"The model couldn't read the prompt ({status})."); }
            if (i < to - 1) batch.Clear();
        }
        _read.AddRange(tokens.AsSpan(from, to - from).ToArray());
        return wantLast ? _context.NativeHandle.GetLogitsIth(last) : default;
    }

    private void Forget()
    {
        _context.NativeHandle.MemoryClear(true);
        _read.Clear();
    }

    private double[] Chances(ReadOnlySpan<float> logits, int options, out double mass, out bool thinking)
    {
        options = Math.Clamp(options, 1, MaxOptions);
        var best = 0;
        for (var i = 1; i < logits.Length; i++) if (logits[i] > logits[best]) best = i;
        var max = logits[best];
        double total = 0;
        foreach (var l in logits) total += Math.Exp(l - max);
        var chances = new double[options];
        double sum = 0;
        for (var o = 0; o < options; o++)
        {
            foreach (var t in _letters[o]) chances[o] += Math.Exp(logits[(int)t] - max);
            sum += chances[o];
        }
        mass = LastMass = sum / total;
        for (var o = 0; o < options; o++) chances[o] = sum > 0 ? chances[o] / sum : 1.0 / options;
        var think = _weights.Tokenize("<think>", false, true, Encoding.UTF8);
        thinking = think.Length == 1 && (int)think[0] == best;
        return chances;
    }

    public void Dispose() { _kept?.Dispose(); _context.Dispose(); }
}
