namespace Folio.Web.Domain;

/// <summary>An ebook that belongs to one user's library.</summary>
public class Book
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string OwnerId { get; set; }

    public BookFormat Format { get; set; } = BookFormat.Epub;

    public required string Title { get; set; }
    /// <summary>Title used for sorting, e.g. "Hobbit, The" is sorted as "Hobbit".</summary>
    public string? SortTitle { get; set; }
    public string? Authors { get; set; }
    public string? Description { get; set; }
    public string? Publisher { get; set; }
    public string? Language { get; set; }
    public string? Series { get; set; }
    public double? SeriesIndex { get; set; }
    public string? Isbn { get; set; }
    public int? PublishedYear { get; set; }
    /// <summary>0 to 5 stars, null when not rated.</summary>
    public int? Rating { get; set; }
    /// <summary>Number of pages for PDFs and comics; an estimate for EPUBs.</summary>
    public int? PageCount { get; set; }

    /// <summary>When the book's text was added to the full-text search index.</summary>
    public DateTimeOffset? IndexedAt { get; set; }

    /// <summary>Original file name as uploaded.</summary>
    public required string FileName { get; set; }
    public long FileSize { get; set; }
    /// <summary>The full path of the file when the book is read from a library folder; null when Folio stores it.</summary>
    public string? LinkedPath { get; set; }

    /// <summary>SHA-256 of the file, used to skip duplicate uploads.</summary>
    public required string Sha256 { get; set; }

    /// <summary>Content type of the stored cover image, or null when the book has no cover.</summary>
    public string? CoverContentType { get; set; }

    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>When true, everyone on this server can read the book. Progress, notes and shelves stay private.</summary>
    public bool Shared { get; set; }

    public List<ReadingProgress> Progress { get; set; } = [];
    public List<BookTag> Tags { get; set; } = [];
    public List<ShelfBook> Shelves { get; set; } = [];
    public List<Annotation> Annotations { get; set; } = [];
}

public enum BookFormat { Epub, Pdf, Cbz }

/// <summary>A suggested tag the owner said no to, so it isn't suggested for that book again.</summary>
public class DismissedTag
{
    public Guid BookId { get; set; }
    public Book? Book { get; set; }
    public required string Name { get; set; }
}

public class BookTag
{
    public Guid BookId { get; set; }
    public Book? Book { get; set; }
    public required string Name { get; set; }
}
