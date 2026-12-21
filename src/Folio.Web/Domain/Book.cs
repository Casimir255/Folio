namespace Folio.Web.Domain;

/// <summary>An ebook that belongs to one user's library.</summary>
public class Book
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string OwnerId { get; set; }

    public required string Title { get; set; }
    public string? Authors { get; set; }
    public string? Description { get; set; }
    public string? Publisher { get; set; }
    public string? Language { get; set; }

    /// <summary>Original file name as uploaded.</summary>
    public required string FileName { get; set; }
    public long FileSize { get; set; }

    /// <summary>SHA-256 of the file, used to skip duplicate uploads.</summary>
    public required string Sha256 { get; set; }

    /// <summary>Content type of the stored cover image, or null when the book has no cover.</summary>
    public string? CoverContentType { get; set; }

    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<ReadingProgress> Progress { get; set; } = [];
}
