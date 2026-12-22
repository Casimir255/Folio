using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Folio.Tests;

/// <summary>The background job queue, the local AI setup and "Previously on…".</summary>
public class JobTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal const string ModelUrl = "https://models.example/tiny-model.gguf";
    /// <summary>Named like a model whose picks of who is speaking were scored, so the speaker job asks it.</summary>
    internal const string ScoredModelUrl = "https://models.example/Qwen3.5-2B-Q4_K_M.gguf";

    internal static async Task<HttpClient> SignedIn(FolioFactory factory, string email)
    {
        var client = factory.CreateClient();
        (await client.PostAsJsonAsync("/api/auth/register", new { email, password = "Correct-horse-1" })).EnsureSuccessStatusCode();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password = "Correct-horse-1" });
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    internal static async Task<Guid> Add(HttpClient client, byte[] file, string name)
    {
        var form = new MultipartFormDataContent { { new ByteArrayContent(file), "files", name } };
        var res = await (await client.PostAsync("/api/books", form)).Content.ReadFromJsonAsync<List<JsonElement>>(Json);
        return res![0].GetProperty("bookId").GetGuid();
    }

    /// <summary>An EPUB with one file per chapter; each chapter's text is long enough to count as a part.</summary>
    internal static byte[] Novel(params string[] chapters)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string path, string text) { using var w = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false)); w.Write(text); }
            using (var w = new StreamWriter(zip.CreateEntry("mimetype", CompressionLevel.NoCompression).Open())) w.Write("application/epub+zip");
            Add("META-INF/container.xml", """<?xml version="1.0"?><container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container"><rootfiles><rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/></rootfiles></container>""");
            var items = string.Concat(chapters.Select((_, i) => $"""<item id="c{i}" href="c{i}.xhtml" media-type="application/xhtml+xml"/>"""));
            var spine = string.Concat(chapters.Select((_, i) => $"""<itemref idref="c{i}"/>"""));
            Add("OEBPS/content.opf", $"""<?xml version="1.0" encoding="UTF-8"?><package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="uid"><metadata xmlns:dc="http://purl.org/dc/elements/1.1/"><dc:identifier id="uid">urn:uuid:{Guid.NewGuid()}</dc:identifier><dc:title>Novel</dc:title><dc:language>en</dc:language><meta property="dcterms:modified">2026-01-01T00:00:00Z</meta></metadata><manifest><item id="nav" href="nav.xhtml" media-type="application/xhtml+xml" properties="nav"/>{items}</manifest><spine>{spine}</spine></package>""");
            Add("OEBPS/nav.xhtml", """<?xml version="1.0" encoding="UTF-8"?><html xmlns="http://www.w3.org/1999/xhtml" xmlns:epub="http://www.idpf.org/2007/ops"><head><title>Nav</title></head><body><nav epub:type="toc"><ol>""" +
                string.Concat(chapters.Select((_, i) => $"""<li><a href="c{i}.xhtml">Chapter {i + 1}</a></li>""")) + "</ol></nav></body></html>");
            for (var i = 0; i < chapters.Length; i++)
                Add($"OEBPS/c{i}.xhtml", $"""<?xml version="1.0" encoding="UTF-8"?><html xmlns="http://www.w3.org/1999/xhtml"><head><title>C</title></head><body><p>{string.Join(" ", Enumerable.Repeat(chapters[i], 30))}</p></body></html>""");
        }
        return ms.ToArray();
    }

    internal static HttpResponseMessage ModelServer(HttpRequestMessage req) =>
        req.RequestUri!.ToString() is ModelUrl or ScoredModelUrl
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.ASCII.GetBytes("GGUF" + new string('x', 5000))) }
            : new HttpResponseMessage(HttpStatusCode.NotFound);

    [Fact]
    public async Task Books_are_indexed_in_the_background_and_the_queue_can_pause()
    {
        using var factory = new FolioFactory();
        var admin = await SignedIn(factory, "admin@example.com");
        await Add(admin, TestEpub.Create("First"), "a.epub");
        await factory.WaitForJobsAsync();

        var list = await admin.GetFromJsonAsync<JsonElement>("/api/admin/jobs");
        var job = list.GetProperty("jobs").EnumerateArray().First();
        Assert.Equal("index", job.GetProperty("kind").GetString());
        Assert.Equal("done", job.GetProperty("status").GetString());
        Assert.Equal("First", job.GetProperty("bookTitle").GetString());

        (await admin.PostAsync("/api/admin/jobs/pause", null)).EnsureSuccessStatusCode();
        var id = await Add(admin, TestEpub.Create("Second", salt: "2"), "b.epub");
        await Task.Delay(2500);
        list = await admin.GetFromJsonAsync<JsonElement>("/api/admin/jobs");
        Assert.True(list.GetProperty("paused").GetBoolean());
        Assert.Equal(1, list.GetProperty("counts").GetProperty("queued").GetInt32());

        // A queued job can be canceled; a finished one run again.
        var queued = list.GetProperty("jobs").EnumerateArray().First(j => j.GetProperty("status").GetString() == "queued").GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/api/admin/jobs/{queued}/cancel", null)).StatusCode);
        var rerun = await (await admin.PostAsync($"/api/admin/jobs/{queued}/rerun", null)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.NotEqual(queued, rerun.GetProperty("id").GetInt64());

        (await admin.PostAsync("/api/admin/jobs/resume", null)).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();
        var hits = await admin.GetFromJsonAsync<JsonElement>($"/api/books/{id}/search?q=quiet");
        Assert.True(hits.GetArrayLength() > 0);
    }

    [Fact]
    public async Task Jobs_and_ai_settings_are_admin_only()
    {
        using var factory = new FolioFactory { AllowRegistration = true };
        await SignedIn(factory, "admin@example.com");
        var reader = await SignedIn(factory, "reader@example.com");
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync("/api/admin/jobs")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PutAsJsonAsync("/api/admin/ai", new { enabled = true })).StatusCode);
    }

    [Fact]
    public async Task Recap_needs_ai_then_covers_only_what_the_reader_has_read()
    {
        using var factory = new FolioFactory { Web = ModelServer, AllowRegistration = true };
        var admin = await SignedIn(factory, "admin@example.com");
        var id = await Add(admin, Novel("Anna finds a key in the garden.", "Anna opens the red door.", "Anna meets the fox at midnight.", "The fox betrays everyone."), "n.epub");
        await factory.WaitForJobsAsync();

        var spot = new { href = "c2.xhtml", offset = 0, quote = (string?)null };
        var off = await admin.PostAsJsonAsync($"/api/books/{id}/recap", spot);
        Assert.Equal(HttpStatusCode.Conflict, off.StatusCode);

        // Bad model addresses are refused; a good one downloads as soon as AI is on.
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/admin/ai", new { modelUrl = "http://insecure.example/m.gguf" })).StatusCode);
        (await admin.PutAsJsonAsync("/api/admin/ai", new { enabled = true, modelUrl = ModelUrl })).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();
        var ai = await admin.GetFromJsonAsync<JsonElement>("/api/admin/ai");
        Assert.True(ai.GetProperty("downloaded").GetBoolean());
        Assert.Equal("tiny-model", ai.GetProperty("modelName").GetString());

        factory.Ai.Reply = prompt => prompt.Contains("Previously") ? "Previously: Anna found a key and opened the red door." : "Notes.";
        var started = await (await admin.PostAsJsonAsync($"/api/books/{id}/recap", new { href = "c2.xhtml", offset = 400, quote = "Anna meets the fox" })).Content.ReadFromJsonAsync<JsonElement>(Json);
        var jobId = started.GetProperty("id").GetInt64();
        await factory.WaitForJobsAsync();
        var done = await admin.GetFromJsonAsync<JsonElement>($"/api/jobs/{jobId}");
        Assert.Equal("done", done.GetProperty("status").GetString());
        Assert.StartsWith("Previously:", done.GetProperty("result").GetProperty("text").GetString());

        // Nothing from after the reader's spot went to the model.
        Assert.DoesNotContain(factory.Ai.Prompts, p => p.Contains("betrays"));
        Assert.Contains(factory.Ai.Prompts, p => p.Contains("red door"));

        // Asking again at the same spot answers from the saved recap.
        var count = factory.Ai.Prompts.Count;
        var again = await (await admin.PostAsJsonAsync($"/api/books/{id}/recap", new { href = "c2.xhtml", offset = 410, quote = "Anna meets the fox" })).Content.ReadFromJsonAsync<JsonElement>(Json);
        Assert.Equal("done", again.GetProperty("status").GetString());
        Assert.Equal(count, factory.Ai.Prompts.Count);

        // Another reader can't watch someone else's recap.
        var other = await SignedIn(factory, "other@example.com");
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/jobs/{jobId}")).StatusCode);
    }

    [Fact]
    public async Task Summaries_step_aside_for_a_reader_waiting_on_a_recap()
    {
        using var factory = new FolioFactory { Web = ModelServer };
        var admin = await SignedIn(factory, "admin@example.com");
        var chapters = Enumerable.Range(1, 8).Select(i => $"Chapter {i} events with Mira and the lighthouse number {i}.").ToArray();
        var id = await Add(admin, Novel(chapters), "n.epub");
        await factory.WaitForJobsAsync();
        (await admin.PutAsJsonAsync("/api/admin/ai", new { enabled = true, modelUrl = ModelUrl })).EnsureSuccessStatusCode();
        await factory.WaitForJobsAsync();

        factory.Ai.Delay = TimeSpan.FromMilliseconds(300);
        (await admin.PostAsync("/api/admin/jobs/summarize-all", null)).EnsureSuccessStatusCode();
        await Task.Delay(700);
        var recap = await (await admin.PostAsJsonAsync($"/api/books/{id}/recap", new { href = "c1.xhtml", offset = 0 })).Content.ReadFromJsonAsync<JsonElement>(Json);
        var recapId = recap.GetProperty("id").GetInt64();

        // The recap finishes well before all eight chapters could be summarized one after another.
        var until = DateTime.UtcNow.AddSeconds(4);
        string? status = null;
        while (DateTime.UtcNow < until && status != "done")
        {
            await Task.Delay(150);
            status = (await admin.GetFromJsonAsync<JsonElement>($"/api/jobs/{recapId}")).GetProperty("status").GetString();
        }
        Assert.Equal("done", status);
        await factory.WaitForJobsAsync(TimeSpan.FromSeconds(30));
        var ai = await admin.GetFromJsonAsync<JsonElement>("/api/admin/ai");
        Assert.Equal(8, ai.GetProperty("summaries").GetInt32());
    }
}
