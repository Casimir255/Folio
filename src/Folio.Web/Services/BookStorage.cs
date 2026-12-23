using Folio.Web.Domain;
using Microsoft.Extensions.Options;

namespace Folio.Web.Services;

/// <summary>Stores book files and covers on the local disk under the data folder.</summary>
public class BookStorage
{
    private readonly string _books;
    private readonly string _covers;

    public BookStorage(IOptions<FolioOptions> options)
    {
        var root = Path.GetFullPath(options.Value.DataPath);
        _books = Path.Combine(root, "books");
        _covers = Path.Combine(root, "covers");
        Directory.CreateDirectory(_books);
        Directory.CreateDirectory(_covers);
    }

    /// <summary>Where a book's file is: in Folio's own storage, or in the library folder it was found in.</summary>
    public string BookPath(Book book) => book.LinkedPath ?? OwnPath(book.Id, book.Format);

    private string OwnPath(Guid id, BookFormat format) =>
        Path.Combine(_books, $"{id:N}.{format.ToString().ToLowerInvariant()}");

    public string CoverPath(Guid id) => Path.Combine(_covers, $"{id:N}");

    public Task SaveBookAsync(Guid id, BookFormat format, string tempFile, CancellationToken ct) =>
        Task.Run(() => File.Move(tempFile, OwnPath(id, format), overwrite: true), ct);

    public Task SaveCoverAsync(Guid id, byte[] bytes, CancellationToken ct) =>
        File.WriteAllBytesAsync(CoverPath(id), bytes, ct);

    /// <summary>Removes what Folio stored for a book. A file in a library folder is never touched.</summary>
    public void Delete(Guid id)
    {
        foreach (var format in Enum.GetValues<BookFormat>())
            File.Delete(OwnPath(id, format));
        File.Delete(CoverPath(id));
    }
}
