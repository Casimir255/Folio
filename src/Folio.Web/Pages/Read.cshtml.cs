using System.Security.Claims;
using Folio.Web.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Pages;

public class ReadModel(ApplicationDbContext db) : PageModel
{
    public Guid BookId { get; private set; }
    public string Title { get; private set; } = "";
    public string? Authors { get; private set; }

    public async Task<IActionResult> OnGetAsync(Guid id)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier)!;
        var book = await db.Books.Where(b => b.Id == id && b.OwnerId == userId)
            .Select(b => new { b.Id, b.Title, b.Authors }).FirstOrDefaultAsync();
        if (book is null) return NotFound();
        (BookId, Title, Authors) = (book.Id, book.Title, book.Authors);
        return Page();
    }
}
