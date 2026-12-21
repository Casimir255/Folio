using VersOne.Epub;
using VersOne.Epub.Options;

namespace Folio.Web.Services;

public record EpubMetadata(
    string Title,
    string? Authors,
    string? Description,
    string? Publisher,
    string? Language,
    byte[]? Cover,
    string? CoverContentType);

public class InvalidEpubException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Reads title, authors, description and cover from an EPUB file.</summary>
public class EpubMetadataReader
{
    private const int MaxCoverBytes = 10 * 1024 * 1024;

    public async Task<EpubMetadata> ReadAsync(string path, string fallbackTitle)
    {
        EpubBookRef book;
        try
        {
            book = await EpubReader.OpenBookAsync(path, new EpubReaderOptions(EpubReaderOptionsPreset.RELAXED))
                ?? throw new InvalidEpubException("This file is not a readable EPUB.");
        }
        catch (Exception ex) when (ex is not InvalidEpubException)
        {
            throw new InvalidEpubException("This file is not a readable EPUB.", ex);
        }

        using (book)
        {
            var metadata = book.Schema.Package.Metadata;

            var title = Clean(book.Title);
            var authors = book.AuthorList.Select(Clean).Where(a => a is not null).Distinct().ToList();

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

            return new EpubMetadata(
                Title: Truncate(title, 500) ?? fallbackTitle,
                Authors: Truncate(authors.Count > 0 ? string.Join(", ", authors) : null, 500),
                Description: Truncate(StripTags(Clean(book.Description)), 8000),
                Publisher: Truncate(Clean(metadata.Publishers.FirstOrDefault()?.Publisher), 300),
                Language: Truncate(Clean(metadata.Languages.FirstOrDefault()?.Language), 20),
                Cover: cover,
                CoverContentType: coverType);
        }
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max];

    private static string? StripTags(string? html) =>
        html is null ? null : System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", " ")).Trim();
}
