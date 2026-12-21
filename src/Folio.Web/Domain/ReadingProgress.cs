namespace Folio.Web.Domain;

/// <summary>Where a user is in a book. One row per user and book.</summary>
public class ReadingProgress
{
    public required string UserId { get; set; }
    public Guid BookId { get; set; }
    public Book? Book { get; set; }

    /// <summary>EPUB CFI of the current reading position.</summary>
    public string? Location { get; set; }

    /// <summary>0 to 1.</summary>
    public double Percent { get; set; }

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>When the reader first reached the end. Used for reading stats.</summary>
    public DateTimeOffset? FinishedAt { get; set; }
}
