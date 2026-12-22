using System.Text;
using Folio.Web.Data;
using Folio.Web.Domain;
using LLama;
using LLama.Common;
using LLama.Sampling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Folio.Web.Services;

/// <summary>Things the local AI does, each with its own switch on the admin page.</summary>
public enum AiFeature { Speakers, Moods, Summaries, Recaps, WhoIs, Names, Meaning }

public record AiConfig(bool Enabled, string ModelUrl, string ModelPath, int ContextSize, int GpuLayers, int Threads, bool SummarizeOnAdd,
    string EmbedModelUrl = "", string EmbedModelPath = "")
{
    /// <summary>Features an admin switched off. New ones start switched on.</summary>
    public IReadOnlySet<AiFeature> Off { get; init; } = new HashSet<AiFeature>();
    /// <summary>How likely a line's speaker must be (0 to 1) before it gets that character's voice.</summary>
    public double SureEnough { get; init; } = 0.85;
    public bool Has(AiFeature feature) => Enabled && !Off.Contains(feature);
    public string ModelName => Path.GetFileNameWithoutExtension(ModelPath);
    public string EmbedModelName => Path.GetFileNameWithoutExtension(EmbedModelPath);
    public bool EmbedReady => Has(AiFeature.Meaning) && EmbedModelPath.Length > 0 && File.Exists(EmbedModelPath);
}

/// <summary>AI settings: appsettings first, then what an admin changed on the admin page.</summary>
public class AiSettings(ServerSettings settings, IOptions<FolioOptions> options)
{
    public const string EnabledKey = "Ai.Enabled", ModelUrlKey = "Ai.ModelUrl", GpuLayersKey = "Ai.GpuLayers", SummarizeOnAddKey = "Ai.SummarizeOnAdd",
        EmbedModelUrlKey = "Ai.EmbedModelUrl", OffKey = "Ai.Off";

    /// <summary>The background work behind each feature, so switching one off also clears its queue. Moods come with speakers.</summary>
    public static readonly IReadOnlyDictionary<AiFeature, string> JobKindOf = new Dictionary<AiFeature, string>
    {
        [AiFeature.Speakers] = JobKinds.ListenAi, [AiFeature.Summaries] = JobKinds.Summarize, [AiFeature.Recaps] = JobKinds.Recap,
        [AiFeature.WhoIs] = JobKinds.WhoIs, [AiFeature.Names] = JobKinds.FindNames, [AiFeature.Meaning] = JobKinds.Embed,
    };

    public Task SetOffAsync(IEnumerable<AiFeature> off) => settings.SetAsync(OffKey, string.Join(',', off.Distinct().Order()));

    public async Task<AiConfig> GetAsync()
    {
        var o = options.Value.Ai;
        var enabled = await settings.GetAsync(EnabledKey) is { } e ? e == "true" : o.Enabled;
        var url = await settings.GetAsync(ModelUrlKey) ?? o.ModelUrl;
        var gpu = int.TryParse(await settings.GetAsync(GpuLayersKey), out var g) ? g : o.GpuLayers;
        var onAdd = await settings.GetAsync(SummarizeOnAddKey) is { } a ? a == "true" : o.SummarizeOnAdd;
        var embed = await settings.GetAsync(EmbedModelUrlKey) ?? o.EmbedModelUrl;
        return new AiConfig(enabled, url, ModelPathFor(url), o.ContextSize, gpu, await settings.NumberAsync(NumberSetting.AiThreads), onAdd, embed, ModelPathFor(embed))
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
}

public class AiNotReadyException(string message) : Exception(message);

/// <summary>The text sent to the model doesn't fit in its window.</summary>
public class PromptTooLongException(string message) : Exception(message);

/// <summary>
/// Runs a GGUF model in-process with LLamaSharp: no separate server or app. The model is loaded the
/// first time it's needed and kept in memory; one request runs at a time.
/// </summary>
public sealed class LlamaTextGenerator(IServiceScopeFactory scopes, ILogger<LlamaTextGenerator> logger) : ITextGenerator, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private LLamaWeights? _weights;
    private ModelParams? _params;
    private string? _loadedKey;

    private async Task<(LLamaWeights, ModelParams)> LoadAsync(CancellationToken ct)
    {
        AiConfig config;
        using (var scope = scopes.CreateScope()) config = await scope.ServiceProvider.GetRequiredService<AiSettings>().GetAsync();
        if (!config.Enabled) throw new AiNotReadyException("AI features are turned off. An admin can turn them on in Server admin.");
        if (!File.Exists(config.ModelPath)) throw new AiNotReadyException("The AI model hasn't been downloaded yet. An admin can download it in Server admin.");

        var key = $"{config.ModelPath}|{config.GpuLayers}|{config.ContextSize}|{config.Threads}";
        if (_weights is not null && _loadedKey == key) return (_weights, _params!);
        _weights?.Dispose();
        _weights = null;
        var p = new ModelParams(config.ModelPath)
        {
            ContextSize = (uint)Math.Max(1024, config.ContextSize),
            GpuLayerCount = config.GpuLayers,
        };
        if (config.Threads > 0) p.Threads = config.Threads;
        else p.Threads = Math.Max(1, Math.Min(8, Environment.ProcessorCount - 1));
        logger.LogInformation("Loading AI model {Model}", config.ModelPath);
        _weights = await LLamaWeights.LoadFromFileAsync(p, ct);
        _params = p;
        _loadedKey = key;
        return (_weights, p);
    }

    public async Task<string> CompleteAsync(string system, string prompt, int maxTokens, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var (weights, p) = await LoadAsync(ct);
            var template = new LLamaTemplate(weights) { AddAssistant = true };
            template.Add("system", system);
            template.Add("user", prompt);
            var text = Encoding.UTF8.GetString(template.Apply());
            // Prompt and answer must fit in the model's window, or llama.cpp fails part-way ("NoKvSlot").
            var window = (int)(p.ContextSize ?? 4096);
            var promptTokens = weights.Tokenize(text, true, true, Encoding.UTF8).Length;
            if (promptTokens + 32 >= window)
                throw new PromptTooLongException($"The prompt is {promptTokens} tokens; the model's window is {window}.");
            maxTokens = Math.Min(maxTokens, window - promptTokens - 8);

            var executor = new StatelessExecutor(weights, p);
            var inference = new InferenceParams
            {
                MaxTokens = maxTokens,
                SamplingPipeline = new DefaultSamplingPipeline { Temperature = 0.3f, TopP = 0.9f, RepeatPenalty = 1.1f },
                AntiPrompts = ["<|im_end|>", "<|eot_id|>", "<end_of_turn>", "</s>"],
            };
            var output = new StringBuilder();
            await foreach (var piece in executor.InferAsync(text, inference, ct)) output.Append(piece);
            var result = output.ToString();
            foreach (var stop in inference.AntiPrompts) result = result.Replace(stop, "");
            return result.Trim();
        }
        finally { _gate.Release(); }
    }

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
        try { _weights?.Dispose(); _weights = null; _loadedKey = null; }
        finally { _gate.Release(); }
    }

    public void Dispose() => _weights?.Dispose();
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
