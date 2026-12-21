namespace Folio.Web.Domain;

/// <summary>A user-made bookshelf: a named, ordered collection of books.</summary>
public class Shelf
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string OwnerId { get; set; }
    public required string Name { get; set; }
    public string? Description { get; set; }

    /// <summary>Look of the shelf: oak, walnut, cherry, white, black.</summary>
    public string Wood { get; set; } = "oak";

    public ShelfSort Sort { get; set; } = ShelfSort.Manual;

    /// <summary>Decoration on the shelf: auto (follows the season), none, lights, plants, autumn, snow, flowers, candles.</summary>
    public string Decor { get; set; } = "auto";

    /// <summary>Order of the shelf on the shelves page.</summary>
    public int Position { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public List<ShelfBook> Books { get; set; } = [];
}

public enum ShelfSort { Manual, Title, Author, Series, Added, Recent, Progress, Rating }

public class ShelfBook
{
    public Guid ShelfId { get; set; }
    public Shelf? Shelf { get; set; }
    public Guid BookId { get; set; }
    public Book? Book { get; set; }
    public int Position { get; set; }
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;
}
