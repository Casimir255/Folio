using Folio.Web.Api;
using Folio.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Folio.Web.Pages;

public class IndexModel(Library library, ShelfQueries shelves) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? View { get; set; }
    [BindProperty(SupportsGet = true)] public LibrarySort Sort { get; set; } = LibrarySort.Added;
    [BindProperty(SupportsGet = true)] public ReadStatus? Status { get; set; }
    [BindProperty(SupportsGet = true)] public string? Tag { get; set; }
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true)] public string? Owner { get; set; }
    public bool HasShared { get; private set; }

    public List<BookDto> Books { get; private set; } = [];
    public int Total { get; private set; }
    public BookDto? ContinueReading { get; private set; }
    public List<(string Name, int Count)> Tags { get; private set; } = [];
    public List<ShelfDto> AllShelves { get; private set; } = [];
    public bool ShelfView => View == "shelf";
    /// <summary>How many books the grid draws at once; the rest are added as the reader scrolls.</summary>
    public const int FirstBatch = 60;

    public async Task OnGetAsync()
    {
        var userId = User.UserId();
        // The library once, without the blurbs this page doesn't show; what's on screen is picked from it.
        var all = await library.ListAsync(userId, descriptions: false);
        Total = all.Count;
        Books = Library.Filter(all, Q, Tag, Status, Sort, mine: Owner switch { "mine" => true, "family" => false, _ => null });
        HasShared = all.Any(b => !b.Mine);
        ContinueReading = all.Where(b => b.Status == ReadStatus.Reading).OrderByDescending(b => b.LastReadAt).FirstOrDefault();
        Tags = await library.TagsAsync(userId);
        AllShelves = await shelves.ListManualAsync(userId);
    }

    public string Link(string? view = null, LibrarySort? sort = null, ReadStatus? status = null, bool clearStatus = false,
        string? tag = null, bool clearTag = false, string? owner = null)
    {
        var q = new Dictionary<string, string?>
        {
            ["view"] = view ?? View,
            ["sort"] = (sort ?? Sort) == LibrarySort.Added ? null : (sort ?? Sort).ToString(),
            ["status"] = clearStatus ? null : (status ?? Status)?.ToString(),
            ["tag"] = clearTag ? null : tag ?? Tag,
            ["q"] = Q,
            ["owner"] = owner == "all" ? null : owner ?? Owner,
        };
        var parts = q.Where(kv => !string.IsNullOrEmpty(kv.Value)).Select(kv => $"{kv.Key}={Uri.EscapeDataString(kv.Value!)}");
        var s = string.Join('&', parts);
        return s.Length == 0 ? "/" : "/?" + s;
    }
}
