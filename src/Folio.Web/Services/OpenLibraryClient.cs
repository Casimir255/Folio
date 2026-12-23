using System.Text.Json;
using System.Text.RegularExpressions;

namespace Folio.Web.Services;

public record MetadataCandidate(
    string Key, string Title, string? Authors, int? Year, string? Isbn, long? CoverId,
    string? Publisher, int? Pages, IReadOnlyList<string> Subjects)
{
    public string? CoverUrl => CoverId is { } id ? $"https://covers.openlibrary.org/b/id/{id}-M.jpg" : null;
}

/// <summary>One book of a series, as Open Library lists it.</summary>
public record SeriesWork(double Position, string Title, string Key, int? Year, long? CoverId);

/// <summary>Looks up book details and covers on Open Library (free, no key needed).</summary>
public partial class OpenLibraryClient(HttpClient http, ILogger<OpenLibraryClient> logger)
{
    public async Task<List<MetadataCandidate>> SearchAsync(string? title, string? author, string? isbn, CancellationToken ct)
    {
        var query = new List<string> { "limit=8", "fields=key,title,author_name,first_publish_year,isbn,cover_i,publisher,subject,number_of_pages_median" };
        var cleanIsbn = new string((isbn ?? "").Where(c => char.IsDigit(c) || c == 'X').ToArray());
        if (cleanIsbn.Length is 10 or 13)
            query.Add("isbn=" + cleanIsbn);
        else
        {
            if (!string.IsNullOrWhiteSpace(title)) query.Add("title=" + Uri.EscapeDataString(title.Trim()));
            if (!string.IsNullOrWhiteSpace(author)) query.Add("author=" + Uri.EscapeDataString(author.Split(',')[0].Trim()));
        }
        if (query.Count == 2) return [];

        using var res = await http.GetAsync("search.json?" + string.Join('&', query), ct);
        res.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);

        var list = new List<MetadataCandidate>();
        foreach (var d in doc.RootElement.GetProperty("docs").EnumerateArray())
        {
            list.Add(new MetadataCandidate(
                Key: Str(d, "key") ?? "",
                Title: Str(d, "title") ?? "",
                Authors: Arr(d, "author_name") is { Count: > 0 } a ? string.Join(", ", a.Take(4)) : null,
                Year: Int(d, "first_publish_year"),
                Isbn: Arr(d, "isbn").FirstOrDefault(i => i.Length == 13) ?? Arr(d, "isbn").FirstOrDefault(),
                CoverId: d.TryGetProperty("cover_i", out var c) && c.TryGetInt64(out var cid) ? cid : null,
                Publisher: Arr(d, "publisher").FirstOrDefault(),
                Pages: Int(d, "number_of_pages_median"),
                Subjects: Arr(d, "subject").Take(8).ToList()));
        }
        return list;
    }

    /// <summary>The numbered books of a series, in order. Empty when Open Library doesn't have the series.</summary>
    public async Task<List<SeriesWork>> SeriesAsync(string series, string? author, CancellationToken ct)
    {
        // A phrase search; quotes and backslashes would end the phrase early.
        static string Phrase(string s) => '"' + s.Replace('"', ' ').Replace('\\', ' ').Trim() + '"';
        var q = "series_name:" + Phrase(series) + (string.IsNullOrWhiteSpace(author) ? "" : " author_name:" + Phrase(author));
        using var res = await http.GetAsync("search.json?limit=100&fields=key,title,first_publish_year,cover_i,series_name,series_position&q=" + Uri.EscapeDataString(q), ct);
        res.EnsureSuccessStatusCode();
        using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);

        // The search also finds longer names that hold these words, and a book can be in several series:
        // names and positions are two lists in the same order.
        var wanted = SeriesNameKey(series);
        var list = new List<SeriesWork>();
        foreach (var d in doc.RootElement.GetProperty("docs").EnumerateArray())
        {
            var (names, positions) = (Arr(d, "series_name"), Arr(d, "series_position"));
            var i = names.FindIndex(n => SeriesNameKey(n) == wanted);
            if (i < 0 || i >= positions.Count || Text.Number(positions[i]) is not { } position || position is < 0 or > 10_000) continue;
            if (Str(d, "title") is not { } title || Str(d, "key") is not { } key || !WorkKey().IsMatch(key)) continue;
            list.Add(new SeriesWork(position, title, key, Int(d, "first_publish_year"),
                d.TryGetProperty("cover_i", out var c) && c.TryGetInt64(out var cid) ? cid : null));
        }
        // The same book is sometimes listed twice: keep the one with a cover.
        return list.GroupBy(w => w.Position).Select(g => g.OrderBy(w => w.CoverId is null).First()).OrderBy(w => w.Position).ToList();
    }

    /// <summary>"The Expanse", "Expanse" and "The Expanse series" are the same series.</summary>
    private static string SeriesNameKey(string name)
    {
        var words = new string(name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (words.Count > 1 && words[0] is ("the" or "a" or "an")) words.RemoveAt(0);
        if (words.Count > 1 && words[^1] is ("series" or "trilogy" or "saga")) words.RemoveAt(words.Count - 1);
        return string.Join(' ', words);
    }

    /// <summary>The work's description, or null. The key must look like /works/OL123W.</summary>
    public async Task<string?> DescriptionAsync(string workKey, CancellationToken ct)
    {
        if (!WorkKey().IsMatch(workKey)) return null;
        try
        {
            using var res = await http.GetAsync(workKey.TrimStart('/') + ".json", ct);
            if (!res.IsSuccessStatusCode) return null;
            using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("description", out var d)) return null;
            return d.ValueKind == JsonValueKind.String ? d.GetString()
                : d.TryGetProperty("value", out var v) ? v.GetString() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            logger.LogInformation(ex, "No description for {Key}", workKey);
            return null;
        }
    }

    /// <summary>Downloads a large cover by Open Library cover id.</summary>
    public async Task<byte[]?> CoverAsync(long coverId, CancellationToken ct)
    {
        using var res = await http.GetAsync($"https://covers.openlibrary.org/b/id/{coverId}-L.jpg?default=false", ct);
        if (!res.IsSuccessStatusCode) return null;
        var bytes = await res.Content.ReadAsByteArrayAsync(ct);
        return bytes.Length is > 1000 and < 10_000_000 ? bytes : null;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? Int(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? i : null;

    private static List<string> Arr(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : [];

    [GeneratedRegex("^/works/OL\\d+W$")]
    private static partial Regex WorkKey();
}
