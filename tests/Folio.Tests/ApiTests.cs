using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Folio.Web.Api;
using Folio.Web.Services;

namespace Folio.Tests;

public class ApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    private static async Task<HttpClient> SignedInClient(FolioFactory factory, string email = "reader@example.com")
    {
        var client = factory.CreateClient();
        var reg = await client.PostAsJsonAsync("/api/auth/register", new { email, password = "Correct-horse-1" });
        Assert.Equal(HttpStatusCode.OK, reg.StatusCode);
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password = "Correct-horse-1" });
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static async Task<HttpResponseMessage> Upload(HttpClient client, byte[] epub, string name = "book.epub")
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(epub);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/epub+zip");
        form.Add(file, "files", name);
        return await client.PostAsync("/api/books", form);
    }

    [Fact]
    public async Task Upload_reads_metadata_and_cover_then_lists_book()
    {
        using var factory = new FolioFactory();
        var client = await SignedInClient(factory);

        var res = await Upload(client, TestEpub.Create("Moby Test", "Herman Test"));
        res.EnsureSuccessStatusCode();
        var results = await res.Content.ReadFromJsonAsync<List<JsonElement>>(Json);
        Assert.Equal("Added", results![0].GetProperty("status").GetString());

        var books = await client.GetFromJsonAsync<List<BookDto>>("/api/books", Json);
        var book = Assert.Single(books!);
        Assert.Equal("Moby Test", book.Title);
        Assert.Equal("Herman Test", book.Authors);
        Assert.Equal("Test Press", book.Publisher);
        Assert.Equal("A short book for tests.", book.Description);
        Assert.True(book.HasCover);

        var cover = await client.GetAsync($"/api/books/{book.Id}/cover");
        Assert.Equal("image/png", cover.Content.Headers.ContentType?.MediaType);

        var file = await client.GetAsync($"/api/books/{book.Id}/file");
        Assert.Equal("application/epub+zip", file.Content.Headers.ContentType?.MediaType);
        Assert.True((await file.Content.ReadAsByteArrayAsync()).Length > 100);
    }

    [Fact]
    public async Task Duplicate_and_invalid_files_are_not_added()
    {
        using var factory = new FolioFactory();
        var client = await SignedInClient(factory);
        var epub = TestEpub.Create();

        (await Upload(client, epub)).EnsureSuccessStatusCode();
        var dup = await (await Upload(client, epub)).Content.ReadFromJsonAsync<List<JsonElement>>(Json);
        Assert.Equal("Duplicate", dup![0].GetProperty("status").GetString());

        var junk = await (await Upload(client, "not a zip"u8.ToArray())).Content.ReadFromJsonAsync<List<JsonElement>>(Json);
        Assert.Equal("Rejected", junk![0].GetProperty("status").GetString());

        var pdf = await (await Upload(client, TestEpub.Create(), "book.pdf")).Content.ReadFromJsonAsync<List<JsonElement>>(Json);
        Assert.Equal("Rejected", pdf![0].GetProperty("status").GetString());

        Assert.Single((await client.GetFromJsonAsync<List<BookDto>>("/api/books", Json))!);
    }

    [Fact]
    public async Task Progress_is_saved_and_shown_in_list()
    {
        using var factory = new FolioFactory();
        var client = await SignedInClient(factory);
        await Upload(client, TestEpub.Create());
        var book = (await client.GetFromJsonAsync<List<BookDto>>("/api/books", Json))![0];

        var put = await client.PutAsJsonAsync($"/api/books/{book.Id}/progress", new { location = "epubcfi(/6/2!/4/2/1:0)", percent = 0.42 });
        put.EnsureSuccessStatusCode();

        var progress = await client.GetFromJsonAsync<ProgressDto>($"/api/books/{book.Id}/progress", Json);
        Assert.Equal("epubcfi(/6/2!/4/2/1:0)", progress!.Location);
        Assert.Equal(0.42, progress.Percent, 3);

        var listed = (await client.GetFromJsonAsync<List<BookDto>>("/api/books", Json))![0];
        Assert.Equal(0.42, listed.Percent, 3);
        Assert.NotNull(listed.LastReadAt);
    }

    [Fact]
    public async Task Users_cannot_see_each_others_books()
    {
        using var factory = new FolioFactory { AllowRegistration = true };
        var alice = await SignedInClient(factory, "alice@example.com");
        var bob = await SignedInClient(factory, "bob@example.com");
        await Upload(alice, TestEpub.Create());
        var book = (await alice.GetFromJsonAsync<List<BookDto>>("/api/books", Json))![0];

        Assert.Empty((await bob.GetFromJsonAsync<List<BookDto>>("/api/books", Json))!);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/api/books/{book.Id}/file")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.DeleteAsync($"/api/books/{book.Id}")).StatusCode);
    }

    [Fact]
    public async Task Delete_removes_book()
    {
        using var factory = new FolioFactory();
        var client = await SignedInClient(factory);
        await Upload(client, TestEpub.Create());
        var book = (await client.GetFromJsonAsync<List<BookDto>>("/api/books", Json))![0];

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/books/{book.Id}")).StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<List<BookDto>>("/api/books", Json))!);
        Assert.False(File.Exists(Path.Combine(factory.DataPath, "books", $"{book.Id:N}.epub")));
    }

    [Fact]
    public async Task Registration_closes_after_first_account()
    {
        using var factory = new FolioFactory();
        await SignedInClient(factory);
        var second = await factory.CreateClient().PostAsJsonAsync("/api/auth/register", new { email = "x@example.com", password = "Correct-horse-1" });
        Assert.Equal(HttpStatusCode.Forbidden, second.StatusCode);
    }

    [Fact]
    public async Task Api_requires_sign_in_and_cookie_writes_need_csrf_token()
    {
        using var factory = new FolioFactory();
        var anon = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/books")).StatusCode);

        // Cookie sign-in, then a write without the antiforgery header.
        var cookieClient = factory.CreateClient();
        await cookieClient.PostAsJsonAsync("/api/auth/register", new { email = "c@example.com", password = "Correct-horse-1" });
        (await cookieClient.PostAsJsonAsync("/api/auth/login?useCookies=true", new { email = "c@example.com", password = "Correct-horse-1" })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await cookieClient.GetAsync("/api/books")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload(cookieClient, TestEpub.Create())).StatusCode);
    }

    [Fact]
    public async Task Library_page_redirects_to_login_when_signed_out()
    {
        using var factory = new FolioFactory();
        var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        var res = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
        Assert.Contains("/Identity/Account/Login", res.Headers.Location!.ToString());
    }
}
