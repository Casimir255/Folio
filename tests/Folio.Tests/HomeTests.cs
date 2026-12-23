using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Folio.Web.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Folio.Tests;

/// <summary>The home page's rows.</summary>
public class HomeTests
{
    private static async Task<Guid> AddAsync(HttpClient client, string title, object? details = null, double? percent = null)
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(TestEpub.Create(title, "Writer of " + title)), "files", title + ".epub" } };
        var id = (await (await client.PostAsync("/api/books", form)).Content.ReadFromJsonAsync<JsonElement>())[0].GetProperty("bookId").GetGuid();
        if (details is not null) (await client.PatchAsJsonAsync($"/api/books/{id}", details)).EnsureSuccessStatusCode();
        if (percent is { } p) (await client.PutAsJsonAsync($"/api/books/{id}/progress", new { location = "x", percent = p })).EnsureSuccessStatusCode();
        return id;
    }

    private static async Task<Dictionary<string, List<string?>>> RowsAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>("/api/home")).GetProperty("rows").EnumerateArray()
            .ToDictionary(r => r.GetProperty("title").GetString()!, r => r.GetProperty("books").EnumerateArray().Select(b => b.GetProperty("title").GetString()).ToList());

    [Fact]
    public async Task Rows_show_what_to_read_next()
    {
        using var factory = new FolioFactory();
        var client = await JobTests.SignedIn(factory, "ann@example.com");
        await AddAsync(client, "Sea One", new { series = "Sea", seriesIndex = 1 }, 1);
        await AddAsync(client, "Sea Two", new { series = "Sea", seriesIndex = 2 });
        await AddAsync(client, "Sky One", new { series = "Sky", seriesIndex = 1 }, 1);
        await AddAsync(client, "Sky Two", new { series = "Sky", seriesIndex = 2 }, 0.5);
        await AddAsync(client, "Sky Three", new { series = "Sky", seriesIndex = 3 });
        await AddAsync(client, "Loved", new { tags = new[] { "Ghosts" }, rating = 5 }, 1);
        await AddAsync(client, "Haunted", new { tags = new[] { "ghosts" } });
        await AddAsync(client, "Spooky", new { tags = new[] { "Ghosts", "Old" } });
        var left = await AddAsync(client, "Left", null, 0.3);
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var longAgo = DateTimeOffset.UtcNow.AddDays(-60);
            await db.ReadingProgress.Where(p => p.BookId == left).ExecuteUpdateAsync(s => s.SetProperty(p => p.UpdatedAt, longAgo));
        }

        var rows = await RowsAsync(client);
        Assert.Equal(["Sky Two"], rows["Continue reading"]);
        Assert.Equal(["Sea Two"], rows["Next in series"]);           // not Sky: its second book is being read
        Assert.Equal(["Left"], rows["Forgotten books"]);
        Assert.Equal(["Haunted", "Spooky"], rows["Because you liked Loved"].Order());
        Assert.Equal("Left", rows["Recently added"][0]);
    }

    [Fact]
    public async Task Rows_can_be_ordered_hidden_and_filled_from_a_shelf()
    {
        using var factory = new FolioFactory { AllowRegistration = true };
        var ann = await JobTests.SignedIn(factory, "ann@example.com");
        var bob = await JobTests.SignedIn(factory, "bob@example.com");
        var book = await AddAsync(ann, "A Book", null, 0.5);
        async Task<Guid> ShelfAsync(HttpClient c) => (await (await c.PostAsJsonAsync("/api/shelves", new { name = "Summer" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        Guid mine = await ShelfAsync(ann), his = await ShelfAsync(bob);
        await ann.PutAsync($"/api/shelves/{mine}/books/{book}", null);

        (await ann.PutAsJsonAsync("/api/me/home", new { rows = new object[] { new { key = $"shelf:{mine}", on = true }, new { key = $"shelf:{his}", on = true }, new { key = "nonsense", on = true }, new { key = "added", on = false } } })).EnsureSuccessStatusCode();
        Assert.Equal(["Summer", "Continue reading"], (await RowsAsync(ann)).Keys);
        var choices = (await ann.GetFromJsonAsync<JsonElement>("/api/home")).GetProperty("choices").EnumerateArray().Select(c => c.GetProperty("key").GetString()).ToList();
        Assert.Equal([$"shelf:{mine}", "added", "continue", "next", "because", "forgotten"], choices);

        // A shelf that is deleted leaves the page with it.
        await ann.DeleteAsync($"/api/shelves/{mine}");
        Assert.Equal(["Continue reading"], (await RowsAsync(ann)).Keys);
        Assert.Equal(HttpStatusCode.BadRequest, (await ann.PutAsJsonAsync("/api/me/home", new { })).StatusCode);
    }

    [Fact]
    public async Task Home_page_opens_and_old_library_links_still_work()
    {
        using var factory = new FolioFactory();
        var client = await JobTests.SignedIn(factory, "ann@example.com");
        var web = factory.CreateClient();
        (await web.PostAsJsonAsync("/api/auth/login?useCookies=true", new { email = "ann@example.com", password = "Correct-horse-1" })).EnsureSuccessStatusCode();
        Assert.Contains("Welcome to Folio", await web.GetStringAsync("/"));
        await AddAsync(client, "A Book", null, 0.5);
        Assert.Contains("Continue reading", await web.GetStringAsync("/"));
        var old = await web.GetAsync("/?tag=x&sort=Series");
        Assert.Equal("/library?tag=x&sort=Series", old.RequestMessage!.RequestUri!.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, old.StatusCode);
    }
}
