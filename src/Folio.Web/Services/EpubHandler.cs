using System.Runtime.CompilerServices;
using Folio.Web.Domain;
using VersOne.Epub;
using VersOne.Epub.Options;

namespace Folio.Web.Services;

public class EpubHandler : IFormatHandler
{
    private const int MaxCoverBytes = 10 * 1024 * 1024;
    private const int CharsPerPage = 1800;
    private static readonly EpubReaderOptions Options = new(EpubReaderOptionsPreset.RELAXED);

    public BookFormat Format => BookFormat.Epub;
    public IReadOnlyList<string> Extensions { get; } = [".epub"];
    public string ContentType => "application/epub+zip";

    private static async Task<EpubBookRef> OpenAsync(string path)
    {
        try
        {
            return await EpubReader.OpenBookAsync(path, Options) ?? throw new InvalidBookException("This file is not a readable EPUB.");
        }
        catch (Exception ex) when (ex is not InvalidBookException)
        {
            throw new InvalidBookException("This file is not a readable EPUB.", ex);
        }
    }

    public async Task<BookMetadata> ReadMetadataAsync(string path, string fallbackTitle)
    {
        using var book = await OpenAsync(path);
        var metadata = book.Schema.Package.Metadata;

        var authors = book.AuthorList.Select(Text.Clean).Where(a => a is not null).Distinct().ToList();

        // Series: EPUB 3 "belongs-to-collection", or Calibre's meta tags.
        string? series = null;
        double? seriesIndex = null;
        var collection = metadata.MetaItems.FirstOrDefault(m => m.Property == "belongs-to-collection");
        if (collection is not null)
        {
            series = Text.Clean(collection.Content);
            var position = metadata.MetaItems.FirstOrDefault(m => m.Property == "group-position" && m.Refines == "#" + collection.Id);
            seriesIndex = Text.Number(position?.Content);
        }
        series ??= Text.Clean(metadata.MetaItems.FirstOrDefault(m => m.Name == "calibre:series")?.Content);
        seriesIndex ??= Text.Number(metadata.MetaItems.FirstOrDefault(m => m.Name == "calibre:series_index")?.Content);

        var isbn = metadata.Identifiers
            .Select(i => new string((i.Identifier ?? "").Where(c => char.IsDigit(c) || c == 'X').ToArray()))
            .FirstOrDefault(i => i.Length is 10 or 13);

        byte[]? cover = null;
        string? coverType = null;
        try
        {
            var coverRef = book.Content.Cover;
            if (coverRef is not null)
            {
                var bytes = await coverRef.ReadContentAsBytesAsync();
                if (bytes.Length is > 0 and <= MaxCoverBytes)
                {
                    cover = bytes;
                    coverType = coverRef.ContentMimeType;
                }
            }
        }
        catch
        {
            // A broken cover should not stop the import.
        }

        long chars = 0;
        try
        {
            foreach (var item in book.GetReadingOrder())
                chars += (Text.StripTags(await item.ReadContentAsync()) ?? "").Length;
        }
        catch
        {
            chars = 0;
        }

        return new BookMetadata
        {
            Title = Text.Truncate(Text.Clean(book.Title), 500) ?? fallbackTitle,
            Authors = Text.Truncate(authors.Count > 0 ? string.Join(", ", authors) : null, 500),
            Description = Text.Truncate(Text.StripTags(Text.Clean(book.Description)), 8000),
            Publisher = Text.Truncate(Text.Clean(metadata.Publishers.FirstOrDefault()?.Publisher), 300),
            Language = Text.Truncate(Text.Clean(metadata.Languages.FirstOrDefault()?.Language), 20),
            Series = Text.Truncate(series, 300),
            SeriesIndex = seriesIndex,
            Isbn = isbn,
            PublishedYear = Text.Year(metadata.Dates.FirstOrDefault()?.Date),
            PageCount = chars > 0 ? (int)Math.Max(1, chars / CharsPerPage) : null,
            Cover = cover,
            CoverContentType = coverType,
        };
    }

    public async IAsyncEnumerable<TextSection> ReadTextAsync(string path)
    {
        using var book = await OpenAsync(path);
        var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var nav in Flatten(book.GetNavigation() ?? []))
            {
                var file = nav.Link?.ContentFilePath;
                if (file is not null && !titles.ContainsKey(file)) titles[file] = nav.Title;
            }
        }
        catch
        {
            // No usable table of contents.
        }

        var n = 0;
        foreach (var item in book.GetReadingOrder())
        {
            n++;
            string? text;
            try { text = Text.StripTags(await item.ReadContentAsync()); }
            catch { continue; }
            if (string.IsNullOrWhiteSpace(text)) continue;
            var chapter = titles.GetValueOrDefault(item.FilePath) ?? $"Section {n}";
            yield return new TextSection(chapter, item.Key, text);
        }
    }

    private static readonly System.Text.RegularExpressions.Regex BlockEnd = new(
        @"</(?:p|div|h[1-6]|li|blockquote|dd|dt|tr|section|aside)\s*>|<br\s*/?>|<hr[^>]*>",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Each chapter file's paragraphs as plain text, in reading order (for the listening AI).</summary>
    public static async IAsyncEnumerable<(string Href, string Chapter, List<string> Paragraphs)> ReadParagraphsAsync(string path)
    {
        using var book = await OpenAsync(path);
        var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var nav in Flatten(book.GetNavigation() ?? []))
                if (nav.Link?.ContentFilePath is { } file && !titles.ContainsKey(file)) titles[file] = nav.Title;
        }
        catch { }
        var n = 0;
        foreach (var item in book.GetReadingOrder())
        {
            n++;
            string html;
            try { html = await item.ReadContentAsync(); } catch { continue; }
            var body = html.IndexOf("<body", StringComparison.OrdinalIgnoreCase) is var at and >= 0 ? html[at..] : html;
            var paras = BlockEnd.Split(body).Select(Text.StripTags).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!).ToList();
            if (paras.Count == 0) continue;
            yield return (item.Key, titles.GetValueOrDefault(item.FilePath) ?? $"Section {n}", paras);
        }
    }

    private static IEnumerable<EpubNavigationItemRef> Flatten(IEnumerable<EpubNavigationItemRef> items) =>
        items.SelectMany(i => new[] { i }.Concat(Flatten(i.NestedItems)));
}
