using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Folio.Web.Api;
using Folio.Web.Pages.Shared;
using Folio.Web.Services;

namespace Folio.Tests;

/// <summary>Accounts and safety, everyday tools, stats and shelf decor.</summary>
public class AccountsAndStatsTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
    private const string Password = "Correct-horse-1";

    private static async Task<HttpClient> SignedIn(FolioFactory factory, string email, bool register = true)
    {
        var client = factory.CreateClient();
        if (register) (await client.PostAsJsonAsync("/api/auth/register", new { email, password = Password })).EnsureSuccessStatusCode();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password = Password });
        login.EnsureSuccessStatusCode();
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>A client signed in with the cookie, as the web pages are.</summary>
    private static async Task<HttpClient> Web(FolioFactory factory, string email)
    {
        var web = factory.CreateClient();
        (await web.PostAsJsonAsync("/api/auth/login?useCookies=true", new { email, password = Password })).EnsureSuccessStatusCode();
        return web;
    }

    private static async Task<BookDto> Add(HttpClient client, byte[] file, string name)
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(file), "files", name } };
        var res = await (await client.PostAsync("/api/books", form)).Content.ReadFromJsonAsync<List<JsonElement>>(Json);
        var id = res![0].GetProperty("bookId").GetGuid();
        return (await client.GetFromJsonAsync<BookDto>($"/api/books/{id}", Json))!;
    }

    [Fact]
    public async Task First_user_is_admin_and_can_manage_others()
    {
        using var factory = new FolioFactory();
        var admin = await SignedIn(factory, "owner@example.com");

        // Registration closes after the first account; the admin adds people instead.
        var anon = factory.CreateClient();
        Assert.NotEqual(HttpStatusCode.OK, (await anon.PostAsJsonAsync("/api/auth/register", new { email = "x@example.com", password = Password })).StatusCode);

        var created = await admin.PostAsJsonAsync("/api/admin/users", new { email = "kid@example.com", password = Password, isAdmin = false });
        Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
        var kid = await SignedIn(factory, "kid@example.com", register: false);

        // A regular user can't reach the admin API.
        Assert.Equal(HttpStatusCode.Forbidden, (await kid.GetAsync("/api/admin/users")).StatusCode);

        var users = (await admin.GetFromJsonAsync<List<AdminUserDto>>("/api/admin/users", Json))!;
        Assert.Equal(2, users.Count);
        Assert.True(users.Single(u => u.Email == "owner@example.com").IsAdmin);
        var kidId = users.Single(u => u.Email == "kid@example.com").Id;

        // Opening registration from the admin page lets people sign up.
        (await admin.PutAsJsonAsync("/api/admin/settings", new { allowRegistration = true })).EnsureSuccessStatusCode();
        Assert.True((await anon.PostAsJsonAsync("/api/auth/register", new { email = "friend@example.com", password = Password })).IsSuccessStatusCode);

        // Locking stops sign-in.
        (await admin.PutAsJsonAsync($"/api/admin/users/{kidId}/lock", new { locked = true })).EnsureSuccessStatusCode();
        Assert.False((await anon.PostAsJsonAsync("/api/auth/login", new { email = "kid@example.com", password = Password })).IsSuccessStatusCode);

        // The admin can't remove their own admin rights (there would be nobody left to manage the server).
        var ownerId = users.Single(u => u.Email == "owner@example.com").Id;
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"/api/admin/users/{ownerId}/admin", new { isAdmin = false })).StatusCode);

        (await admin.DeleteAsync($"/api/admin/users/{kidId}")).EnsureSuccessStatusCode();
        Assert.DoesNotContain((await admin.GetFromJsonAsync<List<AdminUserDto>>("/api/admin/users", Json))!, u => u.Id == kidId);
    }

    [Fact]
    public async Task Shared_books_are_readable_by_family_with_private_progress()
    {
        using var factory = new FolioFactory { AllowRegistration = true };
        var mom = await SignedIn(factory, "mom@example.com");
        var kid = await SignedIn(factory, "kid@example.com");
        var book = await Add(mom, TestEpub.Create("Family Book", "Some Author"), "f.epub");

        Assert.Equal(HttpStatusCode.NotFound, (await kid.GetAsync($"/api/books/{book.Id}")).StatusCode);
        (await mom.PatchAsJsonAsync($"/api/books/{book.Id}", new { shared = true })).EnsureSuccessStatusCode();

        var seen = (await kid.GetFromJsonAsync<BookDto>($"/api/books/{book.Id}", Json))!;
        Assert.False(seen.Mine);
        Assert.Equal("mom@example.com", seen.SharedBy);
        Assert.Equal(HttpStatusCode.OK, (await kid.GetAsync($"/api/books/{book.Id}/file")).StatusCode);

        (await kid.PutAsJsonAsync($"/api/books/{book.Id}/progress", new { location = "x", percent = 0.5 })).EnsureSuccessStatusCode();
        Assert.Equal(0.5, (await kid.GetFromJsonAsync<BookDto>($"/api/books/{book.Id}", Json))!.Percent);
        Assert.Equal(0, (await mom.GetFromJsonAsync<BookDto>($"/api/books/{book.Id}", Json))!.Percent);

        // Only the owner can change or delete it.
        Assert.Equal(HttpStatusCode.NotFound, (await kid.PatchAsJsonAsync($"/api/books/{book.Id}", new { title = "Mine now" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await kid.DeleteAsync($"/api/books/{book.Id}")).StatusCode);
    }

    [Fact]
    public async Task Bulk_edits_tag_shelve_and_finish_many_books()
    {
        using var factory = new FolioFactory();
        var client = await SignedIn(factory, "me@example.com");
        var a = await Add(client, TestEpub.Create("One", "A"), "1.epub");
        var b = await Add(client, TestEpub.Create("Two", "B"), "2.epub");
        var shelf = (await (await client.PostAsJsonAsync("/api/shelves", new { name = "Pile" })).Content.ReadFromJsonAsync<ShelfDto>(Json))!;
        var ids = new[] { a.Id, b.Id };

        (await client.PostAsJsonAsync("/api/books/bulk", new { bookIds = ids, action = "addTag", tag = "summer" })).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/api/books/bulk", new { bookIds = ids, action = "addToShelf", shelfId = shelf.Id })).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/api/books/bulk", new { bookIds = ids, action = "markFinished" })).EnsureSuccessStatusCode();

        var books = (await client.GetFromJsonAsync<List<BookDto>>("/api/books", Json))!;
        Assert.All(books, x => Assert.Contains("summer", x.Tags));
        Assert.All(books, x => Assert.Contains(shelf.Id, x.ShelfIds));
        Assert.All(books, x => Assert.Equal(ReadStatus.Finished, x.Status));

        var stats = (await client.GetFromJsonAsync<ReadingStats>("/api/stats", Json))!;
        Assert.Equal(2, stats.FinishedThisYear);
    }

    [Fact]
    public async Task Duplicates_are_found_and_merged_keeping_progress_and_tags()
    {
        using var factory = new FolioFactory();
        var client = await SignedIn(factory, "me@example.com");
        var keep = await Add(client, TestEpub.Create("Same Story", "Pat Lee"), "a.epub");
        var extra = await Add(client, TestEpub.Create("Same Story", "Pat Lee", salt: "second copy"), "b.epub");
        Assert.NotEqual(keep.Id, extra.Id);
        await client.PatchAsJsonAsync($"/api/books/{extra.Id}", new { tags = new[] { "favorite" } });
        await client.PutAsJsonAsync($"/api/books/{extra.Id}/progress", new { location = "loc", percent = 0.4 });

        var groups = (await client.GetFromJsonAsync<List<DuplicateGroup>>("/api/duplicates", Json))!;
        var group = Assert.Single(groups);
        Assert.Equal(2, group.Books.Count);

        (await client.PostAsJsonAsync("/api/duplicates/merge", new { keepId = keep.Id, mergeIds = new[] { extra.Id } })).EnsureSuccessStatusCode();
        var books = (await client.GetFromJsonAsync<List<BookDto>>("/api/books", Json))!;
        var merged = Assert.Single(books);
        Assert.Equal(keep.Id, merged.Id);
        Assert.Contains("favorite", merged.Tags);
        Assert.Equal(0.4, merged.Percent);
        Assert.Empty((await client.GetFromJsonAsync<List<DuplicateGroup>>("/api/duplicates", Json))!);
    }

    [Fact]
    public async Task Library_export_and_admin_backups_contain_the_books()
    {
        using var factory = new FolioFactory();
        var client = await SignedIn(factory, "me@example.com");
        await Add(client, TestEpub.Create("Exported", "Ex Author"), "e.epub");

        var export = await client.GetAsync("/api/export.zip");
        export.EnsureSuccessStatusCode();
        using (var zip = new ZipArchive(await export.Content.ReadAsStreamAsync()))
        {
            Assert.Contains(zip.Entries, e => e.FullName.EndsWith("Ex Author - Exported.epub"));
            Assert.Contains(zip.Entries, e => e.FullName == "library.json");
        }

        var backup = await client.PostAsync("/api/admin/backups", null);
        backup.EnsureSuccessStatusCode();
        var list = await client.GetFromJsonAsync<JsonElement>("/api/admin/backups");
        Assert.True(list.GetArrayLength() >= 1);

        var full = await client.GetAsync("/api/admin/backup.zip");
        full.EnsureSuccessStatusCode();
        using var archive = new ZipArchive(await full.Content.ReadAsStreamAsync());
        Assert.Contains(archive.Entries, e => e.FullName == "folio.db");
        Assert.Contains(archive.Entries, e => e.FullName.StartsWith("books/"));
    }

    [Fact]
    public async Task Reading_time_builds_stats_streaks_and_goal()
    {
        using var factory = new FolioFactory { AllowRegistration = true };
        var client = await SignedIn(factory, "me@example.com");
        var book = await Add(client, TestEpub.Create("Timed Read", "Clock Person"), "t.epub");
        await client.PatchAsJsonAsync($"/api/books/{book.Id}", new { tags = new[] { "mystery" } });

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        string D(int daysAgo) => today.AddDays(-daysAgo).ToString("yyyy-MM-dd");
        foreach (var (ago, seconds) in new[] { (0, 600), (0, 300), (1, 800), (2, 90), (5, 700) })
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync($"/api/books/{book.Id}/activity", new { seconds, pages = 3, date = D(ago) })).StatusCode);

        // Too-big heartbeats are capped, and implausible dates fall back to today.
        await client.PostAsJsonAsync($"/api/books/{book.Id}/activity", new { seconds = 99999, pages = 0, date = "1999-01-01" });

        var stats = (await client.GetFromJsonAsync<ReadingStats>("/api/stats?tz=UTC", Json))!;
        Assert.Equal(3, stats.CurrentStreak);
        Assert.Equal(3, stats.LongestStreak);
        Assert.Equal(30, stats.Last30Days.Count);
        Assert.Equal(600 + 300 + StatsService.MaxSecondsPerCall, stats.Last30Days[^1].Seconds);
        Assert.Equal(800, stats.Last30Days[^2].Seconds);
        Assert.Equal("Clock Person", Assert.Single(stats.TopAuthors).Name);
        Assert.Equal("mystery", Assert.Single(stats.TopTags).Name);

        (await client.PutAsJsonAsync("/api/stats/goal", new { yearlyGoal = 12 })).EnsureSuccessStatusCode();
        (await client.PutAsJsonAsync($"/api/books/{book.Id}/progress", new { location = "end", percent = 1.0 })).EnsureSuccessStatusCode();
        stats = (await client.GetFromJsonAsync<ReadingStats>("/api/stats?tz=UTC", Json))!;
        Assert.Equal(12, stats.Goal);
        Assert.Equal(1, stats.FinishedThisYear);
        Assert.Equal(book.Id, Assert.Single(stats.Finished).Id);

        // Another user's book can't be logged against, and their stats are separate.
        var other = await SignedIn(factory, "other@example.com");
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync($"/api/books/{book.Id}/activity", new { seconds = 60, pages = 1, date = D(0) })).StatusCode);
        Assert.Equal(0, (await other.GetFromJsonAsync<ReadingStats>("/api/stats", Json))!.SecondsAllTime);

        var page = await (await Web(factory, "me@example.com")).GetAsync("/stats");
        page.EnsureSuccessStatusCode();
        Assert.Contains("Reading stats", await page.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData(12, "lights")]
    [InlineData(1, "snow")]
    [InlineData(4, "flowers")]
    [InlineData(7, "plants")]
    [InlineData(10, "autumn")]
    public void Seasonal_decor_follows_the_month(int month, string expected) =>
        Assert.Equal(expected, BookcaseModel.ResolveDecor("auto", new DateTime(2026, month, 15)));

    [Fact]
    public async Task Shelves_keep_their_decor_choice()
    {
        using var factory = new FolioFactory();
        var client = await SignedIn(factory, "me@example.com");
        var shelf = (await (await client.PostAsJsonAsync("/api/shelves", new { name = "Cozy", decor = "candles" })).Content.ReadFromJsonAsync<ShelfDto>(Json))!;
        Assert.Equal("candles", shelf.Decor);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PatchAsJsonAsync($"/api/shelves/{shelf.Id}", new { decor = "fireworks" })).StatusCode);
        var patched = await client.PatchAsJsonAsync($"/api/shelves/{shelf.Id}", new { decor = "none" });
        Assert.Equal("none", (await patched.Content.ReadFromJsonAsync<ShelfDto>(Json))!.Decor);

        var book = await Add(client, TestEpub.Create("Decor Test", "D"), "d.epub");
        await client.PutAsync($"/api/shelves/{shelf.Id}/books/{book.Id}", null);
        await client.PatchAsJsonAsync($"/api/shelves/{shelf.Id}", new { decor = "plants" });
        var html = await (await Web(factory, "me@example.com")).GetStringAsync($"/shelves/{shelf.Id}");
        Assert.Contains("decor-plants", html);
        Assert.Contains("ornament-plants", html);
    }
}
