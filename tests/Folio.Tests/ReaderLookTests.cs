using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Folio.Web.Services;

namespace Folio.Tests;

/// <summary>Reader presets and people's own fonts.</summary>
public class ReaderLookTests
{
    private static ByteArrayContent Font(int size = 64)
    {
        var bytes = new byte[size];
        "wOF2"u8.CopyTo(bytes);
        return new ByteArrayContent(bytes);
    }

    [Fact]
    public async Task Presets_are_kept_per_account()
    {
        using var factory = new FolioFactory { AllowRegistration = true };
        var ann = await JobTests.SignedIn(factory, "ann@example.com");
        var bob = await JobTests.SignedIn(factory, "bob@example.com");
        Assert.Equal("{}", await ann.GetStringAsync("/api/me/reader"));

        var saved = new { presets = new[] { new { name = "Evening", settings = new { theme = "black" } } } };
        (await ann.PutAsJsonAsync("/api/me/reader", saved)).EnsureSuccessStatusCode();
        // Reader settings and listening settings share a row; one must not wipe the other.
        (await ann.PutAsJsonAsync("/api/me/listen", new { speed = 1.5 })).EnsureSuccessStatusCode();

        Assert.Contains("Evening", await ann.GetStringAsync("/api/me/reader"));
        Assert.Equal("{}", await bob.GetStringAsync("/api/me/reader"));
        Assert.Equal(HttpStatusCode.BadRequest, (await ann.PutAsJsonAsync("/api/me/reader", new[] { 1, 2 })).StatusCode);
    }

    [Fact]
    public async Task Fonts_are_private_checked_and_removed()
    {
        using var factory = new FolioFactory { AllowRegistration = true };
        var ann = await JobTests.SignedIn(factory, "ann@example.com");
        var bob = await JobTests.SignedIn(factory, "bob@example.com");

        var refused = await ann.PostAsync("/api/me/fonts?name=evil.woff2", new ByteArrayContent("<html>not a font</html>"u8.ToArray()));
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ann.PostAsync("/api/me/fonts?name=big.woff2", Font(ReaderFonts.MaxBytes + 1))).StatusCode);

        var added = await (await ann.PostAsync("/api/me/fonts?name=My_Serif-Bold.woff2", Font())).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("My Serif Bold", added.GetProperty("name").GetString());
        var url = $"/api/me/fonts/{added.GetProperty("id").GetGuid()}";
        var file = await ann.GetAsync(url);
        Assert.Equal("font/woff2", file.Content.Headers.ContentType!.MediaType);

        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.DeleteAsync(url)).StatusCode);
        Assert.Equal(0, (await bob.GetFromJsonAsync<JsonElement>("/api/me/fonts")).GetArrayLength());

        Assert.Equal(HttpStatusCode.NoContent, (await ann.DeleteAsync(url)).StatusCode);
        Assert.Empty(Directory.GetFiles(Path.Combine(factory.DataPath, "fonts")));
    }

    [Fact]
    public async Task Fonts_are_in_the_full_backup_and_go_with_the_account()
    {
        using var factory = new FolioFactory { AllowRegistration = true };
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        var bob = await JobTests.SignedIn(factory, "bob@example.com");
        (await bob.PostAsync("/api/me/fonts?name=a.woff2", Font())).EnsureSuccessStatusCode();

        using (var zip = new ZipArchive(await admin.GetStreamAsync("/api/admin/backup.zip")))
            Assert.Single(zip.Entries, e => e.FullName.StartsWith("fonts/"));

        var id = (await admin.GetFromJsonAsync<JsonElement>("/api/admin/users")).EnumerateArray().First(u => u.GetProperty("email").GetString() == "bob@example.com").GetProperty("id").GetString();
        (await admin.DeleteAsync($"/api/admin/users/{id}")).EnsureSuccessStatusCode();
        Assert.Empty(Directory.GetFiles(Path.Combine(factory.DataPath, "fonts")));
    }
}
