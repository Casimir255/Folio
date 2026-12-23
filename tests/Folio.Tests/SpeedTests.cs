using System.Net.Http.Json;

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
}
