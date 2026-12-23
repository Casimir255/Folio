using Folio.Web.Api;
using Folio.Web.Services;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Folio.Web.Pages;

/// <summary>Suggested tags for the whole library, one tag at a time.</summary>
public class TagsModel(Library library, TagSuggester suggester) : PageModel
{
    public bool Ready { get; private set; }
    public int Waiting { get; private set; }
    public List<(string Name, bool Yours, List<BookDto> Books)> Tags { get; private set; } = [];

    public async Task OnGetAsync()
    {
        var userId = User.UserId();
        var s = await suggester.SuggestAsync(userId, ct: HttpContext.RequestAborted);
        (Ready, Waiting) = (s.Ready, s.Waiting);
        if (s.ByBook.Count == 0) return;
        var books = (await library.ListAsync(userId, mine: true, descriptions: false)).ToDictionary(b => b.Id);
        Tags = s.ByBook.SelectMany(b => b.Value.Select(t => (Tag: t, Book: books[b.Key])))
            .GroupBy(x => x.Tag.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.Key, g.Any(x => x.Tag.Yours), Library.Sort(g.Select(x => x.Book), LibrarySort.Author).ToList()))
            .OrderByDescending(t => t.Item2).ThenByDescending(t => t.Item3.Count).ThenBy(t => t.Key).ToList();
    }
}
