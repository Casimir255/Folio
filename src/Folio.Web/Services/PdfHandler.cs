using System.Runtime.CompilerServices;
using Folio.Web.Domain;
using UglyToad.PdfPig;

namespace Folio.Web.Services;

public class PdfHandler : IFormatHandler
{
    public BookFormat Format => BookFormat.Pdf;
    public IReadOnlyList<string> Extensions { get; } = [".pdf"];
    public string ContentType => "application/pdf";

    private static PdfDocument Open(string path)
    {
        try
        {
            return PdfDocument.Open(path);
        }
        catch (Exception ex)
        {
            throw new InvalidBookException("This file is not a readable PDF (it may be damaged or password-protected).", ex);
        }
    }

    public Task<BookMetadata> ReadMetadataAsync(string path, string fallbackTitle)
    {
        using var doc = Open(path);
        var info = doc.Information;
        // Covers are drawn from page 1 by the browser the first time the book is shown.
        return Task.FromResult(new BookMetadata
        {
            Title = Text.Truncate(Text.Clean(info.Title), 500) ?? fallbackTitle,
            Authors = Text.Truncate(Text.Clean(info.Author), 500),
            Description = Text.Truncate(Text.Clean(info.Subject), 8000),
            PublishedYear = Text.Year(info.CreationDate?.TrimStart('D', ':')),
            PageCount = doc.NumberOfPages,
        });
    }

    public async IAsyncEnumerable<TextSection> ReadTextAsync(string path)
    {
        await Task.Yield();
        using var doc = Open(path);
        for (var i = 1; i <= doc.NumberOfPages; i++)
        {
            string text;
            try { text = doc.GetPage(i).Text; }
            catch { continue; }
            if (!string.IsNullOrWhiteSpace(text))
                yield return new TextSection($"Page {i}", $"page:{i}", text);
        }
    }
}
