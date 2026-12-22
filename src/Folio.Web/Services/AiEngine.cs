using System.Diagnostics;
using System.Text;
using LLama;
using LLama.Batched;
using LLama.Common;
using LLama.Native;
using LLama.Sampling;

namespace Folio.Web.Services;

/// <summary>
/// One thing to do with a text the model has read: write something (<paramref name="MaxTokens"/> at most), or pick
/// one of a few lettered answers (<paramref name="Options"/> of them: "A) Tom", "B) Martha"…).
/// </summary>
public record AiAsk(string Prompt, int MaxTokens = 0, int Options = 0);

/// <summary>What came back: the text written, or the chance of each lettered answer (they add up to 1).</summary>
public record AiAnswer(string Text, double[] Chances);

/// <summary>A question with lettered answers: <paramref name="Options"/> is how many letters it offers.</summary>
public record ChoiceQuestion(string Text, int Options);

/// <summary>
/// Runs a local model so that as little as possible is done twice or one at a time.
/// <list type="bullet">
/// <item>A text several things are asked about is read once; each ask carries on from a copy of that reading, and
/// the reading is kept, so the next call about the same text doesn't read it again either.</item>
/// <item>Writing is the slow part on a CPU (every word means a pass over the whole model), so up to
/// <see cref="Parallel"/> asks are written in the same passes: four at once come out about twice as fast.</item>
/// <item>A lettered answer isn't written at all: the chance of each letter is read from what the model would say next.
/// These go one at a time (reading gains nothing from company, and the answer stays the same whatever else was asked).</item>
/// </list>
/// One memory serves all of it. Not safe for two callers at once: the owner lets one in at a time.
/// </summary>
public sealed class LlamaEngine : IDisposable
{
    public const int MaxOptions = 8;
    private const int Spare = 8;            // room left free in the window
    private const int WorthKeeping = 16;    // a shared start shorter than this isn't worth a copy

    private readonly LLamaWeights _weights;
    private readonly string _modelPath;
    private readonly int _gpuLayers;
    private BatchedExecutor _executor;
    private readonly int _window;
    private readonly LLamaToken[][] _letters;              // the tokens that mean "A", "B", …
    private readonly int _think = -1;                      // the token a model that thinks aloud starts with, when it has one
    private bool _thinksBeforeChoosing;                    // found out the first time it happens
    private Conversation? _kept;                           // the reading the last call's asks shared
    private LLamaToken[] _keptTokens = [];

    /// <summary>How many asks run at once.</summary>
    public int Parallel { get; }
    public int Threads { get; private set; }
    public AiStats Stats { get; private set; } = new(0, 0, 0, 0, 0, 0);

    public LlamaEngine(LLamaWeights weights, string modelPath, int window, int gpuLayers, int threads, int parallel)
    {
        _weights = weights;
        _modelPath = modelPath;
        _gpuLayers = gpuLayers;
        Parallel = Math.Clamp(parallel, 1, 8);
        Threads = Math.Max(1, threads);
        _executor = Open(window);
        _window = (int)_executor.Context.ContextSize;
        _letters = [.. Enumerable.Range(0, MaxOptions).Select(i => LettersFor((char)('A' + i)))];
        if (weights.Tokenize("<think>", false, true, Encoding.UTF8) is [var think]) _think = (int)think;
    }

    /// <summary>The model's window: what it has read and what it writes must fit in it together.</summary>
    public int Window => _window;

    /// <summary>How many times the model's memory had to be started afresh after a stop or an error.</summary>
    public int Restarts { get; private set; }

    private BatchedExecutor Open(int window) => new(_weights, new ModelParams(_modelPath)
    {
        ContextSize = (uint)window, GpuLayerCount = _gpuLayers, BatchSize = 512,
        // One buffer for every ask: copies of a reading share its cells instead of each needing their own window.
        SeqMax = (uint)(Parallel + 1), KVUnified = true,
        Threads = Threads, BatchThreads = Threads,
    });

    /// <summary>
    /// Starts the model's memory afresh. What was handed to it and not yet read can't be taken back: left alone it
    /// would be read at the start of the next ask, as part of a text that is no longer there, and that ask and every
    /// one after it would fail. So after a stop part-way or an error, the memory is thrown away and a new one opened.
    /// The model itself stays loaded; only the kept reading is lost.
    /// </summary>
    private void Restart()
    {
        Forget();
        _executor.Dispose();
        _executor = Open(_window);
        Restarts++;
    }

    private LLamaToken[] LettersFor(char letter) =>
        [.. new[] { $"{letter}", $" {letter}" }.Select(t => _weights.Tokenize(t, false, false, Encoding.UTF8)).Where(t => t.Length == 1).Select(t => t[0]).Distinct()];

    /// <summary>
    /// Tries a few thread counts on a short reading and keeps the quickest. More threads than real cores is slower,
    /// and how many real cores there are can't be told from the processor count alone.
    /// </summary>
    public async Task<int> TuneAsync(IEnumerable<int> candidates, CancellationToken ct)
    {
        var filler = _weights.Tokenize(string.Concat(Enumerable.Repeat("The morning was grey and the road ran on between wet hedges. ", 6)), true, false, Encoding.UTF8);
        async Task<double> TimeAsync(int threads)
        {
            _executor.Context.GenerationThreads = threads;
            _executor.Context.BatchThreads = threads;
            using var c = _executor.Create();
            c.Prompt(filler);
            var clock = Stopwatch.StartNew();
            while (c.RequiresInference) await StepAsync(ct);
            return clock.Elapsed.TotalSeconds;
        }
        var tried = candidates.Where(t => t >= 1).Distinct().OrderBy(t => t).ToList();
        if (tried.Count < 2) return Threads;
        try
        {
            await TimeAsync(Threads);   // the first pass also pages the model in: not counted
            var best = (Threads: tried[0], Seconds: double.MaxValue);
            foreach (var t in tried)
            {
                var seconds = await TimeAsync(t);
                // More threads must earn their keep: the rest of the server wants a core now and then too.
                if (seconds < best.Seconds * 0.95) best = (t, seconds);
            }
            _executor.Context.GenerationThreads = _executor.Context.BatchThreads = Threads = best.Threads;
        }
        // Stopped during the trial: carry on with the threads it started with, and nothing left half-read.
        catch { Restart(); throw; }
        return Threads;
    }

    private sealed class Work(int index, Conversation conversation, int cells)
    {
        public int Index => index;
        public Conversation Conversation => conversation;
        public int Cells => cells;
        public DefaultSamplingPipeline? Sampler;
        public StreamingTokenDecoder? Decoder;
        public int Written, Max;
    }

    /// <summary>
    /// Does every ask about <paramref name="shared"/> (which may be empty: then the asks only share the system
    /// prompt). The answers come back in the order of the asks.
    /// </summary>
    public async Task<AiAnswer[]> AskAsync(string system, string shared, IReadOnlyList<AiAsk> asks, CancellationToken ct)
    {
        var answers = new AiAnswer[asks.Count];
        if (asks.Count == 0) return answers;
        if (_executor.BatchQueueCount > 0) Restart();   // never start on top of something left over
        LLamaToken[] Prompt(int i) => Tokens(system, shared, asks[i].Prompt, asks[i].Options > 0 ? _thinksBeforeChoosing : _think >= 0);
        var prompts = Enumerable.Range(0, asks.Count).Select(Prompt).ToArray();
        var (read, reused, written, readSeconds, writeSeconds) = (0L, 0L, 0L, 0.0, 0.0);
        var active = new List<Work>();
        try
        {
            // What every ask starts with is read once. A lone ask about nothing shared is simply read through.
            var common = 0;
            if (shared.Length > 0 || asks.Count > 1)
            {
                common = Same(prompts[0], Tokens(system, shared, "", false));
                foreach (var p in prompts) common = Math.Min(Math.Min(common, p.Length - 1), Same(prompts[0], p));
                if (common < WorthKeeping) common = 0;
            }
            if (common > 0)
            {
                if (common + Spare >= _window) throw new PromptTooLongException($"The text is {common} tokens; the model's window is {_window}.");
                var have = _kept is not null && _keptTokens.Length <= common && Same(_keptTokens, prompts[0]) == _keptTokens.Length ? _keptTokens.Length : 0;
                if (have == 0) { Forget(); _kept = _executor.Create(); }
                if (common > have)
                {
                    _kept!.Prompt(prompts[0].AsSpan(have, common - have));
                    var clock = Stopwatch.StartNew();
                    while (_kept.RequiresInference) await StepAsync(ct);
                    readSeconds += clock.Elapsed.TotalSeconds;
                    read += common - have;
                }
                _keptTokens = prompts[0][..common];
                reused += (long)common * asks.Count - (common - have);
            }

            var waiting = new Queue<int>(Enumerable.Range(0, asks.Count));
            while (waiting.Count > 0 || active.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                while (waiting.Count > 0 && active.Count < Parallel)
                {
                    var i = waiting.Peek();
                    // A lettered answer is read off with nothing else in the pass. What shares a pass shifts the numbers a
                    // little, and the same question must get the same answer whatever was asked beside it.
                    if (active.Count > 0 && (asks[i].Options > 0 || asks[active[0].Index].Options > 0)) break;
                    var tail = prompts[i].Length - common;
                    var max = asks[i].Options > 0 ? 1 : Math.Max(1, asks[i].MaxTokens);
                    var room = _window - Spare - _keptTokens.Length - active.Sum(a => a.Cells) - tail;
                    if (room < max)
                    {
                        if (active.Count > 0) break;                              // wait for one to finish
                        if (common == 0 && _kept is not null) { Forget(); continue; }   // an old reading is in the way
                        if (room < Math.Min(max, 32)) throw new PromptTooLongException($"The prompt is {prompts[i].Length} tokens; the model's window is {_window}.");
                        max = room;
                    }
                    waiting.Dequeue();
                    var c = common > 0 ? _kept!.Fork() : _executor.Create();
                    var work = new Work(i, c, tail + max) { Max = max };
                    active.Add(work);
                    c.Prompt(prompts[i].AsSpan(common));
                    read += tail;
                    if (asks[i].Options > 0) continue;
                    work.Sampler = new DefaultSamplingPipeline { Temperature = 0.3f, TopP = 0.9f, RepeatPenalty = 1.1f };
                    work.Decoder = new StreamingTokenDecoder(Encoding.UTF8, _weights);
                }

                var writing = active.Any(a => a.Written > 0);
                var step = Stopwatch.StartNew();
                await StepAsync(ct);
                if (writing) writeSeconds += step.Elapsed.TotalSeconds; else readSeconds += step.Elapsed.TotalSeconds;

                // Each one whose turn just came: an answer is read off, a piece of writing gets its next word.
                for (var k = active.Count - 1; k >= 0; k--)
                {
                    var w = active[k];
                    if (!w.Conversation.RequiresSampling) continue;
                    var ask = asks[w.Index];
                    if (ask.Options > 0)
                    {
                        var chances = Chances(w.Conversation.Sample(), ask.Options, out var mass, out var thinking);
                        Finish(active, k);
                        // A model that thinks aloud starts with "<think>" instead of a letter: hand it an empty thought and ask again.
                        if (mass < 0.5 && thinking && !_thinksBeforeChoosing)
                        {
                            _thinksBeforeChoosing = true;
                            for (var i = 0; i < asks.Count; i++) if (asks[i].Options > 0) prompts[i] = Prompt(i);
                            waiting.Enqueue(w.Index);
                        }
                        else answers[w.Index] = new AiAnswer("", chances);
                        continue;
                    }
                    var token = w.Conversation.Sample(w.Sampler!);
                    if (token.IsEndOfGeneration(_weights.Vocab) || w.Written >= w.Max)
                    {
                        answers[w.Index] = new AiAnswer(Clean(w.Decoder!.Read()), []);
                        Finish(active, k);
                        continue;
                    }
                    w.Decoder!.Add(token);
                    w.Written++;
                    written++;
                    w.Conversation.Prompt(token);
                }
            }
            return answers;
        }
        catch (Exception e)
        {
            while (active.Count > 0) Finish(active, active.Count - 1);
            // Whatever was waiting to be read when this stopped has to go, and after an error what the model holds can't
            // be trusted either (see Restart). A stop or a too-long prompt that left nothing waiting keeps the reading.
            if (_executor.BatchQueueCount > 0 || e is not (OperationCanceledException or PromptTooLongException)) Restart();
            throw;
        }
        finally { Stats += new AiStats(asks.Count, read, reused, written, readSeconds, writeSeconds); }
    }

    private static void Finish(List<Work> active, int at)
    {
        var w = active[at];
        active.RemoveAt(at);
        w.Sampler?.Dispose();
        w.Conversation.Dispose();
    }

    private async Task StepAsync(CancellationToken ct)
    {
        // Stopping is only looked at between passes: a pass that was handed over is always seen through.
        ct.ThrowIfCancellationRequested();
        // Whoever asks for a pass is waiting for something to be read. With nothing there the wait would never end.
        if (_executor.BatchQueueCount == 0) throw new InvalidOperationException("The model had nothing to read where something was expected.");
        var status = await _executor.Infer(CancellationToken.None);
        if (status == DecodeResult.Ok) return;
        throw new InvalidOperationException(status == DecodeResult.NoKvSlot ? "The model ran out of room for what it was reading." : $"The model couldn't read the prompt ({status}).");
    }

    /// <summary>Lets go of the kept reading, which frees its room.</summary>
    public void Forget()
    {
        _kept?.Dispose();
        _kept = null;
        _keptTokens = [];
    }

    private LLamaToken[] Tokens(string system, string shared, string prompt, bool skipThinking)
    {
        var template = new LLamaTemplate(_weights) { AddAssistant = true };
        template.Add("system", system);
        template.Add("user", shared.Length > 0 ? shared + "\n\n" + prompt : prompt);
        return _weights.Tokenize(Encoding.UTF8.GetString(template.Apply()) + (skipThinking ? "<think>\n\n</think>\n\n" : ""), true, true, Encoding.UTF8);
    }

    /// <summary>How many tokens two prompts start with in common.</summary>
    private static int Same(LLamaToken[] a, LLamaToken[] b)
    {
        var n = 0;
        while (n < a.Length && n < b.Length && a[n] == b[n]) n++;
        return n;
    }

    private static readonly string[] Stops = ["<|im_end|>", "<|eot_id|>", "<end_of_turn>", "</s>"];

    private static string Clean(string written)
    {
        foreach (var stop in Stops) written = written.Replace(stop, "");
        if (written.LastIndexOf("</think>", StringComparison.Ordinal) is >= 0 and var thought) written = written[(thought + 8)..];
        return written.Trim();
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
        // How much of what the model expected next was one of the letters: low means the question wasn't understood.
        mass = sum / total;
        for (var o = 0; o < options; o++) chances[o] = sum > 0 ? chances[o] / sum : 1.0 / options;
        thinking = best == _think;
        return chances;
    }

    public void Dispose()
    {
        Forget();
        _executor.Dispose();
    }
}
