using System.Security.Cryptography;
using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Folio.Web.Services;

public enum ImportStatus { Added, Duplicate, Rejected }

public record ImportResult(string FileName, ImportStatus Status, Guid? BookId = null, string? Title = null, string? Error = null);

/// <summary>Validates an uploaded EPUB, reads its metadata, stores it and adds it to the user's library.</summary>
public class BookImportService(
    ApplicationDbContext db,
    BookStorage storage,
    EpubMetadataReader reader,
    IOptions<FolioOptions> options,
    ILogger<BookImportService> logger)
{
    public async Task<ImportResult> ImportAsync(string userId, Stream content, string fileName, CancellationToken ct = default)
    {
        fileName = Path.GetFileName(fileName);
        if (!fileName.EndsWith(".epub", StringComparison.OrdinalIgnoreCase))
            return new(fileName, ImportStatus.Rejected, Error: "Only .epub files are supported for now.");

        var maxBytes = (long)options.Value.MaxUploadMb * 1024 * 1024;
        var temp = Path.Combine(Path.GetTempPath(), $"folio-{Guid.NewGuid():N}.epub");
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
                        return new(fileName, ImportStatus.Rejected, Error: $"File is larger than {options.Value.MaxUploadMb} MB.");
                    sha.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                }
                hash = Convert.ToHexStringLower(sha.GetHashAndReset());
            }

            var existing = await db.Books.Where(b => b.OwnerId == userId && b.Sha256 == hash)
                .Select(b => new { b.Id, b.Title }).FirstOrDefaultAsync(ct);
            if (existing is not null)
                return new(fileName, ImportStatus.Duplicate, existing.Id, existing.Title, "Already in your library.");

            EpubMetadata meta;
            try
            {
                meta = await reader.ReadAsync(temp, Path.GetFileNameWithoutExtension(fileName));
            }
            catch (InvalidEpubException ex)
            {
                logger.LogInformation(ex.InnerException, "Rejected {File}", fileName);
                return new(fileName, ImportStatus.Rejected, Error: ex.Message);
            }

            var book = new Book
            {
                OwnerId = userId,
                Title = meta.Title,
                Authors = meta.Authors,
                Description = meta.Description,
                Publisher = meta.Publisher,
                Language = meta.Language,
                FileName = fileName,
                FileSize = size,
                Sha256 = hash,
                CoverContentType = meta.Cover is null ? null : meta.CoverContentType ?? "image/jpeg",
            };

            await storage.SaveBookAsync(book.Id, temp, ct);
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

            return new(fileName, ImportStatus.Added, book.Id, book.Title);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
