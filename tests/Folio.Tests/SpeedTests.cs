using System.Net.Http.Json;
using System.Text.Json;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Services;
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

    [Fact]
    public async Task Packed_passages_rank_books_as_the_full_vectors_do()
    {
        using var factory = new FolioFactory();
        _ = factory.CreateClient();
        var index = factory.Services.GetRequiredService<VectorIndex>();
        var random = new Random(7);
        float[] Unit(float[]? near = null, float pull = 0)
        {
            var v = new float[384];
            for (var i = 0; i < v.Length; i++) v[i] = (float)(random.NextDouble() - 0.5) + (near is null ? 0 : near[i] * pull);
            return Vectors.Normalize(v);
        }
        var query = Unit();
        var exact = new Dictionary<Guid, (double Score, string? Snippet)>();
        Guid Book(ApplicationDbContext db, int n)
        {
            var book = new Book { OwnerId = "u", Title = $"Book {n}", FileName = $"{n}.epub", Sha256 = n.ToString("x64") };
            db.Books.Add(book);
            // Some books lean toward the query, so the scores spread out as real ones do.
            var whole = Unit(query, n % 5 * 0.4f);
            db.BookVectors.Add(new BookVector { BookId = book.Id, Ordinal = -1, Model = "m", Vector = Vectors.ToBytes(whole) });
            var best = (Score: (double)Vectors.Dot(query, whole) * 0.9f, Snippet: (string?)null);
            for (var i = 0; i < 40; i++)
            {
                var v = Unit(query, (n + i) % 7 * 0.3f);
                db.BookVectors.Add(new BookVector { BookId = book.Id, Ordinal = i, Model = "m", Vector = Vectors.ToBytes(v), Snippet = $"book {n} passage {i}", Href = $"c{i}.xhtml", Chapter = $"Chapter {i}" });
                if (Vectors.Dot(query, v) > best.Score) best = (Vectors.Dot(query, v), $"book {n} passage {i}");
            }
            exact[book.Id] = best;
            return book.Id;
        }
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            for (var n = 0; n < 30; n++) Book(db, n);
            await db.SaveChangesAsync();
        }

        async Task CheckAsync()
        {
            var hits = await index.SearchAsync("m", query, exact.Keys, 10, default);
            var want = exact.OrderByDescending(e => e.Value.Score).Take(10).ToList();
            Assert.Equal(want.Select(e => e.Key), hits.Select(h => h.BookId));
            for (var i = 0; i < hits.Count; i++)
            {
                Assert.Equal(want[i].Value.Score, hits[i].Score, 0.002);
                Assert.Equal(want[i].Value.Snippet, hits[i].Snippet);
            }
        }
        await CheckAsync();
        Assert.Equal(30, (await index.EmbeddedAsync("m", default)).Count);

        // A book read later joins without the rest being loaded again, and answers kept for the old library are let go.
        var before = await index.BooksAsync("m", default);
        Guid added;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            added = Book(db, 104);
            await db.SaveChangesAsync();
        }
        await index.RefreshAsync("m", added, default);
        var after = await index.BooksAsync("m", default);
        Assert.NotSame(before, after);
        Assert.Equal(31, after.Count);
        Assert.Same(before.Values.First(), after[before.Keys.First()]);
        await CheckAsync();
    }
}
