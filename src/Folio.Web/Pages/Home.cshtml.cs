using Folio.Web.Api;
using Folio.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Folio.Web.Pages;

public class HomeModel(HomePage home) : PageModel
{
    // The library used to be here; its links and bookmarks carry one of these.
    private static readonly string[] LibraryLinks = ["view", "sort", "status", "tag", "q", "owner"];

    public List<HomeRow> Rows { get; private set; } = [];
    public List<HomeRowChoice> Choices { get; private set; } = [];
    public List<ShelfDto> Shelves { get; private set; } = [];
    public int Total { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (LibraryLinks.Any(Request.Query.ContainsKey)) return LocalRedirect("/library" + Request.QueryString);
        (Rows, Choices, Shelves, Total) = await home.LoadAsync(User.UserId(), ct);
        return Page();
    }

    public string NameOf(HomeRowChoice row) =>
        HomePage.Kinds.FirstOrDefault(k => k.Key == row.Key).Name ?? "Shelf: " + Shelves.First(s => HomePage.Shelf + s.Id == row.Key).Name;
}
