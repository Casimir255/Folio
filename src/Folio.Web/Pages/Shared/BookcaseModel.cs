using Folio.Web.Services;

namespace Folio.Web.Pages.Shared;

/// <summary>What the _Bookcase partial draws: books standing on wooden shelves. Plate: words for a brass plate on the top board.</summary>
public record BookcaseModel(IReadOnlyList<BookDto> Books, string Wood = "oak", Guid? ShelfId = null, bool Reorderable = false,
    bool Covers = false, string EmptyText = "This shelf is empty.", string Decor = "auto", string? Plate = null)
{
    /// <summary>Decorations a shelf can have. "auto" follows the season.</summary>
    public static readonly string[] Decors = ["auto", "none", "lights", "snow", "flowers", "plants", "autumn", "candles"];

    private static readonly string[] Palette =
    [
        "#7b2d26", "#1f4e5f", "#2f5233", "#5b3a6b", "#8a5a1f", "#22303f", "#6d2f45", "#3d5a80",
        "#495f2f", "#8c3b2c", "#2b4f4a", "#4a3b2a", "#5c4b8a", "#1d3557", "#7a4419", "#3a3f58",
    ];

    private static int Hash(Guid id) => Math.Abs(id.GetHashCode());

    public static string Color(BookDto b) => Palette[Hash(b.Id) % Palette.Length];

    /// <summary>Spine thickness in px, from the page count.</summary>
    public static int Width(BookDto b) => Math.Clamp(22 + (b.PageCount ?? 250) / 14, 26, 68);

    /// <summary>Spine height as a percentage of the shelf height.</summary>
    public static int Height(BookDto b) => 78 + Hash(b.Id) / 7 % 21;

    /// <summary>The decoration actually drawn, with "auto" turned into the one for the season.</summary>
    public string ActiveDecor => ResolveDecor(Decor, DateTime.Now);

    public static string ResolveDecor(string? decor, DateTime now) => decor switch
    {
        null or "" or "auto" => now.Month switch
        {
            12 => "lights",
            1 or 2 => "snow",
            3 or 4 or 5 => "flowers",
            6 or 7 or 8 => "plants",
            _ => "autumn", // September to November
        },
        _ when Decors.Contains(decor) => decor,
        _ => "none",
    };

    /// <summary>
    /// True when an ornament stands after the book at <paramref name="index"/>: one every ten books,
    /// and one at the end of the shelf.
    /// </summary>
    public bool OrnamentAfter(int index) =>
        ActiveDecor != "none" && (index == Books.Count - 1 || index % 10 == 6);
}
