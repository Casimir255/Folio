using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Folio.Tests;

/// <summary>Library folders: books read where they are, and what happens as files come, move and go.</summary>
public sealed class FolderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("folio-folder-").FullName;
    private readonly FolioFactory _factory = new() { AllowRegistration = true };
    private HttpClient _admin = null!;
    private int _id;

    public void Dispose()
    {
        _factory.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>Puts a file in the folder as if it had been there a while (new files are left alone for a few seconds).</summary>
    private string Put(string name, byte[] content, int minutesOld = 60)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-minutesOld));
        return path;
    }

    private async Task StartAsync(bool shared = false)
    {
        _admin = await JobTests.SignedIn(_factory, "admin@example.com");
        var res = await _admin.PostAsJsonAsync("/api/admin/folders", new { path = _root, shared });
        res.EnsureSuccessStatusCode();
        _id = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        await _factory.WaitForJobsAsync();
    }

    private async Task ScanAsync(string query = "")
    {
        (await _admin.PostAsync($"/api/admin/folders/{_id}/scan{query}", null)).EnsureSuccessStatusCode();
        await _factory.WaitForJobsAsync();
    }

    private async Task<Dictionary<string, JsonElement>> BooksAsync(HttpClient? client = null) =>
        (await (client ?? _admin).GetFromJsonAsync<JsonElement>("/api/books")).EnumerateArray().ToDictionary(b => b.GetProperty("title").GetString()!);

    private async Task<JsonElement> FolderAsync() => (await _admin.GetFromJsonAsync<JsonElement>("/api/admin/folders")).EnumerateArray().Single(f => f.GetProperty("id").GetInt32() == _id);

    private async Task<string[]> StatesAsync() =>
        [.. (await _admin.GetFromJsonAsync<JsonElement>($"/api/admin/folders/{_id}/files")).EnumerateArray().Select(f => $"{f.GetProperty("path").GetString()}: {f.GetProperty("state").GetString()}")];

    [Fact]
    public async Task Books_are_read_in_place_and_keep_their_notes_when_moved()
    {
        var bytes = TestEpub.Create("One");
        Put("a/one.epub", bytes);
        Put("copy of one.epub", bytes);
        Put("two.epub", TestEpub.Create("Two"));
        Put("broken.epub", [1, 2, 3]);
        Put("notes.txt", [1]);
        await StartAsync();

        var books = await BooksAsync();
        Assert.Equal(["One", "Two"], books.Keys.Order());
        var one = books["One"].GetProperty("id").GetGuid();
        Assert.True(books["One"].GetProperty("inFolder").GetBoolean());
        Assert.Equal(["broken.epub: rejected", "copy of one.epub: duplicate"], await StatesAsync());
        Assert.Equal(bytes, await _admin.GetByteArrayAsync($"/api/books/{one}/file"));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_factory.DataPath, "books")));   // not copied
        Assert.NotEmpty((await _admin.GetFromJsonAsync<JsonElement>("/api/search?q=chapter")).EnumerateArray());   // and searchable

        // Renamed: the same book, with its place. Then only the copy is left: the book is read from there.
        (await _admin.PutAsJsonAsync($"/api/books/{one}/progress", new { location = "x", percent = 0.4 })).EnsureSuccessStatusCode();
        File.Move(Path.Combine(_root, "a/one.epub"), Path.Combine(_root, "renamed.epub"));
        await ScanAsync();
        Assert.Equal(0, (await FolderAsync()).GetProperty("missing").GetInt32());
        Assert.Equal(bytes, await _admin.GetByteArrayAsync($"/api/books/{one}/file"));
        File.Delete(Path.Combine(_root, "renamed.epub"));
        File.Delete(Path.Combine(_root, "copy of one.epub"));
        Put("third place/one.epub", bytes);
        await ScanAsync();
        books = await BooksAsync();
        Assert.Equal(one, books["One"].GetProperty("id").GetGuid());
        Assert.Equal(0.4, books["One"].GetProperty("percent").GetDouble());
        Assert.Equal(bytes, await _admin.GetByteArrayAsync($"/api/books/{one}/file"));
    }

    [Fact]
    public async Task A_replaced_file_is_the_same_book_with_the_new_text()
    {
        Put("one.epub", TestEpub.Create("One"));
        await StartAsync();
        var one = (await BooksAsync())["One"].GetProperty("id").GetGuid();
        (await _admin.PatchAsJsonAsync($"/api/books/{one}", new { title = "My title" })).EnsureSuccessStatusCode();
        var next = TestEpub.Create("One, second edition", salt: "2");
        Put("one.epub", next, minutesOld: 5);
        await ScanAsync();
        var book = Assert.Single(await BooksAsync());
        Assert.Equal("My title", book.Key);
        Assert.Equal(one, book.Value.GetProperty("id").GetGuid());
        Assert.Equal(next.Length, book.Value.GetProperty("fileSize").GetInt64());
    }

    [Fact]
    public async Task Missing_files_and_unplugged_disks_never_remove_books()
    {
        var bytes = TestEpub.Create("One");
        var path = Put("one.epub", bytes);
        Put("two.epub", TestEpub.Create("Two"));
        await StartAsync();
        var one = (await BooksAsync())["One"].GetProperty("id").GetGuid();

        File.Delete(path);
        await ScanAsync();
        Assert.Equal(["one.epub: missing"], await StatesAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await _admin.GetAsync($"/api/books/{one}/file")).StatusCode);
        var web = _factory.CreateClient();
        (await web.PostAsJsonAsync("/api/auth/login?useCookies=true", new { email = "admin@example.com", password = "Correct-horse-1" })).EnsureSuccessStatusCode();
        Assert.Contains("file can&#x27;t be found", (await web.GetStringAsync($"/read/{one}")).Replace("'", "&#x27;"));
        Assert.Equal(HttpStatusCode.OK, (await web.GetAsync("/admin/folders")).StatusCode);

        // Back again.
        Put("one.epub", bytes);
        await ScanAsync();
        Assert.Empty(await StatesAsync());

        // The mount point is there but empty, then not there at all.
        var away = _root + "-away";
        Directory.Move(_root, away);
        Directory.CreateDirectory(_root);
        await ScanAsync();
        Assert.Contains("no books in this folder", (await FolderAsync()).GetProperty("problem").GetString());
        Directory.Delete(_root);
        await ScanAsync();
        Assert.Contains("can't reach", (await FolderAsync()).GetProperty("problem").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await _admin.DeleteAsync($"/api/admin/folders/{_id}/missing")).StatusCode);
        Assert.Equal(2, (await BooksAsync()).Count);
        Assert.Equal(0, (await FolderAsync()).GetProperty("missing").GetInt32());

        // The folder itself moved: point Folio at the new place.
        (await _admin.PatchAsJsonAsync($"/api/admin/folders/{_id}", new { path = away })).EnsureSuccessStatusCode();
        await _factory.WaitForJobsAsync();
        Assert.Equal(JsonValueKind.Null, (await FolderAsync()).GetProperty("problem").ValueKind);
        Assert.Equal(bytes, await _admin.GetByteArrayAsync($"/api/books/{one}/file"));

        // Only when the admin says so.
        File.Delete(Path.Combine(away, "one.epub"));
        await ScanAsync();
        (await _admin.DeleteAsync($"/api/admin/folders/{_id}/missing")).EnsureSuccessStatusCode();
        Assert.Equal(["Two"], (await BooksAsync()).Keys);
        Directory.Move(away, _root);
    }

    [Fact]
    public async Task Removing_books_or_the_folder_never_touches_the_files()
    {
        var path = Put("one.epub", TestEpub.Create("One"));
        Put("two.epub", TestEpub.Create("Two"));
        await StartAsync();
        var one = (await BooksAsync())["One"].GetProperty("id").GetGuid();
        (await _admin.DeleteAsync($"/api/books/{one}")).EnsureSuccessStatusCode();
        Assert.True(File.Exists(path));
        await ScanAsync();
        Assert.Equal(["Two"], (await BooksAsync()).Keys);   // stays out
        Assert.Equal(["one.epub: removed"], await StatesAsync());
        await ScanAsync("?again=true");
        Assert.Equal(2, (await BooksAsync()).Count);

        (await _admin.DeleteAsync($"/api/admin/folders/{_id}")).EnsureSuccessStatusCode();
        Assert.Empty(await BooksAsync());
        Assert.Equal(2, Directory.GetFiles(_root).Length);
    }

    [Fact]
    public async Task Calibre_details_win_and_sharing_covers_the_whole_folder()
    {
        Put("Ann Lee/One (1)/One.epub", TestEpub.Create("Raw title", "Raw author"));
        Put("Ann Lee/One (1)/metadata.opf", System.Text.Encoding.UTF8.GetBytes("""
            <?xml version='1.0' encoding='utf-8'?>
            <package xmlns="http://www.idpf.org/2007/opf" version="2.0">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:opf="http://www.idpf.org/2007/opf">
                <dc:title>One</dc:title><dc:creator opf:role="aut">Ann Lee</dc:creator><dc:creator opf:role="aut">Bo Dunn</dc:creator>
                <dc:description>&lt;p&gt;About a ferry.&lt;/p&gt;</dc:description><dc:date>0101-01-01T00:00:00+00:00</dc:date>
                <dc:identifier opf:scheme="ISBN">978-0-00-000000-2</dc:identifier><dc:subject>Sea</dc:subject>
                <meta name="calibre:series" content="Saltmarsh"/><meta name="calibre:series_index" content="2.0"/>
              </metadata>
            </package>
            """));
        await StartAsync(shared: true);
        var b = (await BooksAsync())["One"];
        Assert.Equal("Ann Lee, Bo Dunn", b.GetProperty("authors").GetString());
        Assert.Equal("About a ferry.", b.GetProperty("description").GetString());
        Assert.Equal("Saltmarsh", b.GetProperty("series").GetString());
        Assert.Equal(2, b.GetProperty("seriesIndex").GetDouble());
        Assert.Equal("9780000000002", b.GetProperty("isbn").GetString());
        Assert.Equal("Sea", b.GetProperty("tags")[0].GetString());

        var reader = await JobTests.SignedIn(_factory, "reader@example.com");
        Assert.Single(await BooksAsync(reader));
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync("/api/admin/folders")).StatusCode);
        (await _admin.PatchAsJsonAsync($"/api/admin/folders/{_id}", new { shared = false })).EnsureSuccessStatusCode();
        Assert.Empty(await BooksAsync(reader));
    }

    [Fact]
    public async Task Folders_that_make_no_sense_are_refused_and_links_are_not_followed()
    {
        var outside = Directory.CreateTempSubdirectory("folio-outside-").FullName;
        File.WriteAllBytes(Path.Combine(outside, "secret.epub"), TestEpub.Create("Secret"));
        File.CreateSymbolicLink(Path.Combine(_root, "link.epub"), Path.Combine(outside, "secret.epub"));
        Directory.CreateSymbolicLink(Path.Combine(_root, "linked"), outside);
        await StartAsync();
        Assert.Empty(await BooksAsync());

        Directory.CreateDirectory(Path.Combine(_root, "inner"));
        foreach (var path in new[] { "", "books", "/", _factory.DataPath, Path.Combine(_factory.DataPath, "books"), _root + "/", Path.Combine(_root, "inner"), "/no/such/folder" })
            Assert.Equal(HttpStatusCode.BadRequest, (await _admin.PostAsJsonAsync("/api/admin/folders", new { path, shared = false })).StatusCode);
        Directory.Delete(outside, recursive: true);
    }

    [Fact]
    public async Task New_files_show_up_by_themselves()
    {
        await StartAsync();
        Put("later.epub", TestEpub.Create("Later"));
        for (var i = 0; i < 60 && (await BooksAsync()).Count == 0; i++) await Task.Delay(500);
        Assert.Equal(["Later"], (await BooksAsync()).Keys);
    }
}
