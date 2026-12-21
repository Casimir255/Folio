using System.Security.Claims;
using Folio.Web.Api;
using Folio.Web.Data;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Pages;

public class IndexModel(ApplicationDbContext db) : PageModel
{
    public List<BookDto> Books { get; private set; } = [];
    public BookDto? ContinueReading { get; private set; }

    public async Task OnGetAsync()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier)!;
        Books = await BookEndpoints.Project(db.Books.Where(b => b.OwnerId == userId).OrderByDescending(b => b.AddedAt), userId)
            .ToListAsync();
        ContinueReading = Books.Where(b => b.LastReadAt != null && b.Percent < 0.995)
            .OrderByDescending(b => b.LastReadAt).FirstOrDefault();
    }
}
