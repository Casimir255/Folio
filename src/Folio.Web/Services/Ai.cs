using System.Text;
using Folio.Web.Data;
using Folio.Web.Domain;
using LLama;
using LLama.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Folio.Web.Services;

/// <summary>Things the local AI does, each with its own switch on the admin page.</summary>
public enum AiFeature { Speakers, Moods, Summaries, Recaps, WhoIs, Names, Meaning }

public record AiConfig(bool Enabled, string ModelUrl, string ModelPath, int ContextSize, int GpuLayers, int Threads, bool SummarizeOnAdd,
    string EmbedModelUrl = "", string EmbedModelPath = "", bool SpeakerPicks = false, int Parallel = 4)
{
    /// <summary>Features an admin switched off. New ones start switched on.</summary>
    public IReadOnlySet<AiFeature> Off { get; init; } = new HashSet<AiFeature>();
    /// <summary>How likely a line's speaker must be (0 to 1) before it gets that character's voice.</summary>
    public double SureEnough { get; init; } = 0.85;
    public bool Has(AiFeature feature) => Enabled && !Off.Contains(feature);
    /// <summary>Whether the model's own picks count for lines the clues leave unsure.</summary>
    public bool UsePicks => SpeakerPicks && Has(AiFeature.Speakers);
    /// <summary>Whether there is anything to get ready for a book (see <see cref="PrepareJob"/>): only an EPUB has speakers to find.</summary>
    public bool CanPrepare(BookFormat format) => format != BookFormat.Cbz && Has(AiFeature.Summaries) || format == BookFormat.Epub && Has(AiFeature.Speakers);
    public string ModelName => Path.GetFileNameWithoutExtension(ModelPath);
    public string EmbedModelName => Path.GetFileNameWithoutExtension(EmbedModelPath);
    public bool EmbedReady => Has(AiFeature.Meaning) && EmbedModelPath.Length > 0 && File.Exists(EmbedModelPath);
}

/// <summary>AI settings: appsettings first, then what an admin changed on the admin page.</summary>
public class AiSettings(ServerSettings settings, IOptions<FolioOptions> options)
{
    public const string EnabledKey = "Ai.Enabled", ModelUrlKey = "Ai.ModelUrl", GpuLayersKey = "Ai.GpuLayers", SummarizeOnAddKey = "Ai.SummarizeOnAdd",
        EmbedModelUrlKey = "Ai.EmbedModelUrl", OffKey = "Ai.Off", SpeakerPicksKey = "Ai.SpeakerPicks";

    /// <summary>The background work behind each feature, so switching one off also clears its queue. Speakers and moods are part of preparing a book (see StoppedKinds).</summary>
    public static readonly IReadOnlyDictionary<AiFeature, string> JobKindOf = new Dictionary<AiFeature, string>
    {
        [AiFeature.Summaries] = JobKinds.Summarize, [AiFeature.Recaps] = JobKinds.Recap,
        [AiFeature.WhoIs] = JobKinds.WhoIs, [AiFeature.Names] = JobKinds.FindNames, [AiFeature.Meaning] = JobKinds.Embed,
    };

    /// <summary>The kinds of job that have nothing left to do with these features off. Preparing a book goes on while speakers or summaries are on.</summary>
    public static HashSet<string> StoppedKinds(IReadOnlySet<AiFeature> off)
    {
        var kinds = JobKindOf.Where(k => off.Contains(k.Key)).Select(k => k.Value).ToHashSet();
        if (off.Contains(AiFeature.Speakers) && off.Contains(AiFeature.Summaries)) kinds.Add(JobKinds.Prepare);
        return kinds;
    }

    public Task SetOffAsync(IEnumerable<AiFeature> off) => settings.SetAsync(OffKey, string.Join(',', off.Distinct().Order()));

    public async Task<AiConfig> GetAsync()
    {
        var o = options.Value.Ai;
        var enabled = await settings.GetAsync(EnabledKey) is { } e ? e == "true" : o.Enabled;
        var url = await settings.GetAsync(ModelUrlKey) ?? o.ModelUrl;
        var gpu = int.TryParse(await settings.GetAsync(GpuLayersKey), out var g) ? g : o.GpuLayers;
        var onAdd = await settings.GetAsync(SummarizeOnAddKey) is { } a ? a == "true" : o.SummarizeOnAdd;
        var embed = await settings.GetAsync(EmbedModelUrlKey) ?? o.EmbedModelUrl;
        var picks = await settings.GetAsync(SpeakerPicksKey) is { } p ? p == "true" : o.SpeakerPicks;
        return new AiConfig(enabled, url, ModelPathFor(url), o.ContextSize, gpu, await settings.NumberAsync(NumberSetting.AiThreads), onAdd, embed, ModelPathFor(embed), picks, o.Parallel)
        {
            Off = (await settings.GetAsync(OffKey) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => Enum.TryParse<AiFeature>(x, true, out var f) ? f : (AiFeature?)null).OfType<AiFeature>().ToHashSet(),
            SureEnough = await settings.NumberAsync(NumberSetting.SpeakerCutoff) / 100.0,
        };
    }

    public string ModelPathFor(string url)
    {
        var name = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? Path.GetFileName(uri.AbsolutePath) : "model.gguf";
        if (string.IsNullOrWhiteSpace(name) || !name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) name = "model.gguf";
        name = string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_'));
        return Path.Combine(Path.GetFullPath(options.Value.DataPath), "models", name);
    }

    public static bool ValidUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.AbsolutePath.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Text in, text out. The real one runs a local model; tests use a fake.</summary>
public interface ITextGenerator
{
    /// <summary>Writes a reply to one instruction. Throws <see cref="AiNotReadyException"/> when there's no model yet.</summary>
    Task<string> CompleteAsync(string system, string prompt, int maxTokens, CancellationToken ct);
    /// <summary>Roughly how many tokens a text is, to keep prompts inside the model's window.</summary>
    int CountTokens(string text);
    /// <summary>
    /// Has the model pick one lettered answer for each question about the same text, without writing anything: for
    /// each question, the chance of each of its answers.
    /// </summary>
    Task<double[][]> ChooseAsync(string system, string shared, IReadOnlyList<ChoiceQuestion> questions, CancellationToken ct);
    /// <summary>
    /// Everything asked about one text (<paramref name="shared"/>, which may be empty) in one go: the text is read
    /// once, and the answers are worked out side by side, which is much quicker than one call for each. Lettered
    /// answers aren't written out at all: the chance of each letter is read from what the model would say next.
    /// </summary>
    async Task<AiAnswer[]> AskAsync(string system, string shared, IReadOnlyList<AiAsk> asks, CancellationToken ct)
    {
        // Without an engine that can share the work, one after the other.
        var answers = new AiAnswer[asks.Count];
        var questions = Enumerable.Range(0, asks.Count).Where(i => asks[i].Options > 0).ToList();
        if (questions.Count > 0)
        {
            var chances = await ChooseAsync(system, shared, [.. questions.Select(i => new ChoiceQuestion(asks[i].Prompt, asks[i].Options))], ct);
            for (var k = 0; k < questions.Count; k++) answers[questions[k]] = new AiAnswer("", chances[k]);
        }
        for (var i = 0; i < asks.Count; i++)
            if (asks[i].Options == 0)
                answers[i] = new AiAnswer(await CompleteAsync(system, shared.Length > 0 ? shared + "\n\n" + asks[i].Prompt : asks[i].Prompt, asks[i].MaxTokens, ct), []);
        return answers;
    }
    /// <summary>What the model has done since the server started, for seeing where the time goes.</summary>
    AiStats Stats => new(0, 0, 0, 0, 0, 0);
}

/// <summary>
/// How much the local model has read and written (in tokens: word pieces) and how long each took. Reading is
/// several times quicker than writing on a CPU; <paramref name="Reused"/> counts text it didn't have to read again.
/// </summary>
public record AiStats(long Calls, long Read, long Reused, long Written, double ReadSeconds, double WriteSeconds)
{
    public static AiStats operator -(AiStats a, AiStats b) =>
        new(a.Calls - b.Calls, a.Read - b.Read, a.Reused - b.Reused, a.Written - b.Written, a.ReadSeconds - b.ReadSeconds, a.WriteSeconds - b.WriteSeconds);
    public static AiStats operator +(AiStats a, AiStats b) =>
        new(a.Calls + b.Calls, a.Read + b.Read, a.Reused + b.Reused, a.Written + b.Written, a.ReadSeconds + b.ReadSeconds, a.WriteSeconds + b.WriteSeconds);
    public double Seconds => ReadSeconds + WriteSeconds;
}

public class AiNotReadyException(string message) : Exception(message);

/// <summary>The text sent to the model doesn't fit in its window.</summary>
public class PromptTooLongException(string message) : Exception(message);

/// <summary>
/// Runs a GGUF model in-process with LLamaSharp: no separate server or app. The model is loaded the
/// first time it's needed and kept in memory; one caller is served at a time, and what that caller asks
/// for is done together where it can be (see <see cref="LlamaEngine"/>).
/// </summary>
public sealed class LlamaTextGenerator(IServiceScopeFactory scopes, ILogger<LlamaTextGenerator> logger) : ITextGenerator, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private LLamaWeights? _weights;
    private LlamaEngine? _engine;
    private string? _loadedKey;
    private AiStats _earlier = new(0, 0, 0, 0, 0, 0);   // from models loaded before this one
    public AiStats Stats => _earlier + (_engine?.Stats ?? new(0, 0, 0, 0, 0, 0));

    private async Task<LlamaEngine> LoadAsync(CancellationToken ct)
    {
        AiConfig config;
        using (var scope = scopes.CreateScope()) config = await scope.ServiceProvider.GetRequiredService<AiSettings>().GetAsync();
        if (!config.Enabled) throw new AiNotReadyException("AI features are turned off. An admin can turn them on in Server admin.");
        if (!File.Exists(config.ModelPath)) throw new AiNotReadyException("The AI model hasn't been downloaded yet. An admin can download it in Server admin.");

        var key = $"{config.ModelPath}|{config.GpuLayers}|{config.ContextSize}|{config.Threads}|{config.Parallel}";
        if (_engine is not null && _loadedKey == key) return _engine;
        Unload();
        logger.LogInformation("Loading AI model {Model}", config.ModelPath);
        _weights = await LLamaWeights.LoadFromFileAsync(new ModelParams(config.ModelPath) { GpuLayerCount = config.GpuLayers }, ct);
        var cores = Math.Min(16, Environment.ProcessorCount);
        _engine = new LlamaEngine(_weights, config.ModelPath, Math.Max(1024, config.ContextSize), config.GpuLayers,
            config.Threads > 0 ? config.Threads : Math.Max(1, cores - 1), config.Parallel);
        _loadedKey = key;
        // Unless an admin fixed the number of threads, a two-second trial picks it.
        if (config.Threads <= 0 && config.GpuLayers == 0)
            logger.LogInformation("The AI model runs on {Threads} threads", await _engine.TuneAsync([cores, cores - 1, cores / 2], ct));
        return _engine;
    }

    public async Task<AiAnswer[]> AskAsync(string system, string shared, IReadOnlyList<AiAsk> asks, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return await (await LoadAsync(ct)).AskAsync(system, shared, asks, ct); }
        finally { _gate.Release(); }
    }

    public async Task<string> CompleteAsync(string system, string prompt, int maxTokens, CancellationToken ct) =>
        (await AskAsync(system, "", [new AiAsk(prompt, maxTokens)], ct))[0].Text;

    public async Task<double[][]> ChooseAsync(string system, string shared, IReadOnlyList<ChoiceQuestion> questions, CancellationToken ct) =>
        [.. (await AskAsync(system, shared, [.. questions.Select(q => new AiAsk(q.Text, Options: q.Options))], ct)).Select(a => a.Chances)];

    public int CountTokens(string text)
    {
        var w = _weights;
        if (w is null) return text.Length / 4 + 1;
        try { return w.Tokenize(text, false, false, Encoding.UTF8).Length; } catch { return text.Length / 4 + 1; }
    }

    /// <summary>Frees the model's memory, e.g. after an admin turns AI off or changes the model.</summary>
    public async Task UnloadAsync()
    {
        await _gate.WaitAsync();
        try { Unload(); }
        finally { _gate.Release(); }
    }

    private void Unload()
    {
        if (_engine is not null) _earlier += _engine.Stats;
        _engine?.Dispose();
        _engine = null;
        _weights?.Dispose();
        _weights = null;
        _loadedKey = null;
    }

    public void Dispose() { _engine?.Dispose(); _weights?.Dispose(); }
}

/// <summary>Downloads the model file, with progress, resuming a partial download when the server allows it.</summary>
public class DownloadModelJob(AiSettings ai, IHttpClientFactory http, ILogger<DownloadModelJob> logger, ApplicationDbContext db, JobQueue queue) : IJobHandler
{
    public const string ClientName = "ModelDownload";
    public const string EmbedInput = "embed";
    public string Kind => JobKinds.DownloadModel;
    public JobLane Lane => JobLane.General;

    public async Task<string?> RunAsync(Job job, JobContext context, CancellationToken ct)
    {
        var c = await ai.GetAsync();
        // Input "embed" fetches the small embedding model instead of the text model.
        var (url, path) = job.Input == EmbedInput ? (c.EmbedModelUrl, c.EmbedModelPath) : (c.ModelUrl, c.ModelPath);
        if (!AiSettings.ValidUrl(url)) throw new InvalidOperationException("The model address must be an https link to a .gguf file.");
        if (File.Exists(path)) return "Already downloaded.";
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var part = path + ".part";

        var client = http.CreateClient(ClientName);
        var have = File.Exists(part) ? new FileInfo(part).Length : 0;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (have > 0) request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(have, null);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"The download server answered {(int)response.StatusCode}.");
        if (response.StatusCode != System.Net.HttpStatusCode.PartialContent) have = 0; // no resume: start over
        var total = have + (response.Content.Headers.ContentLength ?? 0);

        await using (var file = new FileStream(part, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true))
        await using (var stream = await response.Content.ReadAsStreamAsync(ct))
        {
            var buffer = new byte[1 << 16];
            long done = have;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                if (total > 0) await context.ReportAsync((double)done / total, $"{done / 1048576} of {total / 1048576} MB");
            }
        }
        // A model file starts with "GGUF"; anything else (an error page) is thrown away.
        await using (var check = File.OpenRead(part))
        {
            var magic = new byte[4];
            if (await check.ReadAsync(magic, ct) < 4 || Encoding.ASCII.GetString(magic) != "GGUF")
            {
                check.Close();
                File.Delete(part);
                throw new InvalidOperationException("That address didn't give a GGUF model file.");
            }
        }
        File.Move(part, path, overwrite: true);
        logger.LogInformation("Downloaded AI model to {Path}", path);
        // With the search model here, index every book for search by meaning in the background.
        if (job.Input == EmbedInput)
            foreach (var id in await db.Books.Where(b => b.Format != BookFormat.Cbz).Select(b => b.Id).ToListAsync(ct))
                await queue.EnqueueAsync(JobKinds.Embed, id, priority: JobQueue.Low);
        return "Downloaded.";
    }
}
