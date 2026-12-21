using Folio.Web.Services;

namespace Folio.Web.Pages.Shared;

/// <summary>What the _Bookcase partial draws: books standing on wooden shelves.</summary>
public record BookcaseModel(IReadOnlyList<BookDto> Books, string Wood = "oak", Guid? ShelfId = null, bool Reorderable = false,
    bool Covers = false, string EmptyText = "This shelf is empty.")
{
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
}
