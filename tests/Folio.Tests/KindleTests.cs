using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Folio.Web.Services;
using Folio.Web.Services.Kindle;

namespace Folio.Tests;

/// <summary>MOBI, AZW and AZW3 books, which are turned into EPUBs as they come in.</summary>
public sealed class KindleTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("folio-kindle-").FullName;
    private readonly FolioFactory _factory = new() { AllowRegistration = true };

    public void Dispose()
    {
        _factory.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static byte[] Sample(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Kindle", name));

    private static async Task<JsonElement> UploadAsync(HttpClient client, byte[] bytes, string name)
    {
        var res = await client.PostAsync("/api/books", new MultipartFormDataContent { { new ByteArrayContent(bytes), "files", name } });
        res.EnsureSuccessStatusCode();
        return (await res.Content.ReadFromJsonAsync<JsonElement>())[0];
    }

    private async Task<ZipArchive> ConvertAsync(byte[] kindle)
    {
        string from = Path.Combine(_root, $"{Guid.NewGuid():N}.mobi"), to = from + ".epub";
        File.WriteAllBytes(from, kindle);
        await KindleConverter.ConvertAsync(from, to);
        return ZipFile.OpenRead(to);
    }

    private static XDocument Xml(ZipArchive zip, string name)
    {
        using var s = zip.GetEntry(name)!.Open();
        return XDocument.Load(s);
    }

    [Theory]
    [InlineData("harbour-old.mobi", "harbour.mobi")]
    [InlineData("harbour-both.mobi", "harbour.azw")]
    [InlineData("harbour.azw3", "harbour.AZW3")]
    public async Task A_kindle_book_becomes_an_epub_with_its_details(string sample, string name)
    {
        var me = await JobTests.SignedIn(_factory, "me@example.com");
        var added = await UploadAsync(me, Sample(sample), name);
        Assert.Equal("Added", added.GetProperty("status").GetString());
        var id = added.GetProperty("bookId").GetString();

        var book = await me.GetFromJsonAsync<JsonElement>($"/api/books/{id}");
        Assert.Equal("Harbour & Lamps", book.GetProperty("title").GetString());
        Assert.Equal("Ann Lee, Bo Zed", book.GetProperty("authors").GetString());
        Assert.Equal("Quay Press", book.GetProperty("publisher").GetString());
        Assert.Equal("Epub", book.GetProperty("format").GetString());
        Assert.Equal(2019, book.GetProperty("publishedYear").GetInt32());

        Assert.Equal(HttpStatusCode.OK, (await me.GetAsync($"/api/books/{id}/cover")).StatusCode);
        var file = await me.GetAsync($"/api/books/{id}/file");
        Assert.Equal("application/epub+zip", file.Content.Headers.ContentType!.MediaType);
        Assert.Equal("harbour.epub", file.Content.Headers.ContentDisposition!.FileNameStar ?? file.Content.Headers.ContentDisposition.FileName);

        await _factory.WaitForJobsAsync();
        Assert.Contains(id!, await me.GetStringAsync("/api/search?q=naïve"));

        Assert.Equal("Duplicate", (await UploadAsync(me, Sample(sample), "again.mobi")).GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("harbour-old.mobi")]
    [InlineData("harbour-both.mobi")]
    [InlineData("harbour.azw3")]
    public async Task Links_contents_and_pictures_lead_to_the_right_place(string sample)
    {
        using var zip = await ConvertAsync(Sample(sample));
        var pages = zip.Entries.Where(e => e.Name.EndsWith(".xhtml")).ToDictionary(e => e.FullName, e => Xml(zip, e.FullName));
        static string Place(string from, string href) => new Uri(new Uri("http://x/" + from), href).AbsolutePath[1..];

        int links = 0, labels = 0, pictures = 0;
        foreach (var (name, page) in pages)
        {
            foreach (var a in page.Descendants().Where(e => e.Name.LocalName == "a" && e.Attribute("href") is not null))
            {
                var href = a.Attribute("href")!.Value;
                var target = pages[Place(name, href)];
                var at = href.Contains('#') ? target.Descendants().Single(e => (string?)e.Attribute("id") == href[(href.IndexOf('#') + 1)..]) : target.Root!.Elements().Last();
                // The text that follows the target.
                var after = string.Concat(at.DescendantNodesAndSelf().Concat(at.NodesAfterSelf()).OfType<XText>().Select(t => t.Value)) + string.Concat(at.ElementsAfterSelf().Select(e => e.Value));
                var goTo = a.Value.StartsWith("goto ");
                Assert.StartsWith(goTo ? $"target {a.Value[5..]} " : a.Value, after.TrimStart());
                if (goTo) links++; else labels++;
            }
            foreach (var img in page.Descendants().Where(e => e.Name.LocalName is "img" or "image"))
            {
                var src = img.Attributes().First(a => a.Name.LocalName is "src" or "href").Value;
                Assert.NotNull(zip.GetEntry(Place(name, src)));
                pictures++;
            }
        }
        Assert.Equal(12, links);
        Assert.True(labels >= 6, "three chapters with a section each");
        Assert.True(pictures >= 1);
        Assert.Contains(pages.Values, p => p.Root!.Value.Contains("café") && p.Root.Value.Contains("“Anna”") && p.Root.Value.Contains("東京"));
        var nested = pages["OEBPS/nav.xhtml"].Descendants().Where(e => e.Name.LocalName == "ol" && e.Parent!.Name.LocalName == "li");
        Assert.Equal(sample.Contains("old") ? 0 : 3, nested.Count());   // Calibre writes a flat list in the old format
    }

    [Fact]
    public async Task Copy_protected_and_broken_books_are_refused()
    {
        var me = await JobTests.SignedIn(_factory, "me@example.com");
        var locked = Sample("harbour.azw3");
        locked[(int)BinaryPrimitives.ReadUInt32BigEndian(locked.AsSpan(78)) + 13] = 2;
        var refused = await UploadAsync(me, locked, "locked.azw3");
        Assert.Equal("Rejected", refused.GetProperty("status").GetString());
        Assert.Contains("copy-protected", refused.GetProperty("error").GetString());

        Assert.Contains("KFX", (await UploadAsync(me, [0xea, .. "DRMION"u8, 0xee, 0, 0], "new.azw")).GetProperty("error").GetString());
        foreach (var bad in new[] { [1, 2, 3], Sample("harbour.azw3")[..6000], new byte[5000] })
            Assert.Contains("not a readable Kindle book", (await UploadAsync(me, bad, "bad.mobi")).GetProperty("error").GetString());
        Assert.Empty(Directory.GetFiles(Path.Combine(_factory.DataPath, "books")));
    }

    [Fact]
    public async Task Old_books_without_an_index_use_their_own_contents_page()
    {
        static string Book(int one, int two) => $"<html><head><guide><reference type=\"toc\" title=\"Contents\" filepos={29 + 100:0000000000} /></guide></head><body>".PadRight(129)
            + $"<p>Contents</p><p><a filepos={one:0000000000}>The <b>first</b> day</a><p><a filepos={two:0000000000}>Caf\u00e9</a><mbp:pagebreak/>"
            + "<h2>The first day</h2><p height=\"1em\" width=\"2em\">It rained & rained.<br>All day<mbp:pagebreak/><h2>Caf\u00e9</h2><p>It stopped.</body></html>";
        var draft = Book(0, 0);
        var text = Book(draft.IndexOf("<h2>The"), draft.IndexOf("<h2>Caf"));

        foreach (var bytes in new[] { TestMobi.Create("Rain", text, huff: false), TestMobi.Create("Rain", text, huff: true) })
        {
            using var zip = await ConvertAsync(bytes);
            var toc = Xml(zip, "OEBPS/nav.xhtml").Descendants().Where(e => e.Name.LocalName == "a").Select(e => $"{e.Value} > {e.Attribute("href")!.Value.Split('#')[0]}");
            Assert.Equal(["The first day > text/part0002.xhtml", "Café > text/part0003.xhtml"], toc);
            var page = Xml(zip, "OEBPS/text/part0002.xhtml");
            Assert.Contains("It rained & rained.", page.Root!.Value);
            Assert.Equal("margin-top:1em;text-indent:2em;", page.Descendants().Single(e => e.Name.LocalName == "p").Attribute("style")!.Value);
        }
    }

    [Fact]
    public async Task Kindle_books_in_a_library_folder_are_only_read()
    {
        string Put(string name, byte[] bytes)
        {
            var path = Path.Combine(_root, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));
            return path;
        }
        var original = Put("one/harbour.azw3", Sample("harbour.azw3"));
        Put("one/harbour.mobi", Sample("harbour-old.mobi"));   // the same book again, in the older format
        Put("two/Both.epub", TestEpub.Create("Both"));
        Put("two/Both.mobi", Sample("harbour-both.mobi"));      // Calibre keeps both; the EPUB is enough
        var locked = Sample("harbour.azw3");
        locked[(int)BinaryPrimitives.ReadUInt32BigEndian(locked.AsSpan(78)) + 13] = 2;
        Put("locked.azw3", locked);
        Put("locked.mobi", TestMobi.Create("Not locked", "<html><body><p>Open to all.</body></html>", huff: false));

        var admin = await JobTests.SignedIn(_factory, "admin@example.com");
        var added = await admin.PostAsJsonAsync("/api/admin/folders", new { path = _root, shared = false });
        added.EnsureSuccessStatusCode();
        var folder = (await added.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        await _factory.WaitForJobsAsync();
        async Task<List<(string Title, string Id)>> Books() =>
            [.. (await admin.GetFromJsonAsync<JsonElement>("/api/books")).EnumerateArray().Select(b => (b.GetProperty("title").GetString()!, b.GetProperty("id").GetString()!)).Order()];
        async Task Scan()
        {
            (await admin.PostAsync($"/api/admin/folders/{folder}/scan", null)).EnsureSuccessStatusCode();
            await _factory.WaitForJobsAsync();
        }

        var books = await Books();
        Assert.Equal(["Both", "Harbour & Lamps"], books.Select(b => b.Title));
        var id = books[1].Id;
        Assert.Contains("copy-protected", await admin.GetStringAsync($"/api/admin/folders/{folder}/files"));

        var stored = Path.Combine(_factory.DataPath, "books", $"{Guid.Parse(id):N}.epub");
        Assert.True(File.Exists(stored));
        Assert.Equal("application/epub+zip", (await admin.GetAsync($"/api/books/{id}/file")).Content.Headers.ContentType!.MediaType);

        // A copy of the locked book that can be read is taken once it's clear that the better one can't.
        await Scan();
        books = await Books();
        Assert.Equal(["Both", "Harbour & Lamps", "Not locked"], books.Select(b => b.Title));

        // Moved: the same book, not a second one.
        Directory.CreateDirectory(Path.Combine(_root, "three"));
        var moved = Path.Combine(_root, "three", "renamed.azw3");
        File.Move(original, moved);
        File.Delete(Path.Combine(_root, "one/harbour.mobi"));
        await Scan();
        Assert.Equal(books, await Books());

        // The EPUB is made again when it is gone.
        File.Delete(stored);
        await Scan();
        Assert.True(File.Exists(stored));

        (await admin.DeleteAsync($"/api/books/{id}")).EnsureSuccessStatusCode();
        Assert.False(File.Exists(stored));
        Assert.Equal(Sample("harbour.azw3"), File.ReadAllBytes(moved));
        await Scan();
        Assert.Equal(["Both", "Not locked"], (await Books()).Select(b => b.Title));
        Assert.Equal(["locked.azw3", "locked.mobi", "three/renamed.azw3", "two/Both.epub", "two/Both.mobi"],
            Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(_root, f).Replace('\\', '/')).Order(StringComparer.Ordinal));
    }
}

/// <summary>Writes the smallest old-style MOBI file: a header, one piece of text in Windows-1252, and no index.</summary>
internal static class TestMobi
{
    public static byte[] Create(string title, string text, bool huff)
    {
        var plain = Encoding.Latin1.GetBytes(text);
        var header = new byte[16 + 232 + title.Length];
        void Put16(int at, int v) => BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(at), (ushort)v);
        void Put32(int at, uint v) => BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(at), v);
        Put16(0, huff ? 17480 : 1);
        Put32(4, (uint)plain.Length);
        Put16(8, 1);
        "MOBI"u8.CopyTo(header.AsSpan(16));
        Put32(20, 232);
        Put32(28, 1252);
        Put32(36, 6);
        Put32(84, 248);
        Put32(88, (uint)title.Length);
        Put32(108, huff ? 4u : 2u);
        Put32(112, huff ? 2u : uint.MaxValue);
        Put32(116, huff ? 2u : 0);
        Put32(244, uint.MaxValue);
        Encoding.ASCII.GetBytes(title).CopyTo(header, 248);
        return Pack(huff ? [header, [.. plain.Select(b => (byte)(255 - b))], Huff(), Cdic()] : [header, plain]);
    }

    /// <summary>Every code is eight bits long, and codes count down from the last phrase.</summary>
    private static byte[] Huff()
    {
        var r = new byte[24 + 1024 + 256];
        "HUFF"u8.CopyTo(r);
        r[7] = 24; r[11] = 24;
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(12), 24 + 1024);
        for (var i = 0; i < 256; i++) BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(24 + i * 4), 255u << 8 | 0x80 | 8);
        return r;
    }

    /// <summary>A phrase for each byte. The one for "e" is itself packed, to go through phrases inside phrases.</summary>
    private static byte[] Cdic()
    {
        var r = new byte[16 + 512 + 256 * 3];
        "CDIC"u8.CopyTo(r);
        r[7] = 16;
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(8), 256);
        BinaryPrimitives.WriteUInt32BigEndian(r.AsSpan(12), 8);
        for (var i = 0; i < 256; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(16 + i * 2), (ushort)(512 + i * 3));
            BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(528 + i * 3), 0x8001);
            r[530 + i * 3] = (byte)i;
        }
        // Nothing in the text uses byte 1, so it can stand for the letter: e > (packed) 1 > e.
        BinaryPrimitives.WriteUInt16BigEndian(r.AsSpan(528 + 'e' * 3), 0x0001);
        r[530 + 'e' * 3] = 254;
        r[530 + 3] = (byte)'e';
        return r;
    }

    private static byte[] Pack(byte[][] records)
    {
        var file = new MemoryStream();
        var head = new byte[78 + records.Length * 8 + 2];
        "BOOKMOBI"u8.CopyTo(head.AsSpan(60));
        head[77] = (byte)records.Length;
        var at = head.Length;
        for (var i = 0; i < records.Length; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(78 + i * 8), (uint)at);
            at += records[i].Length;
        }
        file.Write(head);
        foreach (var r in records) file.Write(r);
        return file.ToArray();
    }
}
