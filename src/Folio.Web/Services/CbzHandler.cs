using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Folio.Web.Domain;

namespace Folio.Web.Services;

/// <summary>Comic book archives: a zip of page images, optionally with a ComicInfo.xml.</summary>
public partial class CbzHandler : IFormatHandler
{
    private static readonly string[] ImageExtensions = [".jpg", ".jpeg", ".png", ".webp", ".gif", ".avif"];

    public BookFormat Format => BookFormat.Cbz;
    public IReadOnlyList<string> Extensions { get; } = [".cbz"];
    public string ContentType => "application/vnd.comicbook+zip";

    public static string ImageContentType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".avif" => "image/avif",
        _ => "image/jpeg",
    };

    /// <summary>Page images in reading order (natural sort, so page2 comes before page10).</summary>
    public static List<ZipArchiveEntry> Pages(ZipArchive zip) =>
        zip.Entries
            .Where(e => e.Length > 0 && ImageExtensions.Contains(Path.GetExtension(e.FullName).ToLowerInvariant())
                        && !e.FullName.StartsWith("__MACOSX", StringComparison.Ordinal))
            .OrderBy(e => NaturalKey(e.FullName), StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static string NaturalKey(string s) => Digits().Replace(s, m => m.Value.PadLeft(10, '0'));

    [GeneratedRegex("\\d+")]
    private static partial Regex Digits();

    private static ZipArchive Open(string path)
    {
        try
        {
            return ZipFile.OpenRead(path);
        }
        catch (Exception ex)
        {
            throw new InvalidBookException("This file is not a readable CBZ comic.", ex);
        }
    }

    public async Task<BookMetadata> ReadMetadataAsync(string path, string fallbackTitle)
    {
        using var zip = Open(path);
        var pages = Pages(zip);
        if (pages.Count == 0) throw new InvalidBookException("This comic has no page images.");

        byte[]? cover = null;
        if (pages[0].Length <= 15 * 1024 * 1024)
        {
            await using var s = pages[0].Open();
            using var ms = new MemoryStream();
            await s.CopyToAsync(ms);
            cover = ms.ToArray();
        }

        XElement? info = null;
        var infoEntry = zip.Entries.FirstOrDefault(e => e.Name.Equals("ComicInfo.xml", StringComparison.OrdinalIgnoreCase));
        if (infoEntry is not null)
        {
            try
            {
                await using var s = infoEntry.Open();
                info = (await XDocument.LoadAsync(s, LoadOptions.None, CancellationToken.None)).Root;
            }
            catch
            {
                // Ignore a broken ComicInfo.xml.
            }
        }
        string? Field(string name) => Text.Clean(info?.Element(name)?.Value);

        var authors = new[] { Field("Writer"), Field("Penciller") }.Where(a => a is not null).Distinct();
        return new BookMetadata
        {
            Title = Text.Truncate(Field("Title") ?? Field("Series") ?? fallbackTitle, 500)!,
            Authors = Text.Truncate(string.Join(", ", authors) is { Length: > 0 } a ? a : null, 500),
            Description = Text.Truncate(Field("Summary"), 8000),
            Publisher = Text.Truncate(Field("Publisher"), 300),
            Language = Text.Truncate(Field("LanguageISO"), 20),
            Series = Text.Truncate(Field("Series"), 300),
            SeriesIndex = Text.Number(Field("Number")),
            PublishedYear = int.TryParse(Field("Year"), out var y) ? y : null,
            PageCount = pages.Count,
            Cover = cover,
            CoverContentType = cover is null ? null : ImageContentType(pages[0].FullName),
        };
    }

    public async IAsyncEnumerable<TextSection> ReadTextAsync(string path)
    {
        // Comics have no text to index.
        await Task.CompletedTask;
        yield break;
    }
}
