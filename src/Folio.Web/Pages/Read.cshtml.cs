using Folio.Web.Api;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Pages;

public class ReadModel(ApplicationDbContext db, AiSettings ai, JobQueue jobs, BookStorage storage) : PageModel
{
    public Guid BookId { get; private set; }
    public string Title { get; private set; } = "";
    public string? Authors { get; private set; }
    public BookFormat Format { get; private set; }

    /// <summary>Where to open: a CFI, a chapter href, or "page:N". Overrides the saved position.</summary>
    [BindProperty(SupportsGet = true)] public string? At { get; set; }
    /// <summary>Search words to find and highlight after opening.</summary>
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }

    public async Task<IActionResult> OnGetAsync(Guid id)
    {
        var userId = User.UserId();
        var book = await db.Books.Where(b => b.Id == id && (b.OwnerId == userId || b.Shared))
            .AsNoTracking().FirstOrDefaultAsync();
        if (book is null) return NotFound();
        // The book's page says what happened to the file.
        if (!System.IO.File.Exists(storage.BookPath(book))) return RedirectToPage("/Books/Details", new { id });
        (BookId, Title, Authors, Format) = (book.Id, book.Title, book.Authors, book.Format);

        // Someone is reading this book: get its chapter summaries ready in the background, so a
        // "Previously on…" later is quick. Skipped when every part already has one.
        // (The cut-off is a variable: SQLite stores these times as ticks, so EF can compare it but not compute it.)
        var dayAgo = DateTimeOffset.UtcNow.AddDays(-1);
        if (Format != BookFormat.Cbz && (await ai.GetAsync()).Has(AiFeature.Summaries)
            && !await db.ChapterSummaries.AnyAsync(s => s.BookId == id && s.CreatedAt > dayAgo)
            && !await db.Jobs.AnyAsync(j => j.Kind == JobKinds.Summarize && j.BookId == id && j.Status == JobStatus.Done && j.FinishedAt > dayAgo))
            await jobs.EnqueueAsync(JobKinds.Summarize, id, priority: JobQueue.Low);
        return Page();
    }
}
