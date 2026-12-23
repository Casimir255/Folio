using Folio.Web.Api;
using Folio.Web.Services;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Folio.Web.Pages.Shelves;

public class IndexModel(Library library, ShelfQueries shelves) : PageModel
{
    public List<(ShelfDto Shelf, List<BookDto> Books)> MyShelves { get; private set; } = [];
    public List<BookDto> Reading { get; private set; } = [];
    public List<BookDto> Finished { get; private set; } = [];
    public List<BookDto> Unshelved { get; private set; } = [];
    public int Total { get; private set; }

    public async Task OnGetAsync()
    {
        var userId = User.UserId();
        var books = await library.ListAsync(userId, descriptions: false);
        Total = books.Count;
        MyShelves = (await shelves.ListAsync(userId, books)).Select(s => (s, ShelfQueries.BooksOn(s, books))).ToList();
        Reading = Library.Sort(books.Where(b => b.Status == ReadStatus.Reading), LibrarySort.Recent).ToList();
        Finished = Library.Sort(books.Where(b => b.Status == ReadStatus.Finished), LibrarySort.Recent).ToList();
        // Being found by a smart shelf doesn't count: this row is for books nobody has put anywhere yet.
        Unshelved = Library.Sort(books.Where(b => b.ShelfIds.Count == 0), LibrarySort.Author).ToList();
    }
}
