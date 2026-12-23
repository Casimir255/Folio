using Folio.Web.Api;
using Folio.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Folio.Web.Pages;

/// <summary>Every author, or with ?name= one of them with their books.</summary>
public class AuthorsModel(SeriesService series) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? Name { get; set; }
    public List<AuthorView> All { get; private set; } = [];
    public AuthorView? One { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        All = await series.AuthorsAsync(User.UserId());
        if (string.IsNullOrWhiteSpace(Name)) return Page();
        One = All.FirstOrDefault(a => a.Name.Equals(Name.Trim(), StringComparison.OrdinalIgnoreCase));
        return One is null ? NotFound() : Page();
    }

    public static string Link(string name) => "/authors?name=" + Uri.EscapeDataString(name);
}
