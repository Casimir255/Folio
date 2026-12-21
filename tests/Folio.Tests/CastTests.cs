using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Folio.Tests;

/// <summary>Character voices: each reader keeps their own cast for a book.</summary>
public class CastTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    private static async Task<HttpClient> SignedIn(FolioFactory factory, string email)
    {
        var client = factory.CreateClient();
        (await client.PostAsJsonAsync("/api/auth/register", new { email, password = "Correct-horse-1" })).EnsureSuccessStatusCode();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password = "Correct-horse-1" });
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<Guid> Add(HttpClient client, string title)
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(TestEpub.Create(title)), "files", "b.epub" } };
        var res = await (await client.PostAsync("/api/books", form)).Content.ReadFromJsonAsync<List<JsonElement>>(Json);
        return res![0].GetProperty("bookId").GetGuid();
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    [Fact]
    public async Task Cast_round_trips_and_stays_private_to_each_reader()
    {
        using var factory = new FolioFactory { AllowRegistration = true };
        var mom = await SignedIn(factory, "mom@example.com");
        var kid = await SignedIn(factory, "kid@example.com");
        var id = await Add(mom, "Talky Book");

        Assert.Equal("{}", await mom.GetStringAsync($"/api/books/{id}/cast"));
        var cast = """{"enabled":true,"dialogue":"k:bm_george","characters":{"Anna":"k:af_heart"},"fixes":{"abc.12":"Anna"}}""";
        Assert.Equal(HttpStatusCode.NoContent, (await mom.PutAsync($"/api/books/{id}/cast", Body(cast))).StatusCode);
        var back = JsonDocument.Parse(await mom.GetStringAsync($"/api/books/{id}/cast")).RootElement;
        Assert.Equal("k:af_heart", back.GetProperty("characters").GetProperty("Anna").GetString());

        // Saving again replaces it.
        (await mom.PutAsync($"/api/books/{id}/cast", Body("""{"enabled":false}"""))).EnsureSuccessStatusCode();
        Assert.False(JsonDocument.Parse(await mom.GetStringAsync($"/api/books/{id}/cast")).RootElement.GetProperty("enabled").GetBoolean());

        // Someone who can't see the book can't read or write its cast.
        Assert.Equal(HttpStatusCode.NotFound, (await kid.GetAsync($"/api/books/{id}/cast")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await kid.PutAsync($"/api/books/{id}/cast", Body("{}"))).StatusCode);

        // Once shared, each reader has their own cast.
        (await mom.PatchAsJsonAsync($"/api/books/{id}", new { shared = true })).EnsureSuccessStatusCode();
        Assert.Equal("{}", await kid.GetStringAsync($"/api/books/{id}/cast"));
        (await kid.PutAsync($"/api/books/{id}/cast", Body("""{"enabled":true}"""))).EnsureSuccessStatusCode();
        Assert.False(JsonDocument.Parse(await mom.GetStringAsync($"/api/books/{id}/cast")).RootElement.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task Cast_rejects_bad_or_huge_settings()
    {
        using var factory = new FolioFactory();
        var me = await SignedIn(factory, "me@example.com");
        var id = await Add(me, "Book");

        Assert.Equal(HttpStatusCode.BadRequest, (await me.PutAsync($"/api/books/{id}/cast", Body("not json"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await me.PutAsync($"/api/books/{id}/cast", Body("[1,2]"))).StatusCode);
        var huge = "{\"x\":\"" + new string('a', 300_000) + "\"}";
        Assert.Equal(HttpStatusCode.BadRequest, (await me.PutAsync($"/api/books/{id}/cast", Body(huge))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await me.GetAsync($"/api/books/{Guid.NewGuid()}/cast")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().GetAsync($"/api/books/{id}/cast")).StatusCode);
    }

    [Fact]
    public async Task Listening_defaults_follow_the_account()
    {
        using var factory = new FolioFactory { AllowRegistration = true };
        var me = await SignedIn(factory, "me@example.com");
        var other = await SignedIn(factory, "other@example.com");

        Assert.Equal("{}", await me.GetStringAsync("/api/me/listen"));
        (await me.PutAsync("/api/me/listen", Body("""{"voice":"k:bm_george","speed":1.25,"castOn":true}"""))).EnsureSuccessStatusCode();

        // A new sign-in (another device) sees the same defaults; other people don't.
        var login = await factory.CreateClient().PostAsJsonAsync("/api/auth/login", new { email = "me@example.com", password = "Correct-horse-1" });
        var again = factory.CreateClient();
        again.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString());
        var d = JsonDocument.Parse(await again.GetStringAsync("/api/me/listen")).RootElement;
        Assert.Equal("k:bm_george", d.GetProperty("voice").GetString());
        Assert.Equal(1.25, d.GetProperty("speed").GetDouble());
        Assert.Equal("{}", await other.GetStringAsync("/api/me/listen"));

        Assert.Equal(HttpStatusCode.BadRequest, (await me.PutAsync("/api/me/listen", Body("\"text\""))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await me.PutAsync("/api/me/listen", Body("{\"x\":\"" + new string('a', 20_000) + "\"}"))).StatusCode);
    }
}
