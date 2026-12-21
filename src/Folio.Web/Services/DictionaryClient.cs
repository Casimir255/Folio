using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;

namespace Folio.Web.Services;

public record Definition(string Text, string? Example);
public record Meaning(string PartOfSpeech, IReadOnlyList<Definition> Definitions);
public record DictionaryEntry(string Word, string? Phonetic, string? AudioUrl, IReadOnlyList<Meaning> Meanings);

/// <summary>English definitions from the Free Dictionary API, cached in memory.</summary>
public partial class DictionaryClient(HttpClient http, IMemoryCache cache, ILogger<DictionaryClient> logger)
{
    public static bool IsValidWord(string word) => WordPattern().IsMatch(word);

    /// <summary>The entry, or null when the word isn't found.</summary>
    public async Task<DictionaryEntry?> LookupAsync(string word, CancellationToken ct)
    {
        word = word.Trim().ToLowerInvariant();
        if (!IsValidWord(word)) return null;
        if (cache.TryGetValue("dict:" + word, out DictionaryEntry? cached)) return cached;

        using var res = await http.GetAsync("api/v2/entries/en/" + Uri.EscapeDataString(word), ct);
        DictionaryEntry? entry = null;
        if (res.IsSuccessStatusCode)
        {
            using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            entry = Parse(word, doc.RootElement);
        }
        else if (res.StatusCode != System.Net.HttpStatusCode.NotFound)
        {
            logger.LogInformation("Dictionary answered {Status} for {Word}", res.StatusCode, word);
            res.EnsureSuccessStatusCode();
        }

        cache.Set("dict:" + word, entry, TimeSpan.FromDays(1));
        return entry;
    }

    public static DictionaryEntry? Parse(string word, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array) return null;
        string? phonetic = null, audio = null;
        var meanings = new Dictionary<string, List<Definition>>();
        foreach (var e in root.EnumerateArray())
        {
            phonetic ??= e.TryGetProperty("phonetic", out var p) ? p.GetString() : null;
            if (e.TryGetProperty("phonetics", out var ps))
                foreach (var ph in ps.EnumerateArray())
                {
                    phonetic ??= ph.TryGetProperty("text", out var t) ? t.GetString() : null;
                    var a = ph.TryGetProperty("audio", out var au) ? au.GetString() : null;
                    if (audio is null && a is { Length: > 0 } && a.StartsWith("https://")) audio = a;
                }
            if (!e.TryGetProperty("meanings", out var ms)) continue;
            foreach (var m in ms.EnumerateArray())
            {
                var pos = m.TryGetProperty("partOfSpeech", out var pp) ? pp.GetString() ?? "" : "";
                if (!meanings.TryGetValue(pos, out var list)) meanings[pos] = list = [];
                foreach (var d in m.GetProperty("definitions").EnumerateArray())
                {
                    if (list.Count >= 4) break;
                    list.Add(new Definition(d.GetProperty("definition").GetString() ?? "",
                        d.TryGetProperty("example", out var ex) ? ex.GetString() : null));
                }
            }
        }
        return meanings.Count == 0 ? null
            : new DictionaryEntry(word, phonetic, audio, meanings.Select(kv => new Meaning(kv.Key, kv.Value)).ToList());
    }

    [GeneratedRegex("^[\\p{L}][\\p{L}'\\-]{0,48}$")]
    private static partial Regex WordPattern();
}
