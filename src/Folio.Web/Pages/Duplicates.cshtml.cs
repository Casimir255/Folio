using Folio.Web.Api;
using Folio.Web.Services;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Folio.Web.Pages;

public class DuplicatesModel(LibraryTools tools) : PageModel
{
    public List<DuplicateGroup> Groups { get; private set; } = [];
    public async Task OnGetAsync() => Groups = await tools.DuplicatesAsync(User.UserId());
}
