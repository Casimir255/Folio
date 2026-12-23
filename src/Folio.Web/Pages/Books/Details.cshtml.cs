using Folio.Web.Api;
using Folio.Web.Data;
using Folio.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Pages.Books;

public class DetailsModel(Library library, ShelfQueries shelves, ApplicationDbContext db, BookStorage storage) : PageModel
{
    public BookDto Book { get; private set; } = null!;
    /// <summary>The file isn't where it should be: moved, deleted, or on a disk that isn't connected.</summary>
    public bool FileGone { get; private set; }
    public List<ShelfDto> AllShelves { get; private set; } = [];
    /// <summary>The smart shelves this book is on.</summary>
    public List<ShelfDto> SmartShelves { get; private set; } = [];
    public List<AnnotationDto> Annotations { get; private set; } = [];
    public List<string> AllTags { get; private set; } = [];
    public List<string> AllSeries { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(Guid id)
    {
        var userId = User.UserId();
        var book = await library.GetAsync(userId, id);
        if (book is null) return NotFound();
        Book = book;
        FileGone = !System.IO.File.Exists(storage.BookPath(await db.Books.AsNoTracking().FirstAsync(b => b.Id == id)));
        // Smart shelves are checked against this book alone; the rest of the library isn't needed here.
        var everyShelf = await shelves.ListAsync(userId, [book]);
        AllShelves = everyShelf.Where(s => s.Rules is null).ToList();
        SmartShelves = everyShelf.Where(s => s.Rules is not null && s.BookIds.Contains(id)).ToList();
        Annotations = (await db.Annotations.Where(a => a.BookId == id && a.UserId == userId)
                .Select(a => new AnnotationDto(a.Id, a.BookId, a.Kind, a.Location, a.Quote, a.Note, a.Color, a.Chapter, a.Percent, a.CreatedAt, a.UpdatedAt))
                .ToListAsync())
            .OrderBy(a => a.Percent).ToList();
        AllTags = (await library.TagsAsync(userId)).Select(t => t.Name).ToList();
        AllSeries = await db.Books.Where(b => b.OwnerId == userId && b.Series != null).Select(b => b.Series!).Distinct().OrderBy(s => s).ToListAsync();
        return Page();
    }
}
