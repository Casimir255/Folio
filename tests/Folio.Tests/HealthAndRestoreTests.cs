using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Folio.Tests;

/// <summary>The health page and putting backups back.</summary>
public class HealthAndRestoreTests
{
    private static async Task<List<string>> Titles(HttpClient c) =>
        (await c.GetFromJsonAsync<JsonElement>("/api/books")).EnumerateArray().Select(b => b.GetProperty("title").GetString()!).Order().ToList();

    [Fact]
    public async Task Health_shows_space_services_and_recent_problems_without_reset_links()
    {
        using var factory = new FolioFactory { KokoroUrl = "http://kokoro:8880" };
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        await JobTests.Add(admin, TestEpub.Create("Heavy"), "a.epub");
        await factory.WaitForJobsAsync();
        // No mail server, so this message goes to the log, link and all.
        await factory.Services.GetRequiredService<EmailSender>().SendEmailAsync("x@example.com", "Reset", "https://folio/reset?code=topsecret");
        factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Folio.Web.Services.Thing").LogError(new InvalidOperationException("boom"), "The thing broke");

        var res = await admin.GetAsync("/api/admin/health");
        res.EnsureSuccessStatusCode();
        var text = await res.Content.ReadAsStringAsync();
        Assert.DoesNotContain("topsecret", text);
        var h = JsonDocument.Parse(text).RootElement;
        Assert.True(h.GetProperty("space").EnumerateArray().First(s => s.GetProperty("name").GetString() == "Books").GetProperty("bytes").GetInt64() > 0);
        Assert.Equal("problem", h.GetProperty("services").EnumerateArray().First(s => s.GetProperty("name").GetString() == "Kokoro narration").GetProperty("state").GetString());
        Assert.Contains(h.GetProperty("problems").EnumerateArray(), p => p.GetProperty("message").GetString() == "The thing broke");

        (await admin.DeleteAsync("/api/admin/health/problems")).EnsureSuccessStatusCode();
        Assert.DoesNotContain("The thing broke", await admin.GetStringAsync("/api/admin/health"));
    }

    [Fact]
    public async Task A_backup_can_be_put_back_and_undone()
    {
        using var factory = new FolioFactory();
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        await JobTests.Add(admin, TestEpub.Create("Old"), "a.epub");
        await factory.WaitForJobsAsync();
        var backup = (await (await admin.PostAsync("/api/admin/backups", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString();
        await JobTests.Add(admin, TestEpub.Create("New", salt: "2"), "b.epub");
        await factory.WaitForJobsAsync();
        Assert.Equal(["New", "Old"], await Titles(admin));

        var res = await admin.PostAsync($"/api/admin/backups/{backup}/restore", null);
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        var safety = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("safetyBackup").GetString();
        Assert.Equal(["Old"], await Titles(admin));

        // The server keeps working: background jobs run on the restored database.
        await JobTests.Add(admin, TestEpub.Create("After", salt: "3"), "c.epub");
        await factory.WaitForJobsAsync();

        (await admin.PostAsync($"/api/admin/backups/{safety}/restore", null)).EnsureSuccessStatusCode();
        Assert.Equal(["New", "Old"], await Titles(admin));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync("/api/admin/backups/folio-nope.db/restore", null)).StatusCode);
    }

    [Fact]
    public async Task A_job_in_progress_is_stopped_for_a_restore_and_does_not_block_it()
    {
        using var factory = new FolioFactory { Web = JobTests.ModelServer };
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        (await admin.PutAsJsonAsync("/api/admin/ai", new { enabled = true, modelUrl = JobTests.ModelUrl, features = new { meaning = false } })).EnsureSuccessStatusCode();
        var book = await JobTests.Add(admin, JobTests.Novel("One came.", "Two came.", "Three came."), "a.epub");
        await factory.WaitForJobsAsync();
        factory.Ai.Delay = TimeSpan.FromSeconds(30);
        using (var scope = factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<JobQueue>().EnqueueAsync(JobKinds.Summarize, book);
        for (var i = 0; i < 50 && factory.Ai.Prompts.Count == 0; i++) await Task.Delay(100);
        var backup = (await (await admin.PostAsync("/api/admin/backups", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString();
        factory.Ai.Delay = TimeSpan.Zero;
        (await admin.PostAsync($"/api/admin/backups/{backup}/restore", null)).EnsureSuccessStatusCode();
        // It was running in the backup, so it starts again and finishes.
        await factory.WaitForJobsAsync();
        using var after = factory.Services.CreateScope();
        Assert.Equal(JobStatus.Done, after.ServiceProvider.GetRequiredService<ApplicationDbContext>().Jobs.Single(j => j.Kind == JobKinds.Summarize).Status);
    }

    [Fact]
    public async Task A_full_backup_moves_a_library_to_another_server()
    {
        byte[] zip;
        using (var old = new FolioFactory())
        {
            var me = await JobTests.SignedIn(old, "me@example.com");
            await JobTests.Add(me, TestEpub.Create("Travels"), "a.epub");
            await old.WaitForJobsAsync();
            zip = await me.GetByteArrayAsync("/api/admin/backup.zip");
        }
        // Someone slipped a file into the zip that would land outside the library.
        using (var ms = new MemoryStream())
        {
            ms.Write(zip);
            using (var z = new ZipArchive(ms, ZipArchiveMode.Update, leaveOpen: true))
                foreach (var name in new[] { "books/../../evil.epub", "books/evil.txt" }) { using var w = new StreamWriter(z.CreateEntry(name).Open()); w.Write("x"); }
            zip = ms.ToArray();
        }
        using var factory = new FolioFactory();
        var other = await JobTests.SignedIn(factory, "someone@example.com");
        var res = await other.PostAsync("/api/admin/restore", new ByteArrayContent(zip));
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        Assert.Equal(0, (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("missingBooks").GetInt32());
        Assert.DoesNotContain(Directory.GetFiles(Path.GetDirectoryName(factory.DataPath)!, "evil*"), _ => true);
        Assert.Empty(Directory.GetFiles(factory.DataPath, "evil*", SearchOption.AllDirectories));

        var login = factory.CreateClient();
        var token = (await (await login.PostAsJsonAsync("/api/auth/login", new { email = "me@example.com", password = "Correct-horse-1" })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        login.DefaultRequestHeaders.Authorization = new("Bearer", token);
        Assert.Equal(["Travels"], await Titles(login));
        var id = (await login.GetFromJsonAsync<JsonElement>("/api/books"))[0].GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.OK, (await login.GetAsync($"/api/books/{id}/file")).StatusCode);
    }

    [Fact]
    public async Task Files_that_are_not_usable_backups_change_nothing()
    {
        using var factory = new FolioFactory();
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        await JobTests.Add(admin, TestEpub.Create("Safe"), "a.epub");
        await factory.WaitForJobsAsync();
        async Task Refused(byte[] file, string why)
        {
            var res = await admin.PostAsync("/api/admin/restore", new ByteArrayContent(file));
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Contains(why, await res.Content.ReadAsStringAsync());
        }
        await Refused("hello, this is not a database at all"u8.ToArray(), "damaged or isn");
        await Refused(TestEpub.Create("A book, which is a zip"), "no folio.db");

        // Our own database, but touched by a later version; and one with nobody in it.
        async Task<byte[]> Altered(string sql)
        {
            var name = (await (await admin.PostAsync("/api/admin/backups", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString()!;
            var path = Path.Combine(factory.DataPath, "altered-" + Guid.NewGuid().ToString("N"));
            File.Copy(Path.Combine(factory.DataPath, "backups", name), path);
            using (var c = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "PRAGMA journal_mode=DELETE; PRAGMA foreign_keys=OFF; " + sql;
                cmd.ExecuteNonQuery();
            }
            return File.ReadAllBytes(path);
        }
        await Refused(await Altered("INSERT INTO __EFMigrationsHistory VALUES ('29990101000000_Future', '99')"), "newer version");
        await Refused(await Altered("DELETE FROM AspNetUserRoles; DELETE FROM AspNetUsers"), "no accounts");
        Assert.Equal(["Safe"], await Titles(admin));
    }
}
