using System.Security.Cryptography;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Services.Kindle;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Services;

public enum ImportStatus { Added, Duplicate, Rejected }

public record ImportResult(string FileName, ImportStatus Status, Guid? BookId = null, string? Title = null, string? Error = null);

/// <summary>Validates an uploaded book, reads its metadata, stores it and adds it to the user's library.</summary>
public class BookImportService(
    ApplicationDbContext db,
    BookStorage storage,
    FormatRegistry formats,
    JobQueue jobs,
    ServerSettings settings,
    StorageLimits limits,
    ILogger<BookImportService> logger)
{
    public async Task<ImportResult> ImportAsync(string userId, Stream content, string fileName, CancellationToken ct = default)
    {
        fileName = Path.GetFileName(fileName);
        var handler = formats.ForFileName(fileName);
        if (handler is null)
            return new(fileName, ImportStatus.Rejected, Error: $"Unsupported file type. Folio reads {formats.SupportedList}.");

        var maxMb = await settings.NumberAsync(NumberSetting.MaxUploadMb);
        var maxBytes = maxMb * 1024L * 1024L;
        var temp = Path.Combine(Path.GetTempPath(), $"folio-{Guid.NewGuid():N}.tmp");
        var epub = temp + ".epub";
        try
        {
            string hash;
            long size;
            await using (var file = File.Create(temp))
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[81920];
                int read;
                size = 0;
                while ((read = await content.ReadAsync(buffer, ct)) > 0)
                {
                    size += read;
                    if (size > maxBytes)
                        return new(fileName, ImportStatus.Rejected, Error: $"File is larger than {maxMb} MB.");
                    sha.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                }
                hash = Convert.ToHexStringLower(sha.GetHashAndReset());
            }

            var existing = await db.Books.Where(b => b.OwnerId == userId && b.Sha256 == hash)
                .Select(b => new { b.Id, b.Title }).FirstOrDefaultAsync(ct);
            if (existing is not null)
                return new(fileName, ImportStatus.Duplicate, existing.Id, existing.Title, "Already in your library.");

            BookMetadata meta;
            var kindle = KindleConverter.IsKindle(fileName);
            try
            {
                // The EPUB is what Folio keeps. The hash stays the Kindle file's, so adding it again is noticed.
                if (kindle)
                {
                    await KindleConverter.ConvertAsync(temp, epub, ct);
                    size = new FileInfo(epub).Length;
                }
                if (await limits.RefuseAsync(userId, size, ct) is { } full)
                    return new(fileName, ImportStatus.Rejected, Error: full);
                meta = await handler.ReadMetadataAsync(kindle ? epub : temp, Path.GetFileNameWithoutExtension(fileName));
            }
            catch (InvalidBookException ex)
            {
                logger.LogInformation(ex.InnerException, "Rejected {File}", fileName);
                return new(fileName, ImportStatus.Rejected, Error: ex.Message);
            }

            var book = NewBook(userId, handler.Format, meta, fileName, size, hash);
            await storage.SaveBookAsync(book.Id, book.Format, kindle ? epub : temp, ct);
            if (meta.Cover is not null)
                await storage.SaveCoverAsync(book.Id, meta.Cover, ct);

            db.Books.Add(book);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch
            {
                storage.Delete(book.Id);
                throw;
            }

            // Search indexing (and AI summaries, if on) happen in the background so uploads stay quick.
            await jobs.EnqueueAsync(JobKinds.Index, book.Id);

            return new(fileName, ImportStatus.Added, book.Id, book.Title);
        }
        finally
        {
            File.Delete(temp);
            File.Delete(epub);
        }
    }

    /// <summary>The name a book is downloaded under. A Kindle book comes out as the EPUB it was turned into.</summary>
    public static string StoredName(string fileName) =>
        KindleConverter.IsKindle(fileName) ? Text.Truncate(Path.GetFileNameWithoutExtension(fileName), 255) + ".epub" : Text.Truncate(fileName, 260)!;

    public static Book NewBook(string userId, BookFormat format, BookMetadata meta, string fileName, long size, string hash) => new()
    {
        OwnerId = userId,
        Format = format,
        Title = meta.Title,
        SortTitle = Text.SortTitle(meta.Title),
        Series = meta.Series,
        SeriesIndex = meta.SeriesIndex,
        Isbn = meta.Isbn,
        PublishedYear = meta.PublishedYear,
        PageCount = meta.PageCount,
        Authors = meta.Authors,
        Description = meta.Description,
        Publisher = meta.Publisher,
        Language = meta.Language,
        FileName = StoredName(fileName),
        FileSize = size,
        Sha256 = hash,
        CoverContentType = meta.Cover is null ? null : meta.CoverContentType ?? "image/jpeg",
    };
}
