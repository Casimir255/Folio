using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Folio.Web.Services;

public record VoiceInfo(string Id, string Name, string Language, string? Gender);
public record NarrationStatus(bool Available, string? DefaultVoice, IReadOnlyList<VoiceInfo> Voices, string? Problem = null,
    IReadOnlyList<string>? HiddenVoices = null);
public record SpeechInput(string? Text, string? Voice);

/// <summary>Talks to a Kokoro-FastAPI server (OpenAI-style /v1/audio/speech).</summary>
public class KokoroClient(HttpClient http, ILogger<KokoroClient> log)
{
    public async Task<List<string>> VoicesAsync(Uri baseUrl, CancellationToken ct)
    {
        using var res = await http.GetAsync(new Uri(baseUrl, "v1/audio/voices"), ct);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStreamAsync(ct));
        var voices = doc.RootElement.TryGetProperty("voices", out var v) ? v : doc.RootElement;
        // Newer servers list objects with an "id"; older ones list plain names.
        return voices.ValueKind != JsonValueKind.Array ? [] : voices.EnumerateArray()
            .Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()
                : x.TryGetProperty("id", out var id) ? id.GetString()
                : x.TryGetProperty("name", out var name) ? name.GetString() : null)
            .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).Distinct().ToList();
    }

    public async Task<byte[]> SpeakAsync(Uri baseUrl, string text, string voice, CancellationToken ct)
    {
        // "af_bella@b": the same voice read with Kokoro's British English rules (lang_code), for a different accent.
        var (blend, accent) = Api.NarrationEndpoints.SplitAccent(voice);
        var json = accent is null
            ? JsonSerializer.Serialize(new { model = "kokoro", input = text, voice = blend, response_format = "mp3", speed = 1.0, stream = false })
            : JsonSerializer.Serialize(new { model = "kokoro", input = text, voice = blend, response_format = "mp3", speed = 1.0, stream = false, lang_code = accent });
        HttpResponseMessage res;
        try { res = await PostAsync(); }
        catch (HttpRequestException e) when (e.StatusCode is null && !ct.IsCancellationRequested)
        {
            // A kept-alive connection the server had already closed: try once more on a fresh one.
            res = await PostAsync();
        }
        using var _ = res;
        if (!res.IsSuccessStatusCode)
        {
            var detail = await res.Content.ReadAsStringAsync(ct);
            log.LogWarning("Kokoro answered {Status}: {Detail}", (int)res.StatusCode, detail.Length > 300 ? detail[..300] : detail);
            throw new HttpRequestException($"Kokoro answered {(int)res.StatusCode}.", null, res.StatusCode);
        }
        return await res.Content.ReadAsByteArrayAsync(ct);

        // Sent with a Content-Length rather than chunked, which every server understands.
        Task<HttpResponseMessage> PostAsync() =>
            http.PostAsync(new Uri(baseUrl, "v1/audio/speech"), new StringContent(json, Encoding.UTF8, "application/json"), ct);
    }
}

/// <summary>
/// Server narration: picks the Kokoro address (admin page first, then settings), lists voices,
/// and turns paragraphs into audio. Audio is cached on disk, so a paragraph is only generated once per voice.
/// </summary>
public class NarrationService(
    KokoroClient kokoro, ServerSettings settings, IOptions<FolioOptions> options, IMemoryCache cache, ILogger<NarrationService> log)
{
    public const string KokoroUrlKey = "Tts.KokoroUrl";
    public const string DefaultVoiceKey = "Tts.DefaultVoice";
    /// <summary>Kokoro voices an admin turned off: comma-separated ids. Hidden from readers and refused for speech.</summary>
    public const string HiddenVoicesKey = "Tts.HiddenVoices";
    public const int MaxTextLength = 2000;

    private static readonly WorkGate Gate = new();
    private static readonly ConcurrentDictionary<string, Lazy<Task<string>>> InFlight = new();
    private static int _writes;

    private FolioOptions Options => options.Value;
    private string CacheDir => Path.Combine(Path.GetFullPath(Options.DataPath), "tts-cache");

    public async Task<Uri?> KokoroUrlAsync()
    {
        // A value saved on the admin page wins, even an empty one (which turns narration off).
        var url = await settings.GetAsync(KokoroUrlKey) ?? Options.Tts.KokoroUrl;
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!url.EndsWith('/')) url += "/";
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri : null;
    }

    public async Task<string> DefaultVoiceAsync() => await settings.GetAsync(DefaultVoiceKey) ?? Options.Tts.DefaultVoice;

    public async Task<HashSet<string>> HiddenVoicesAsync() =>
        (await settings.GetAsync(HiddenVoicesKey) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();

    public Task SetHiddenVoicesAsync(IEnumerable<string> ids) =>
        settings.SetAsync(HiddenVoicesKey, string.Join(',', ids.Distinct()) is { Length: > 0 } v ? v : null);

    /// <summary>What readers see: only the voices the admin left on. <paramref name="all"/> includes hidden ones (admin page).</summary>
    public async Task<NarrationStatus> StatusAsync(bool fresh = false, CancellationToken ct = default, bool all = false)
    {
        var url = await KokoroUrlAsync();
        if (url is null) return new NarrationStatus(false, null, []);
        var key = "kokoro-voices:" + url;
        if (fresh) cache.Remove(key);
        try
        {
            var voices = await cache.GetOrCreateAsync(key, async e =>
            {
                e.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                return await kokoro.VoicesAsync(url, timeout.Token);
            });
            var hidden = await HiddenVoicesAsync();
            var every = voices!.Select(Describe).OrderBy(v => v.Language).ThenBy(v => v.Name).ToList();
            var list = all ? every : every.Where(v => !hidden.Contains(v.Id)).ToList();
            var preferred = await DefaultVoiceAsync();
            var shown = every.Where(v => !hidden.Contains(v.Id)).ToList();
            var def = shown.Any(v => v.Id == preferred) ? preferred : shown.FirstOrDefault()?.Id;
            var problem = every.Count == 0 ? "The Kokoro server has no voices." : shown.Count == 0 ? "Every voice is turned off on the admin page." : null;
            return new NarrationStatus(list.Count > 0, def, list, problem, all ? hidden.ToList() : null);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException)
        {
            log.LogWarning(e, "Kokoro at {Url} is not reachable", url);
            return new NarrationStatus(false, null, [], $"Can't reach Kokoro at {url}.");
        }
    }

    /// <summary>The cached audio file for this text and voice, generating it first if needed.</summary>
    public async Task<string> SpeechFileAsync(string text, string voice, CancellationToken ct)
    {
        var url = await KokoroUrlAsync() ?? throw new InvalidOperationException("Server narration is off.");
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"kokoro|{voice}|{text}")));
        var path = Path.Combine(CacheDir, hash[..2], hash + ".mp3");
        if (File.Exists(path))
        {
            try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (IOException) { }
            return path;
        }

        // Two readers asking for the same paragraph share one Kokoro request.
        // The limits are read here because the clip can outlive the request (and its database connection).
        var atOnce = await settings.NumberAsync(NumberSetting.TtsConcurrent);
        var cacheMb = await settings.NumberAsync(NumberSetting.TtsCacheMb);
        var job = InFlight.GetOrAdd(path, _ => new Lazy<Task<string>>(() => GenerateAsync(url, text, voice, path, atOnce, cacheMb)));
        try { return await job.Value.WaitAsync(ct); }
        finally { if (job.Value.IsCompleted) InFlight.TryRemove(path, out _); }
    }

    private async Task<string> GenerateAsync(Uri url, string text, string voice, string path, int atOnce, int cacheMb)
    {
        await Gate.EnterAsync(atOnce);
        try
        {
            if (File.Exists(path)) return path;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var audio = await kokoro.SpeakAsync(url, text, voice, timeout.Token);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            await File.WriteAllBytesAsync(temp, audio);
            File.Move(temp, path, overwrite: true);
            if (Interlocked.Increment(ref _writes) % 50 == 0) _ = Task.Run(() => Prune(cacheMb));
            return path;
        }
        finally { Gate.Exit(); }
    }

    /// <summary>Removes the least recently played audio once the cache is over its size.</summary>
    public void Prune(int limitMb)
    {
        try
        {
            var dir = new DirectoryInfo(CacheDir);
            if (!dir.Exists) return;
            var files = dir.EnumerateFiles("*.mp3", SearchOption.AllDirectories).OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            long limit = limitMb * 1024L * 1024L, total = 0;
            foreach (var f in files)
            {
                total += f.Length;
                if (total > limit) f.Delete();
            }
        }
        catch (Exception e) { log.LogWarning(e, "Could not prune the narration cache"); }
    }

    public (int Files, long Bytes) CacheSize()
    {
        var dir = new DirectoryInfo(CacheDir);
        if (!dir.Exists) return (0, 0);
        var files = dir.EnumerateFiles("*.mp3", SearchOption.AllDirectories).ToList();
        return (files.Count, files.Sum(f => f.Length));
    }

    public void ClearCache()
    {
        if (Directory.Exists(CacheDir)) Directory.Delete(CacheDir, recursive: true);
    }

    private static readonly Dictionary<char, string> Languages = new()
    {
        ['a'] = "English (US)", ['b'] = "English (UK)", ['e'] = "Spanish", ['f'] = "French", ['h'] = "Hindi",
        ['i'] = "Italian", ['j'] = "Japanese", ['p'] = "Portuguese (BR)", ['z'] = "Chinese (Mandarin)",
    };

    /// <summary>Kokoro voice ids look like "af_heart": language letter, gender letter, name.</summary>
    public static VoiceInfo Describe(string id)
    {
        var m = System.Text.RegularExpressions.Regex.Match(id, "^([a-z])([fm])_([a-z0-9_]+)$");
        if (!m.Success) return new VoiceInfo(id, id, "Other", null);
        var name = string.Join(' ', m.Groups[3].Value.Split('_', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
        return new VoiceInfo(id, name, Languages.GetValueOrDefault(m.Groups[1].Value[0], "Other"), m.Groups[2].Value == "f" ? "female" : "male");
    }
}
