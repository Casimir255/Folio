using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Folio.Web.Services;

namespace Folio.Tests;

/// <summary>The library by series and by author, and which books of a series are missing.</summary>
public class SeriesTests
{
    private static async Task<Guid> AddAsync(HttpClient client, string title, string author, string? series, double? number)
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(TestEpub.Create(title, author)), "files", title + ".epub" } };
        var id = (await (await client.PostAsync("/api/books", form)).Content.ReadFromJsonAsync<JsonElement>())[0].GetProperty("bookId").GetGuid();
        if (series is not null) (await client.PatchAsJsonAsync($"/api/books/{id}", new { series, seriesIndex = number })).EnsureSuccessStatusCode();
        return id;
    }

    private static List<double> Missing(JsonElement series) =>
        series.GetProperty("entries").EnumerateArray().Where(e => e.GetProperty("book").ValueKind == JsonValueKind.Null).Select(e => e.GetProperty("number").GetDouble()).ToList();

    [Fact]
    public async Task A_series_is_in_order_shows_gaps_and_knows_what_to_read_next()
    {
        using var factory = new FolioFactory();
        var client = await JobTests.SignedIn(factory, "ann@example.com");
        await AddAsync(client, "Fourth", "Ann Lee", "saltmarsh ", 4);
        var second = await AddAsync(client, "Second", "Ann Lee", "Saltmarsh", 2);
        var first = await AddAsync(client, "First", "Ann Lee, Bo Dunn", "Saltmarsh", 1);
        await AddAsync(client, "Prequel", "Ann Lee", "Saltmarsh", 0.5);
        await AddAsync(client, "Alone", "Bo Dunn", null, null);

        var all = await client.GetFromJsonAsync<JsonElement>("/api/series");
        Assert.Equal("Saltmarsh", Assert.Single(all.EnumerateArray()).GetProperty("name").GetString());

        var s = await client.GetFromJsonAsync<JsonElement>("/api/series?name=SALTMARSH");
        Assert.Equal([0.5, 1, 2, 3, 4], s.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("number").GetDouble()));
        Assert.Equal([3], Missing(s));

        // Finished the first: the second is next, not the prequel that was skipped.
        (await client.PutAsJsonAsync($"/api/books/{first}/progress", new { location = "x", percent = 1.0 })).EnsureSuccessStatusCode();
        s = await client.GetFromJsonAsync<JsonElement>("/api/series?name=Saltmarsh");
        Assert.Equal(second, s.GetProperty("next").GetProperty("id").GetGuid());

        var authors = await client.GetFromJsonAsync<JsonElement>("/api/authors");
        Assert.Equal(["Bo Dunn", "Ann Lee"], authors.EnumerateArray().Select(a => a.GetProperty("name").GetString()));
        Assert.Equal(2, authors[0].GetProperty("books").GetArrayLength());

        var web = factory.CreateClient();   // pages use the cookie
        (await web.PostAsJsonAsync("/api/auth/login?useCookies=true", new { email = "ann@example.com", password = "Correct-horse-1" })).EnsureSuccessStatusCode();
        Assert.Contains("Not in your library: book 3.", await web.GetStringAsync("/series?name=Saltmarsh"));
        foreach (var url in new[] { "/series", "/series?name=Saltmarsh", "/authors", "/authors?name=Ann%20Lee", $"/books/{first}" })
            Assert.Equal(HttpStatusCode.OK, (await web.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await web.GetAsync("/series?name=Nothing")).StatusCode);
    }

    [Fact]
    public async Task Open_library_fills_in_the_missing_books()
    {
        string? asked = null;
        var answer = """
            {"docs":[
              {"key":"/works/OL1W","title":"First","series_name":["Saltmarsh"],"series_position":["1"]},
              {"key":"/works/OL2W","title":"Second","series_name":["Saltmarsh"],"series_position":["2"],"first_publish_year":2001},
              {"key":"/works/OL9W","title":"Second (copy)","series_name":["Saltmarsh"],"series_position":["2"],"cover_i":77},
              {"key":"/works/OL3W","title":"Third","series_name":["Other", "The Saltmarsh Series"],"series_position":["8","3"]},
              {"key":"/works/OL4W","title":"Elsewhere","series_name":["Saltmarsh Mysteries"],"series_position":["5"]},
              {"key":"/works/OL5W","title":"Box set","series_name":["Saltmarsh"],"series_position":["1-3"]},
              {"key":"javascript:alert(1)","title":"Bad","series_name":["Saltmarsh"],"series_position":["6"]}
            ]}
            """;
        var status = HttpStatusCode.OK;
        using var factory = new FolioFactory
        {
            Web = r => { asked = Uri.UnescapeDataString(r.RequestUri!.Query); return new HttpResponseMessage(status) { Content = new StringContent(answer, Encoding.UTF8, "application/json") }; },
        };
        var client = await JobTests.SignedIn(factory, "ann@example.com");
        // No number of its own, but the title says which one it is.
        await AddAsync(client, "First", "Ann Lee", "Saltmarsh", null);
        await client.GetAsync("/api/series?name=Saltmarsh");
        Assert.Null(asked); // looking at the page asks nobody

        var s = await (await client.PostAsJsonAsync("/api/series/check", new { name = "Saltmarsh" })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("series_name:\"Saltmarsh\" author_name:\"Ann Lee\"", asked);
        Assert.Equal([2, 3], Missing(s));
        Assert.Equal(77, s.GetProperty("entries")[0].GetProperty("coverId").GetInt64());

        // A failed check says so and keeps the last answer.
        status = HttpStatusCode.ServiceUnavailable;
        Assert.Equal(HttpStatusCode.BadGateway, (await client.PostAsJsonAsync("/api/series/check", new { name = "Saltmarsh" })).StatusCode);
        Assert.Equal([2, 3], Missing(await client.GetFromJsonAsync<JsonElement>("/api/series?name=Saltmarsh")));
    }

    [Theory]
    [InlineData(new double[] { 3 }, "3")]
    [InlineData(new double[] { 12, 3, 7, 8, 9, 10, 11 }, "3, 7–12")]
    [InlineData(new double[] { 1, 2, 4.5 }, "1, 2, 4.5")]
    public void Missing_numbers_read_as_ranges(double[] numbers, string expected) => Assert.Equal(expected, SeriesService.Ranges(numbers));
}
