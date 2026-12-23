using System.Net.Http.Json;
using System.Text.Json;
using Folio.Web.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Folio.Tests;

/// <summary>Things that keep Folio light: smaller answers, fewer queries, smaller files.</summary>
public class SpeedTests
{
    [Fact]
    public async Task Pages_and_api_answers_are_compressed_when_the_browser_asks()
    {
        using var factory = new FolioFactory();
        var client = await JobTests.SignedIn(factory, "reader@example.com");

        foreach (var path in new[] { "/api/books", "/api/shelves" })
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.AcceptEncoding.ParseAdd("gzip");
            var res = await client.SendAsync(request);
            res.EnsureSuccessStatusCode();
            Assert.Contains("gzip", res.Content.Headers.ContentEncoding);
        }

        // Without the header nothing changes.
        var plain = await client.GetAsync("/api/books");
        Assert.Empty(plain.Content.Headers.ContentEncoding);
        Assert.Equal(System.Text.Json.JsonValueKind.Array, (await plain.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).ValueKind);
    }

    [Fact]
    public async Task The_search_index_knows_which_rows_are_each_books()
    {
        using var factory = new FolioFactory();
        var client = await JobTests.SignedIn(factory, "reader@example.com");
        var one = await JobTests.Add(client, JobTests.Novel("The lighthouse keeper waited.", "A storm came in."), "one.epub");
        var two = await JobTests.Add(client, JobTests.Novel("The lighthouse was dark.", "Nobody came."), "two.epub");
        await factory.WaitForJobsAsync();

        async Task<(long Text, long Rows, long Stray)> CountsAsync()
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            return (await db.Database.SqlQueryRaw<long>("SELECT count(*) AS Value FROM BookText").SingleAsync(),
                await db.Database.SqlQueryRaw<long>("SELECT count(*) AS Value FROM BookTextRows").SingleAsync(),
                await db.Database.SqlQueryRaw<long>("SELECT count(*) AS Value FROM BookText t LEFT JOIN BookTextRows r ON r.RowId = t.rowid WHERE r.BookId IS NOT t.BookId").SingleAsync());
        }
        var before = await CountsAsync();
        Assert.True(before.Text > 0);
        Assert.Equal(before.Text, before.Rows);
        Assert.Equal(0, before.Stray);

        // Searching inside one book finds only that book's text.
        var inOne = await client.GetFromJsonAsync<JsonElement>($"/api/books/{one}/search?q=lighthouse");
        Assert.True(inOne.GetArrayLength() > 0);
        Assert.All(inOne.EnumerateArray(), h => Assert.Equal(one, h.GetProperty("bookId").GetGuid()));
        Assert.Equal(2, (await client.GetFromJsonAsync<JsonElement>("/api/search?q=lighthouse")).GetArrayLength());

        // Removing a book removes its rows and leaves the other book's alone.
        (await client.DeleteAsync($"/api/books/{one}")).EnsureSuccessStatusCode();
        var after = await CountsAsync();
        Assert.True(after.Text > 0 && after.Text < before.Text);
        Assert.Equal(after.Text, after.Rows);
        Assert.Equal(0, after.Stray);
        Assert.Equal(1, (await client.GetFromJsonAsync<JsonElement>("/api/search?q=lighthouse")).GetArrayLength());
        Assert.True((await client.GetFromJsonAsync<JsonElement>($"/api/books/{two}/search?q=lighthouse")).GetArrayLength() > 0);
    }
}
