using Folio.Web.Api;
using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Pages;

public class NotesModel(ApplicationDbContext db) : PageModel
{
    public List<(Guid BookId, string Title, string? Authors, bool HasCover, List<Annotation> Items)> Groups { get; private set; } = [];

    public async Task OnGetAsync()
    {
        var userId = User.UserId();
        var notes = await db.Annotations.Where(a => a.UserId == userId).Include(a => a.Book).ToListAsync();
        Groups = notes.GroupBy(a => a.BookId)
            .Select(g => (g.Key, g.First().Book!.Title, g.First().Book!.Authors, g.First().Book!.CoverContentType != null,
                g.OrderBy(a => a.Percent).ToList()))
            .OrderByDescending(g => g.Item5.Max(a => a.UpdatedAt))
            .ToList();
    }
}
