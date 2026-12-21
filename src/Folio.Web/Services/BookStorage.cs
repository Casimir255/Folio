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

    public string BookPath(Guid id) => Path.Combine(_books, $"{id:N}.epub");
    public string CoverPath(Guid id) => Path.Combine(_covers, $"{id:N}");

    public async Task SaveBookAsync(Guid id, string tempFile, CancellationToken ct)
    {
        await Task.Run(() => File.Move(tempFile, BookPath(id), overwrite: true), ct);
    }

    public Task SaveCoverAsync(Guid id, byte[] bytes, CancellationToken ct) =>
        File.WriteAllBytesAsync(CoverPath(id), bytes, ct);

    public void Delete(Guid id)
    {
        File.Delete(BookPath(id));
        File.Delete(CoverPath(id));
    }
}
