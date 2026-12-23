using Folio.Web.Api;
using Folio.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Folio.Web.Pages;

/// <summary>Every series, or with ?name= one of them in reading order.</summary>
public class SeriesModel(SeriesService series) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? Name { get; set; }
    public List<SeriesView> All { get; private set; } = [];
    public SeriesView? One { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        if (string.IsNullOrWhiteSpace(Name)) { All = await series.ListAsync(User.UserId()); return Page(); }
        One = await series.GetAsync(User.UserId(), Name);
        return One is null ? NotFound() : Page();
    }

    public static string Link(string name) => "/series?name=" + Uri.EscapeDataString(name);
}
