using Folio.Web.Domain;
using Folio.Web.Services.Kindle;

namespace Folio.Web.Services;

public record BookMetadata
{
    public required string Title { get; init; }
    public string? Authors { get; init; }
    public string? Description { get; init; }
    public string? Publisher { get; init; }
    public string? Language { get; init; }
    public string? Series { get; init; }
    public double? SeriesIndex { get; init; }
    public string? Isbn { get; init; }
    public int? PublishedYear { get; init; }
    public int? PageCount { get; init; }
    public byte[]? Cover { get; init; }
    public string? CoverContentType { get; init; }
}

/// <summary>A piece of a book's text for the search index: a chapter, or a page for PDFs.</summary>
public record TextSection(string Chapter, string Href, string Text);

public class InvalidBookException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Reads metadata and text from one file format.</summary>
public interface IFormatHandler
{
    BookFormat Format { get; }
    IReadOnlyList<string> Extensions { get; }
    string ContentType { get; }
    Task<BookMetadata> ReadMetadataAsync(string path, string fallbackTitle);
    IAsyncEnumerable<TextSection> ReadTextAsync(string path);
}

public class FormatRegistry(IEnumerable<IFormatHandler> handlers)
{
    private readonly List<IFormatHandler> _handlers = handlers.ToList();

    /// <summary>What reads a file with this name. Kindle books are turned into EPUBs first (see <see cref="KindleConverter"/>).</summary>
    public IFormatHandler? ForFileName(string fileName) =>
        KindleConverter.IsKindle(fileName) ? For(BookFormat.Epub) : _handlers.FirstOrDefault(h => h.Extensions.Any(e => fileName.EndsWith(e, StringComparison.OrdinalIgnoreCase)));

    public IFormatHandler For(BookFormat format) => _handlers.First(h => h.Format == format);

    public string SupportedList => string.Join(", ", _handlers.SelectMany(h => h.Extensions).Concat(KindleConverter.Extensions.Reverse()));
}

internal static class Text
{
    public static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    public static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max];

    private static readonly System.Text.RegularExpressions.Regex Tags = new("<[^>]+>", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex HeadOrScript = new("<(head|script|style)[^>]*>.*?</\\1>",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private static readonly System.Text.RegularExpressions.Regex Spaces = new("\\s+", System.Text.RegularExpressions.RegexOptions.Compiled);

    public static string? StripTags(string? html)
    {
        if (html is null) return null;
        html = HeadOrScript.Replace(html, " ");
        html = Tags.Replace(html, " ");
        return Spaces.Replace(System.Net.WebUtility.HtmlDecode(html), " ").Trim();
    }

    public static int? Year(string? date) =>
        date is { Length: >= 4 } && int.TryParse(date[..4], out var y) && y is > 0 and < 3000 ? y : null;

    public static double? Number(string? s) =>
        double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;

    /// <summary>Sort key that ignores a leading article.</summary>
    public static string SortTitle(string title)
    {
        foreach (var article in new[] { "The ", "A ", "An " })
            if (title.StartsWith(article, StringComparison.OrdinalIgnoreCase) && title.Length > article.Length)
                return title[article.Length..];
        return title;
    }
}
