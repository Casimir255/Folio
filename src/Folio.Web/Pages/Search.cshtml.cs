using Folio.Web.Api;
using Folio.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Folio.Web.Pages;

public class SearchModel(SearchIndex index, Library library) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    public List<SearchResultBook> Results { get; private set; } = [];
    public List<BookDto> TitleMatches { get; private set; } = [];

    public async Task OnGetAsync()
    {
        if (string.IsNullOrWhiteSpace(Q)) return;
        var userId = User.UserId();
        TitleMatches = await library.ListAsync(userId, Q);
        Results = await LibraryEndpoints.FullTextAsync(userId, Q, index, library);
    }
}
