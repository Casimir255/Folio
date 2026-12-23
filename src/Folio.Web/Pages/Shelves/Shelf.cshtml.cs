using Folio.Web.Api;
using Folio.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Folio.Web.Pages.Shelves;

public class ShelfModel(Library library, ShelfQueries shelves) : PageModel
{
    public ShelfDto Shelf { get; private set; } = null!;
    public List<BookDto> Books { get; private set; } = [];
    public List<BookDto> Others { get; private set; } = [];
    /// <summary>Books the reader took off a smart shelf, to put back.</summary>
    public List<BookDto> Removed { get; private set; } = [];
    [BindProperty(SupportsGet = true)] public string? Display { get; set; }
    public bool Covers => Display == "covers";

    public async Task<IActionResult> OnGetAsync(Guid id)
    {
        var userId = User.UserId();
        var all = await library.ListAsync(userId, descriptions: false);
        var shelf = await shelves.GetAsync(userId, id, all);
        if (shelf is null) return NotFound();
        Shelf = shelf;
        Books = ShelfQueries.BooksOn(shelf, all);
        Others = Library.Sort(all.Where(b => !shelf.BookIds.Contains(b.Id)), LibrarySort.Title).ToList();
        Removed = Library.Sort(all.Where(b => shelf.Removed.Contains(b.Id)), LibrarySort.Title).ToList();
        return Page();
    }
}
