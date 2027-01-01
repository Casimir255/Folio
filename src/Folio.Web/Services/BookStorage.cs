using Folio.Web.Domain;
using Folio.Web.Services.Kindle;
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
        Directory.CreateDirectory(Path.Combine(_covers, "thumbs"));
    }

    /// <summary>
    /// The file to read a book from: in Folio's own storage, or in the library folder it was found in. A Kindle book in a
    /// library folder is read from the EPUB that Folio made of it, which is in its own storage.
    /// </summary>
    public string BookPath(Book book) => book.LinkedPath is { } linked && !KindleConverter.IsKindle(linked) ? linked : OwnPath(book.Id, book.Format);

    /// <summary>The file the book came from, when that is in a library folder; otherwise the one Folio stores.</summary>
    public string SourcePath(Book book) => book.LinkedPath ?? OwnPath(book.Id, book.Format);

    public string OwnPath(Guid id, BookFormat format) =>
        Path.Combine(_books, $"{id:N}.{format.ToString().ToLowerInvariant()}");

    public string CoverPath(Guid id) => Path.Combine(_covers, $"{id:N}");

    /// <summary>Where the small cover made from the cover is kept (see <see cref="CoverThumbs"/>).</summary>
    public string ThumbPath(Guid id) => Path.Combine(_covers, "thumbs", $"{id:N}.jpg");

    public Task SaveBookAsync(Guid id, BookFormat format, string tempFile, CancellationToken ct) =>
        Task.Run(() => File.Move(tempFile, OwnPath(id, format), overwrite: true), ct);

    public async Task SaveCoverAsync(Guid id, byte[] bytes, CancellationToken ct)
    {
        await File.WriteAllBytesAsync(CoverPath(id), bytes, ct);
        File.Delete(ThumbPath(id)); // made again from the new cover when next asked for
    }

    /// <summary>Removes what Folio stored for a book. A file in a library folder is never touched.</summary>
    public void Delete(Guid id)
    {
        foreach (var format in Enum.GetValues<BookFormat>())
            File.Delete(OwnPath(id, format));
        File.Delete(CoverPath(id));
        File.Delete(ThumbPath(id));
    }
}
