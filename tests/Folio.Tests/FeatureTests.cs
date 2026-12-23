using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Folio.Web.Api;
using Folio.Web.Services;

namespace Folio.Tests;

public class FeatureTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    private static async Task<HttpClient> SignedIn(FolioFactory factory, string email = "reader@example.com")
    {
        var client = factory.CreateClient();
        (await client.PostAsJsonAsync("/api/auth/register", new { email, password = "Correct-horse-1" })).EnsureSuccessStatusCode();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password = "Correct-horse-1" });
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<BookDto> Add(HttpClient client, byte[] file, string name)
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(file), "files", name } };
        var res = await (await client.PostAsync("/api/books", form)).Content.ReadFromJsonAsync<List<JsonElement>>(Json);
        Assert.Equal("Added", res![0].GetProperty("status").GetString());
        var id = res[0].GetProperty("bookId").GetGuid();
        return (await client.GetFromJsonAsync<BookDto>($"/api/books/{id}", Json))!;
    }

    [Fact]
    public async Task Shelves_hold_ordered_books_and_can_be_sorted_and_deleted()
    {
        using var factory = new FolioFactory();
        var client = await SignedIn(factory);
        var a = await Add(client, TestEpub.Create("Zebra Tales", "Ann Young"), "a.epub");
        var b = await Add(client, TestEpub.Create("Apple Days", "Bo Zed"), "b.epub");
        var c = await Add(client, TestEpub.Create("Middle Way", "Cy Moss"), "c.epub");

        var created = await client.PostAsJsonAsync("/api/shelves", new { name = "Favorites", wood = "walnut" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var shelf = (await created.Content.ReadFromJsonAsync<ShelfDto>(Json))!;
        Assert.Equal("walnut", shelf.Wood);

        foreach (var book in new[] { a, b, c })
            Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsync($"/api/shelves/{shelf.Id}/books/{book.Id}", null)).StatusCode);
        // Adding twice is harmless.
        await client.PutAsync($"/api/shelves/{shelf.Id}/books/{a.Id}", null);

        shelf = (await client.GetFromJsonAsync<ShelfDto>($"/api/shelves/{shelf.Id}", Json))!;
        Assert.Equal([a.Id, b.Id, c.Id], shelf.BookIds);

        (await client.PutAsJsonAsync($"/api/shelves/{shelf.Id}/books", new[] { c.Id, a.Id, b.Id })).EnsureSuccessStatusCode();
        shelf = (await client.GetFromJsonAsync<ShelfDto>($"/api/shelves/{shelf.Id}", Json))!;
        Assert.Equal([c.Id, a.Id, b.Id], shelf.BookIds);

        var books = (await client.GetFromJsonAsync<List<BookDto>>("/api/books", Json))!;
        Assert.Equal([b.Id, c.Id, a.Id], ShelfQueries.BooksOn(shelf with { Sort = Folio.Web.Domain.ShelfSort.Title }, books).Select(x => x.Id));
        Assert.Contains(shelf.Id, books.First(x => x.Id == a.Id).ShelfIds);

        (await client.DeleteAsync($"/api/shelves/{shelf.Id}/books/{a.Id}")).EnsureSuccessStatusCode();
        shelf = (await client.GetFromJsonAsync<ShelfDto>($"/api/shelves/{shelf.Id}", Json))!;
        Assert.Equal([c.Id, b.Id], shelf.BookIds);

        var patched = await client.PatchAsJsonAsync($"/api/shelves/{shelf.Id}", new { name = "Best ever", sort = "Author" });
        Assert.Equal("Best ever", (await patched.Content.ReadFromJsonAsync<ShelfDto>(Json))!.Name);

        (await client.DeleteAsync($"/api/shelves/{shelf.Id}")).EnsureSuccessStatusCode();
        Assert.Empty((await client.GetFromJsonAsync<List<ShelfDto>>("/api/shelves", Json))!);
        Assert.Equal(3, (await client.GetFromJsonAsync<List<BookDto>>("/api/books", Json))!.Count); // books are kept
    }

    [Fact]
    public async Task Shelves_of_other_users_are_off_limits()
    {
        using var factory = new FolioFactory { AllowRegistration = true };
        var alice = await SignedIn(factory, "alice@example.com");
        var bob = await SignedIn(factory, "bob@example.com");
        var aliceShelf = (await (await alice.PostAsJsonAsync("/api/shelves", new { name = "Mine" })).Content.ReadFromJsonAsync<ShelfDto>(Json))!;
        var bobBook = await Add(bob, TestEpub.Create(), "x.epub");

        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/api/shelves/{aliceShelf.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.PutAsync($"/api/shelves/{aliceShelf.Id}/books/{bobBook.Id}", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await alice.PutAsync($"/api/shelves/{aliceShelf.Id}/books/{bobBook.Id}", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.DeleteAsync($"/api/shelves/{aliceShelf.Id}")).StatusCode);
    }

    [Fact]
    public async Task Editing_details_tags_rating_and_series_and_filtering_by_them()
    {
        using var factory = new FolioFactory();
        var client = await SignedIn(factory);
        var book = await Add(client, TestEpub.Create("The Long Road", "Ursula K. Le Guin"), "a.epub");
        await Add(client, TestEpub.Create("Another", "Someone Else"), "b.epub");

        var res = await client.PatchAsJsonAsync($"/api/books/{book.Id}", new
        {
            series = "Earthsea", seriesIndex = 2.0, rating = 4, tags = new[] { "fantasy", "Classic", "fantasy" }, publishedYear = 1972,
        });
        res.EnsureSuccessStatusCode();
        var updated = (await res.Content.ReadFromJsonAsync<BookDto>(Json))!;
        Assert.Equal("Earthsea #2", updated.SeriesLabel);
        Assert.Equal(4, updated.Rating);
        Assert.Equal(["Classic", "fantasy"], updated.Tags);
        Assert.Equal("Long Road", updated.SortTitle);

        var tagged = (await client.GetFromJsonAsync<List<BookDto>>("/api/books?tag=FANTASY", Json))!;
        Assert.Equal(book.Id, Assert.Single(tagged).Id);
        var byText = (await client.GetFromJsonAsync<List<BookDto>>("/api/books?q=earthsea", Json))!;
        Assert.Single(byText);
        var byRating = (await client.GetFromJsonAsync<List<BookDto>>("/api/books?sort=Rating", Json))!;
        Assert.Equal(book.Id, byRating[0].Id);

        var tags = (await client.GetFromJsonAsync<List<JsonElement>>("/api/tags", Json))!;
        Assert.Equal(2, tags.Count);

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PatchAsJsonAsync($"/api/books/{book.Id}", new { title = " " })).StatusCode);
        (await client.PatchAsJsonAsync($"/api/books/{book.Id}", new { rating = 0, tags = Array.Empty<string>(), clearSeriesIndex = true })).EnsureSuccessStatusCode();
        updated = (await client.GetFromJsonAsync<BookDto>($"/api/books/{book.Id}", Json))!;
        Assert.Null(updated.Rating);
        Assert.Empty(updated.Tags);
        Assert.Null(updated.SeriesIndex);
    }

    [Theory]
    [InlineData("J. R. R. Tolkien", "Tolkien J. R. R.")]
    [InlineData("Plato", "Plato")]
    [InlineData("Ann Young, Bo Zed", "Young Ann")]
    [InlineData(null, "~")]
    public void Author_sort_uses_last_name_of_first_author(string? authors, string expected) =>
        Assert.Equal(expected, Library.AuthorSortKey(authors));

    [Fact]
    public async Task Custom_cover_can_be_uploaded()
    {
        using var factory = new FolioFactory();
        var client = await SignedIn(factory);
        var book = await Add(client, TestEpub.Create(withCover: false), "a.epub");
        Assert.False(book.HasCover);

        var bad = new ByteArrayContent("hello"u8.ToArray());
        bad.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsync($"/api/books/{book.Id}/cover", bad)).StatusCode);

        var png = new ByteArrayContent(TestFiles.Png);
        png.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsync($"/api/books/{book.Id}/cover", png)).StatusCode);
        var cover = await client.GetAsync($"/api/books/{book.Id}/cover");
        Assert.Equal("image/png", cover.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Annotations_are_saved_edited_exported_and_private()
    {
        using var factory = new FolioFactory { AllowRegistration = true };
        var client = await SignedIn(factory);
        var book = await Add(client, TestEpub.Create("Notes Book", "N. Writer"), "a.epub");

        var h = await client.PostAsJsonAsync($"/api/books/{book.Id}/annotations", new
        {
            kind = "Highlight", location = "epubcfi(/6/2!/4/2,/1:0,/1:10)", quote = "It was a quiet", color = "green", chapter = "Chapter One", percent = 0.1,
        });
        Assert.Equal(HttpStatusCode.Created, h.StatusCode);
        var highlight = (await h.Content.ReadFromJsonAsync<AnnotationDto>(Json))!;
        Assert.Equal("green", highlight.Color);

        await client.PostAsJsonAsync($"/api/books/{book.Id}/annotations", new { kind = "Bookmark", location = "epubcfi(/6/2!/4/4)", quote = "The end.", percent = 0.9 });
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/books/{book.Id}/annotations", new { kind = "Note" })).StatusCode);

        var edited = await client.PatchAsJsonAsync($"/api/annotations/{highlight.Id}", new { note = "Lovely opening", color = "nonsense" });
        var after = (await edited.Content.ReadFromJsonAsync<AnnotationDto>(Json))!;
        Assert.Equal("Lovely opening", after.Note);
        Assert.Equal("green", after.Color); // unknown colours are ignored

        var list = (await client.GetFromJsonAsync<List<AnnotationDto>>($"/api/books/{book.Id}/annotations", Json))!;
        Assert.Equal(2, list.Count);
        Assert.True(list[0].Percent < list[1].Percent);

        var md = await client.GetStringAsync($"/api/books/{book.Id}/annotations.md");
        Assert.Contains("# Notes Book", md);
        Assert.Contains("> It was a quiet", md);
        Assert.Contains("**Note:** Lovely opening", md);
        Assert.Contains("Bookmark at 90%", md);
        var all = await client.GetStringAsync("/api/annotations.md");
        Assert.Contains("## Notes Book", all);

        var other = await SignedIn(factory, "other@example.com");
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/books/{book.Id}/annotations")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"/api/annotations/{highlight.Id}")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/annotations/{highlight.Id}")).StatusCode);
        Assert.Single((await client.GetFromJsonAsync<List<AnnotationDto>>($"/api/books/{book.Id}/annotations", Json))!);
    }

    [Fact]
    public async Task Full_text_search_finds_words_inside_epub_and_pdf_and_respects_owner()
    {
        using var factory = new FolioFactory { AllowRegistration = true };
        var client = await SignedIn(factory);
        var epub = await Add(client, TestEpub.Create("Quiet Book", "A"), "a.epub");
        var pdf = await Add(client, TestFiles.Pdf("Tide Tables", "first page about harbors", "the zeppelin landed on page two"), "t.pdf");
        await factory.WaitForJobsAsync(); // books are indexed in the background

        var hits = (await client.GetFromJsonAsync<List<SearchResultBook>>("/api/search?q=quiet morning", Json))!;
        Assert.Equal(epub.Id, Assert.Single(hits).Book.Id);
        Assert.Contains("<mark>quiet</mark>", hits[0].Hits[0].SnippetHtml);

        hits = (await client.GetFromJsonAsync<List<SearchResultBook>>("/api/search?q=zeppelin", Json))!;
        var hit = Assert.Single(Assert.Single(hits).Hits);
        Assert.Equal("page:2", hit.Href);

        // Prefix on the last word, phrase search, and junk input.
        Assert.Single((await client.GetFromJsonAsync<List<SearchResultBook>>("/api/search?q=zepp", Json))!);
        Assert.Single((await client.GetFromJsonAsync<List<SearchResultBook>>("/api/search?q=%22quiet%20morning%22", Json))!);
        Assert.Empty((await client.GetFromJsonAsync<List<SearchResultBook>>("/api/search?q=%22%20OR%20*%20(", Json))!);

        var inBook = (await client.GetFromJsonAsync<List<SearchHit>>($"/api/books/{pdf.Id}/search?q=harbors", Json))!;
        Assert.Equal("page:1", Assert.Single(inBook).Href);

        var other = await SignedIn(factory, "other@example.com");
        Assert.Empty((await other.GetFromJsonAsync<List<SearchResultBook>>("/api/search?q=zeppelin", Json))!);

        (await client.DeleteAsync($"/api/books/{pdf.Id}")).EnsureSuccessStatusCode();
        Assert.Empty((await client.GetFromJsonAsync<List<SearchResultBook>>("/api/search?q=zeppelin", Json))!);
    }

    [Theory]
    [InlineData("hello world", "\"hello\" \"world\"*")]
    [InlineData("\"exact phrase\"", "\"exact phrase\"")]
    [InlineData("it's OR NOT", "\"it's\" \"OR\" \"NOT\"*")]
    [InlineData("a", "\"a\"")]
    [InlineData("()*\"", null)]
    public void Search_input_becomes_a_safe_fts_query(string input, string? expected) =>
        Assert.Equal(expected, SearchIndex.ToMatchExpression(input));

    [Fact]
    public async Task Pdf_import_reads_metadata_and_page_count()
    {
        using var factory = new FolioFactory();
        var client = await SignedIn(factory);
        var pdf = await Add(client, TestFiles.Pdf("Tide Tables", "one", "two", "three"), "tides.pdf");
        Assert.Equal(Folio.Web.Domain.BookFormat.Pdf, pdf.Format);
        Assert.Equal("Tide Tables", pdf.Title);
        Assert.Equal("Pat Author", pdf.Authors);
        Assert.Equal(3, pdf.PageCount);
        Assert.False(pdf.HasCover);
        var file = await client.GetAsync($"/api/books/{pdf.Id}/file");
        Assert.Equal("application/pdf", file.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Comic_import_reads_comicinfo_and_serves_pages_in_order()
    {
        using var factory = new FolioFactory();
        var client = await SignedIn(factory);
        var comic = await Add(client, TestFiles.Cbz(12), "patrol.cbz");
        Assert.Equal(Folio.Web.Domain.BookFormat.Cbz, comic.Format);
        Assert.Equal("Night Watch", comic.Title);
        Assert.Equal("Harbor Patrol #3", comic.SeriesLabel);
        Assert.Equal("Kit Moreno", comic.Authors);
        Assert.Equal(12, comic.PageCount);
        Assert.True(comic.HasCover);

        var count = await client.GetFromJsonAsync<JsonElement>($"/api/books/{comic.Id}/pages");
        Assert.Equal(12, count.GetProperty("count").GetInt32());
        var p1 = await client.GetAsync($"/api/books/{comic.Id}/pages/1");
        Assert.Equal("image/png", p1.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/books/{comic.Id}/pages/13")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/books/{comic.Id}/pages/0")).StatusCode);

        var empty = new MultipartFormDataContent { { new ByteArrayContent(TestFiles.Cbz(0, withInfo: false)), "files", "empty.cbz" } };
        var res = await (await client.PostAsync("/api/books", empty)).Content.ReadFromJsonAsync<List<JsonElement>>(Json);
        Assert.Equal("Rejected", res![0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task Metadata_lookup_searches_open_library_and_applies_the_pick()
    {
        var requests = new List<string>();
        using var factory = new FolioFactory
        {
            Web = req =>
            {
                var url = req.RequestUri!.ToString();
                requests.Add(url);
                if (url.Contains("search.json"))
                    return JsonResponse("""
                        {"docs":[{"key":"/works/OL45W","title":"The Real Title","author_name":["Real Author"],"first_publish_year":1999,
                          "isbn":["0123456789","9780123456789"],"cover_i":555,"publisher":["Big House"],"subject":["Adventure","Sea"],"number_of_pages_median":321}]}
                        """);
                if (url.EndsWith("/works/OL45W.json"))
                    return JsonResponse("""{"description":{"type":"/type/text","value":"A grand voyage."}}""");
                if (url.Contains("covers.openlibrary.org/b/id/555-L.jpg"))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[5000]) };
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            },
        };
        var client = await SignedIn(factory);
        var book = await Add(client, TestEpub.Create("real title", "someone", withCover: false), "a.epub");

        var found = (await client.GetFromJsonAsync<List<MetadataCandidate>>("/api/metadata/search?title=real%20title&author=someone", Json))!;
        var pick = Assert.Single(found);
        Assert.Equal("9780123456789", pick.Isbn);
        Assert.Equal("https://covers.openlibrary.org/b/id/555-M.jpg", pick.CoverUrl);

        var apply = await client.PostAsJsonAsync($"/api/books/{book.Id}/metadata", new
        {
            key = pick.Key, title = pick.Title, authors = pick.Authors, year = pick.Year, isbn = pick.Isbn,
            publisher = pick.Publisher, coverId = pick.CoverId, subjects = pick.Subjects,
        });
        apply.EnsureSuccessStatusCode();
        var updated = (await client.GetFromJsonAsync<BookDto>($"/api/books/{book.Id}", Json))!;
        Assert.Equal("The Real Title", updated.Title);
        Assert.Equal("Real Author", updated.Authors);
        Assert.Equal(1999, updated.PublishedYear);
        Assert.Equal("A grand voyage.", updated.Description);
        Assert.True(updated.HasCover);
        Assert.Equal(["Adventure", "Sea"], updated.Tags);

        // A crafted key cannot make the server fetch arbitrary URLs.
        requests.Clear();
        await client.PostAsJsonAsync($"/api/books/{book.Id}/metadata", new { key = "/../../evil" });
        Assert.DoesNotContain(requests, r => r.Contains("evil"));
    }

    [Fact]
    public async Task Dictionary_returns_definitions_and_handles_unknown_words()
    {
        using var factory = new FolioFactory
        {
            Web = req => req.RequestUri!.AbsolutePath.EndsWith("/serendipity")
                ? JsonResponse("""
                    [{"word":"serendipity","phonetic":"/ˌsɛɹ.ənˈdɪp.ɪ.ti/","phonetics":[{"audio":"https://x.example/s.mp3"}],
                      "meanings":[{"partOfSpeech":"noun","definitions":[{"definition":"A combination of events which have come together by chance to make a surprisingly good or wonderful outcome.","example":"Finding the book was pure serendipity."}]}]}]
                    """)
                : new HttpResponseMessage(HttpStatusCode.NotFound),
        };
        var client = await SignedIn(factory);

        var entry = (await client.GetFromJsonAsync<DictionaryEntry>("/api/dictionary/Serendipity", Json))!;
        Assert.Equal("serendipity", entry.Word);
        Assert.Equal("noun", Assert.Single(entry.Meanings).PartOfSpeech);
        Assert.Equal("Finding the book was pure serendipity.", entry.Meanings[0].Definitions[0].Example);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/dictionary/zzxq")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/dictionary/two%20words")).StatusCode);
    }

    [Fact]
    public async Task Pages_render_for_signed_in_user()
    {
        using var factory = new FolioFactory();
        var client = await SignedIn(factory);
        // Pages use the cookie, so sign in that way too.
        var web = factory.CreateClient();
        (await web.PostAsJsonAsync("/api/auth/login?useCookies=true", new { email = "reader@example.com", password = "Correct-horse-1" })).EnsureSuccessStatusCode();
        var book = await Add(client, TestEpub.Create(), "a.epub");
        var shelf = (await (await client.PostAsJsonAsync("/api/shelves", new { name = "Shelf A" })).Content.ReadFromJsonAsync<ShelfDto>(Json))!;
        await client.PutAsync($"/api/shelves/{shelf.Id}/books/{book.Id}", null);

        foreach (var url in new[] { "/", "/library", "/library?view=shelf&sort=Author", "/shelves", $"/shelves/{shelf.Id}", $"/books/{book.Id}", "/notes", "/search?q=quiet", $"/read/{book.Id}", "/stats", "/duplicates", "/admin", "/Identity/Account/Manage/TwoFactorAuthentication" })
        {
            var res = await web.GetAsync(url);
            Assert.True(res.IsSuccessStatusCode, $"{url} answered {(int)res.StatusCode}");
        }
        Assert.Contains("Shelf A", await web.GetStringAsync("/shelves"));
        Assert.Contains("class=\"spine", await web.GetStringAsync("/shelves"));
    }

    [Fact]
    public async Task Reader_opens_with_ai_turned_on()
    {
        // Opening a book with AI on queues its chapter summaries; this once crashed the page.
        using var factory = new FolioFactory { Web = JobTests.ModelServer };
        var client = await SignedIn(factory);
        var web = factory.CreateClient();
        (await web.PostAsJsonAsync("/api/auth/login?useCookies=true", new { email = "reader@example.com", password = "Correct-horse-1" })).EnsureSuccessStatusCode();
        var book = await Add(client, TestEpub.Create(), "a.epub");
        (await client.PutAsJsonAsync("/api/admin/ai", new { enabled = true, modelUrl = JobTests.ModelUrl })).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();
        var res = await web.GetAsync($"/read/{book.Id}");
        Assert.True(res.IsSuccessStatusCode, $"The reader answered {(int)res.StatusCode}");
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
