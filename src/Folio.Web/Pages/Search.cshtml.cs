using Folio.Web.Api;
using Folio.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Folio.Web.Pages;

public class SearchModel(SearchIndex index, Library library, AiSettings ai, ITextEmbedder embedder, VectorIndex vectors, JobQueue queue) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    public List<SearchResultBook> Results { get; private set; } = [];
    public List<BookDto> TitleMatches { get; private set; } = [];
    /// <summary>Books close in meaning to the search, from the local embedding model; empty when it's off.</summary>
    public List<JobEndpoints.MeaningResult> Meaning { get; private set; } = [];
    public bool MeaningReady { get; private set; }
    public int MeaningMissing { get; private set; }

    public async Task OnGetAsync()
    {
        if (string.IsNullOrWhiteSpace(Q)) return;
        var userId = User.UserId();
        TitleMatches = await library.ListAsync(userId, Q, descriptions: false);
        Results = await LibraryEndpoints.FullTextAsync(userId, Q, index, library);
        try
        {
            (MeaningReady, MeaningMissing, var meaning) = await JobEndpoints.MeaningSearchAsync(userId, Q, 8, ai, embedder, vectors, library, queue, HttpContext.RequestAborted);
            // Only matches that are reasonably close; weak ones are noise.
            Meaning = meaning.Where(m => m.Score >= 0.55).ToList();
        }
        catch (AiNotReadyException) { }
    }
}
