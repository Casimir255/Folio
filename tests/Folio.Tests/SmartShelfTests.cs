using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Folio.Web.Api;
using Folio.Web.Domain;
using Folio.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Folio.Tests;

/// <summary>Shelves that fill themselves from rules, and suggested tags.</summary>
public class SmartShelfTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    /// <summary>The app with AI on and a stand-in for the embedding model: texts with the same key word are alike, all others are not.</summary>
    private class AiFactory : FolioFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            Directory.CreateDirectory(Path.Combine(DataPath, "models"));
            File.WriteAllText(Path.Combine(DataPath, "models", "fake-embedder.gguf"), "GGUF");
            builder.UseSetting("Folio:Ai:Enabled", "true");
            builder.UseSetting("Folio:Ai:EmbedModelUrl", "https://models.example/fake-embedder.gguf");
            builder.ConfigureTestServices(s => s.AddSingleton<ITextEmbedder, FakeEmbedder>());
        }
    }

    private class FakeEmbedder : ITextEmbedder
    {
        private static readonly string[] Words = ["space", "dragon", "recipe", "whale"];
        public Task<float[]> EmbedAsync(string text, bool query, CancellationToken ct)
        {
            // Unlike texts are still 0.6 alike, as with the real model.
            var v = new float[80];
            v[0] = MathF.Sqrt(0.6f);
            var word = Array.FindIndex(Words, w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
            v[word >= 0 ? 1 + word : 6 + text.Sum(c => c) % 70] = MathF.Sqrt(0.4f);
            return Task.FromResult(v);
        }
    }

    private static async Task<HttpClient> SignedIn(FolioFactory factory, string email = "reader@example.com")
    {
        var client = factory.CreateClient();
        (await client.PostAsJsonAsync("/api/auth/register", new { email, password = "Correct-horse-1" })).EnsureSuccessStatusCode();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password = "Correct-horse-1" });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString());
        return client;
    }

    private static async Task<Guid> Add(HttpClient client, string title, string about = "", string author = "Ada Writer")
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(TestEpub.Create(title, author, salt: " " + about)), "files", title + ".epub" } };
        var res = await (await client.PostAsync("/api/books", form)).Content.ReadFromJsonAsync<List<JsonElement>>(Json);
        return res![0].GetProperty("bookId").GetGuid();
    }

    private static async Task Edit(HttpClient client, Guid book, object change) =>
        (await client.PatchAsJsonAsync($"/api/books/{book}", change)).EnsureSuccessStatusCode();

    private static object Rules(bool any, params (string Field, string Op, string Value)[] rules) =>
        new { any, rules = rules.Select(r => new { field = r.Field, op = r.Op, value = r.Value }) };

    private static async Task<ShelfDto> Shelf(HttpClient client, string name, object rules)
    {
        var res = await client.PostAsJsonAsync("/api/shelves", new { name, rules });
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<ShelfDto>(Json))!;
    }

    private static async Task<HashSet<Guid>> On(HttpClient client, ShelfDto shelf) =>
        (await client.GetFromJsonAsync<ShelfDto>($"/api/shelves/{shelf.Id}", Json))!.BookIds.ToHashSet();

    private static BookDto Book(string title = "A Book", string? authors = null, string? series = null, int? rating = null, int? pages = null, int? year = null,
        double percent = 0, int daysAgo = 0, BookFormat format = BookFormat.Epub, bool mine = true, params string[] tags) =>
        new(Guid.NewGuid(), format, title, null, authors, null, null, null, series, null, null, year, rating, pages, 1, false,
            DateTimeOffset.UtcNow.AddDays(-daysAgo), percent, percent > 0 ? DateTimeOffset.UtcNow : null, tags, [], Mine: mine);

    [Fact]
    public void Each_kind_of_rule_finds_the_right_books()
    {
        static bool Fits(BookDto b, RuleField field, RuleOp op, string value) =>
            new ShelfRules(false, [new ShelfRule(field, op, value)]).Matches(b, DateTimeOffset.UtcNow, (_, _) => false);

        Assert.True(Fits(Book(tags: "Sci-Fi"), RuleField.Tag, RuleOp.Is, "sci-fi"));
        Assert.False(Fits(Book(tags: "Sci-Fi"), RuleField.Tag, RuleOp.IsNot, "sci-fi"));
        Assert.True(Fits(Book(), RuleField.Tag, RuleOp.IsNot, "sci-fi"));
        Assert.True(Fits(Book(authors: "Terry Pratchett, Neil Gaiman"), RuleField.Author, RuleOp.Contains, "neil gaiman"));
        Assert.True(Fits(Book(series: "Skyward"), RuleField.Series, RuleOp.Is, "skyward"));
        Assert.True(Fits(Book(), RuleField.Series, RuleOp.IsNot, "Skyward"));
        Assert.True(Fits(Book(rating: 4), RuleField.Rating, RuleOp.AtLeast, "4"));
        Assert.False(Fits(Book(), RuleField.Rating, RuleOp.AtMost, "2")); // not rated isn't rated low
        Assert.True(Fits(Book(), RuleField.Rating, RuleOp.Is, "0"));
        Assert.True(Fits(Book(percent: 0.4), RuleField.Status, RuleOp.Is, "Reading"));
        Assert.True(Fits(Book(daysAgo: 5), RuleField.Added, RuleOp.Within, "30"));
        Assert.True(Fits(Book(daysAgo: 45), RuleField.Added, RuleOp.Before, "30"));
        Assert.False(Fits(Book(), RuleField.Pages, RuleOp.AtMost, "300")); // unknown length
        Assert.True(Fits(Book(pages: 200), RuleField.Pages, RuleOp.AtMost, "300"));
        Assert.True(Fits(Book(year: 1999), RuleField.Year, RuleOp.AtMost, "1999"));
        Assert.True(Fits(Book(format: BookFormat.Cbz), RuleField.Format, RuleOp.Is, "cbz"));
        Assert.True(Fits(Book(mine: false), RuleField.Owner, RuleOp.Is, "shared"));

        var both = new ShelfRules(false, [new(RuleField.Rating, RuleOp.AtLeast, "4"), new(RuleField.Status, RuleOp.Is, "Unread")]);
        var rated = Book(rating: 5, percent: 1);
        Assert.False(both.Matches(rated, DateTimeOffset.UtcNow, (_, _) => false));
        Assert.True((both with { Any = true }).Matches(rated, DateTimeOffset.UtcNow, (_, _) => false));
        Assert.Equal("4 stars or more · unread", both.Describe());
    }

    [Theory]
    [InlineData("Rating", "AtLeast", "9")]
    [InlineData("Rating", "Contains", "4")]
    [InlineData("Added", "Within", "soon")]
    [InlineData("Status", "Is", "7")]
    [InlineData("Tag", "Is", " ")]
    public async Task Rules_that_make_no_sense_are_refused(string field, string op, string value)
    {
        using var factory = new FolioFactory();
        var client = await SignedIn(factory);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/shelves", new { name = "Odd", rules = Rules(false, (field, op, value)) })).StatusCode);
    }

    [Fact]
    public async Task A_smart_shelf_fills_itself_and_remembers_changes_made_by_hand()
    {
        using var factory = new FolioFactory();
        var client = await SignedIn(factory);
        Guid a = await Add(client, "Alpha"), b = await Add(client, "Beta"), c = await Add(client, "Gamma");
        await Edit(client, a, new { rating = 5 });
        await Edit(client, b, new { rating = 4 });

        var shelf = await Shelf(client, "Best", Rules(false, ("Rating", "AtLeast", "4")));
        Assert.Equal("4 stars or more", shelf.RulesText);
        Assert.Equal([a, b], shelf.BookIds.ToHashSet());
        await Edit(client, c, new { rating = 4 });
        Assert.Equal([a, b, c], await On(client, shelf));

        // Taken off, a book stays off although it fits; put back, the rules decide again.
        var url = $"/api/shelves/{shelf.Id}/books";
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{url}/{a}")).StatusCode);
        Assert.Equal([b, c], await On(client, shelf));
        Assert.Empty((await client.GetFromJsonAsync<BookDto>($"/api/books/{a}", Json))!.ShelfIds);
        await client.PutAsync($"{url}/{a}", null);
        Assert.Equal([a, b, c], await On(client, shelf));
        await Edit(client, a, new { rating = 2 });
        Assert.Equal([b, c], await On(client, shelf));

        // Added by hand, it stays although it doesn't fit, until it's taken off.
        var bulk = await (await client.PostAsJsonAsync("/api/books/bulk", new { bookIds = new[] { a, b }, action = "addToShelf", shelfId = shelf.Id })).Content.ReadFromJsonAsync<BulkResult>(Json);
        Assert.Equal(1, bulk!.Changed);
        Assert.Equal([a, b, c], await On(client, shelf));
        await client.DeleteAsync($"{url}/{a}");
        Assert.Equal([b, c], await On(client, shelf));

        // Its order comes from a sort, and its rules can change; a shelf filled by hand has none.
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(url, new[] { c, b })).StatusCode);
        (await client.PatchAsJsonAsync($"/api/shelves/{shelf.Id}", new { rules = Rules(false, ("Title", "Contains", "alph")) })).EnsureSuccessStatusCode();
        Assert.Equal([a], await On(client, shelf));
        var plain = (await (await client.PostAsJsonAsync("/api/shelves", new { name = "By hand" })).Content.ReadFromJsonAsync<ShelfDto>(Json))!;
        Assert.Null(plain.Rules);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PatchAsJsonAsync($"/api/shelves/{plain.Id}", new { rules = Rules(false, ("Title", "Contains", "a")) })).StatusCode);
    }

    [Fact]
    public async Task A_shelf_about_a_subject_is_filled_by_meaning()
    {
        using var factory = new AiFactory();
        var client = await SignedIn(factory);
        Guid stars = await Add(client, "Far Stars", "Life on a space station."), cook = await Add(client, "Supper", "Every recipe you need.");
        await factory.WaitForJobsAsync();

        var shelf = await Shelf(client, "Up there", Rules(false, ("About", "Is", "space travel")));
        Assert.Equal([stars], shelf.BookIds);
        Assert.Null(shelf.Note);
        // New books are found once they've been read.
        var late = await Add(client, "Orbit", "A space walk goes wrong.");
        await factory.WaitForJobsAsync();
        Assert.Equal([stars, late], await On(client, shelf));

        var preview = await (await client.PostAsJsonAsync("/api/shelves/preview", Rules(true, ("About", "Closely", "a recipe book"), ("Title", "Contains", "orbit")))).Content.ReadFromJsonAsync<ShelfPreview>(Json);
        Assert.Equal(2, preview!.Count);
        Assert.Contains(preview.Books, b => b.Id == cook);
    }

    [Fact]
    public async Task Without_ai_a_subject_shelf_says_what_it_needs_and_other_rules_still_work()
    {
        using var factory = new FolioFactory();
        var client = await SignedIn(factory);
        var a = await Add(client, "Alpha");
        var shelf = await Shelf(client, "Either", Rules(true, ("About", "Is", "whales"), ("Title", "Contains", "alpha")));
        Assert.Equal([a], shelf.BookIds);
        Assert.Contains("AI", shelf.Note);
        var tags = await client.GetFromJsonAsync<JsonElement>($"/api/books/{a}/tag-suggestions");
        Assert.False(tags.GetProperty("ready").GetBoolean());
    }

    private static async Task<List<string>> Ideas(HttpClient client, Guid book) =>
        (await client.GetFromJsonAsync<JsonElement>($"/api/books/{book}/tag-suggestions")).GetProperty("suggestions").EnumerateArray().Select(s => s.GetProperty("name").GetString()!).ToList();

    [Fact]
    public async Task Tags_are_suggested_and_only_added_when_the_owner_says_so()
    {
        using var factory = new AiFactory { AllowRegistration = true };
        var client = await SignedIn(factory);
        Guid a = await Add(client, "Far Stars", "In space."), b = await Add(client, "Orbit", "More space."), dragon = await Add(client, "Wyrm", "The dragon wakes.");
        await factory.WaitForJobsAsync();

        Assert.Contains("Science fiction", await Ideas(client, a));
        Assert.Contains("Fantasy", await Ideas(client, dragon));
        Assert.Empty((await client.GetFromJsonAsync<BookDto>($"/api/books/{a}", Json))!.Tags);

        // The reader's own word for a genre is used from then on.
        await Edit(client, a, new { tags = new[] { "sci-fi" } });
        Assert.DoesNotContain("Science fiction", await Ideas(client, a));
        Assert.Contains("sci-fi", await Ideas(client, b));

        // Yes to one book, no to the other.
        var answer = await client.PostAsJsonAsync("/api/tags/suggestions", new { name = "Fantasy", add = new[] { dragon }, dismiss = Array.Empty<Guid>() });
        Assert.Equal(1, (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("tagged").GetInt32());
        (await client.PostAsJsonAsync("/api/tags/suggestions", new { name = "Sci-Fi", dismiss = new[] { b } })).EnsureSuccessStatusCode();
        Assert.Equal(["Fantasy"], (await client.GetFromJsonAsync<BookDto>($"/api/books/{dragon}", Json))!.Tags);
        Assert.DoesNotContain("sci-fi", await Ideas(client, b));
        Assert.DoesNotContain("Science fiction", await Ideas(client, b));

        // Tags are the owner's business, also on a shared book.
        await Edit(client, b, new { shared = true });
        var other = await SignedIn(factory, "other@example.com");
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/books/{b}/tag-suggestions")).StatusCode);
        await other.PostAsJsonAsync("/api/tags/suggestions", new { name = "mine now", add = new[] { b } });
        Assert.Empty((await client.GetFromJsonAsync<BookDto>($"/api/books/{b}", Json))!.Tags);
    }

    [Fact]
    public async Task The_readers_own_tags_are_learned_from_their_books()
    {
        using var factory = new AiFactory();
        var client = await SignedIn(factory);
        for (var i = 0; i < 4; i++) await Edit(client, await Add(client, $"Deep {i}", "A whale."), new { tags = new[] { "the deep" } });
        for (var i = 0; i < 4; i++) await Edit(client, await Add(client, $"Wyrm {i}", "A dragon."), new { tags = new[] { "scaly" } });
        Guid whale = await Add(client, "Leviathan", "The white whale."), dinner = await Add(client, "Supper", "A recipe.");
        await factory.WaitForJobsAsync();
        Assert.Equal("the deep", (await Ideas(client, whale))[0]);
        Assert.DoesNotContain("scaly", await Ideas(client, whale));
        Assert.DoesNotContain("the deep", await Ideas(client, dinner));
    }

    [Fact]
    public void A_tag_that_has_nothing_to_do_with_the_content_is_not_learned()
    {
        var random = new Random(4);
        float[] Near(int axis) => Vectors.Normalize(Enumerable.Range(0, 24).Select(k => (k == axis ? 1f : 0) + (float)(random.NextDouble() - 0.5) * 0.5f).ToArray());
        var books = Enumerable.Range(0, 60).Select(i => Near(i % 3)).ToArray();
        var learner = new TagLearner(books, books.Select((_, i) => i < 45).ToArray());

        var fits = learner.Learn(books.Select((_, i) => i < 45 && i % 3 == 0).ToArray());
        Assert.NotNull(fits);
        for (var i = 45; i < 60; i++) Assert.Equal(i % 3 == 0, fits[i] > 0);
        Assert.Null(learner.Learn(books.Select((_, i) => i is 3 or 10 or 17 or 23 or 31 or 44).ToArray())); // "lent to Sam"
        Assert.Null(learner.Learn(books.Select((_, i) => i < 2).ToArray()));                                 // too few
    }

    [Fact]
    public async Task Pages_show_smart_shelves_and_suggestions()
    {
        using var factory = new AiFactory();
        var client = await SignedIn(factory);
        var a = await Add(client, "Far Stars", "In space.");
        await factory.WaitForJobsAsync();
        var shelf = await Shelf(client, "Up there", Rules(false, ("About", "Is", "space")));
        var web = factory.CreateClient();
        (await web.PostAsJsonAsync("/api/auth/login?useCookies=true", new { email = "reader@example.com", password = "Correct-horse-1" })).EnsureSuccessStatusCode();

        Assert.Contains("about space", await web.GetStringAsync("/shelves"));
        Assert.Contains("Fills itself", await web.GetStringAsync($"/shelves/{shelf.Id}"));
        Assert.Contains("Up there", await web.GetStringAsync($"/books/{a}"));
        Assert.DoesNotContain("Up there", await web.GetStringAsync("/library")); // menus only offer shelves filled by hand
        Assert.Contains("Science fiction", await web.GetStringAsync("/tags"));
        await client.DeleteAsync($"/api/shelves/{shelf.Id}/books/{a}");
        Assert.Contains("data-put-back", await web.GetStringAsync($"/shelves/{shelf.Id}"));
    }
}
