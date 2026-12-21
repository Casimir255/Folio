namespace Folio.Web.Domain;

public enum AnnotationKind { Highlight, Note, Bookmark }

/// <summary>A highlight, note or bookmark a user made in a book.</summary>
public class Annotation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string UserId { get; set; }
    public Guid BookId { get; set; }
    public Book? Book { get; set; }

    public AnnotationKind Kind { get; set; }

    /// <summary>EPUB CFI (a range for highlights, a point for bookmarks), or "page:N" for PDFs and comics.</summary>
    public required string Location { get; set; }

    /// <summary>The highlighted text, or a short excerpt at a bookmark.</summary>
    public string? Quote { get; set; }
    public string? Note { get; set; }
    /// <summary>yellow, green, blue, pink or purple.</summary>
    public string Color { get; set; } = "yellow";
    public string? Chapter { get; set; }
    public double Percent { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
