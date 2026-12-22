using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Folio.Web.Data;
using Folio.Web.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Folio.Tests;

/// <summary>Settings changed on the admin page: limits, backups, email.</summary>
public class AdminSettingsTests
{
    [Fact]
    public async Task Numbers_are_checked_saved_and_used()
    {
        using var factory = new FolioFactory();
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        var before = await admin.GetFromJsonAsync<JsonElement>("/api/admin/settings");
        Assert.Equal(200, before.GetProperty("maxUploadMb").GetInt32());
        Assert.Equal(24, before.GetProperty("backupHours").GetInt32());

        // One bad number saves nothing.
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/admin/settings", new { backupHours = 6, maxUploadMb = 0 })).StatusCode);
        Assert.Equal(24, (await admin.GetFromJsonAsync<JsonElement>("/api/admin/settings")).GetProperty("backupHours").GetInt32());

        (await admin.PutAsJsonAsync("/api/admin/settings", new { backupHours = 6, maxUploadMb = 1, backupKeep = 2 })).EnsureSuccessStatusCode();
        var after = await admin.GetFromJsonAsync<JsonElement>("/api/admin/settings");
        Assert.Equal(6, after.GetProperty("backupHours").GetInt32());

        // The upload limit applies at once.
        var form = new MultipartFormDataContent { { new ByteArrayContent(new byte[1024 * 1024 + 1]), "files", "big.epub" } };
        var res = await (await admin.PostAsync("/api/books", form)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("larger than 1 MB", res[0].GetProperty("error").GetString());

        // So does how many backups to keep.
        Directory.CreateDirectory(Path.Combine(factory.DataPath, "backups"));
        for (var i = 1; i <= 4; i++)
        {
            var old = Path.Combine(factory.DataPath, "backups", $"folio-2020010{i}-000000.db");
            File.WriteAllText(old, "old");
            File.SetLastWriteTimeUtc(old, new DateTime(2020, 1, i));
        }
        (await admin.PostAsync("/api/admin/backups", null)).EnsureSuccessStatusCode();
        Assert.Equal(2, (await admin.GetFromJsonAsync<JsonElement>("/api/admin/backups")).GetArrayLength());
    }

    [Fact]
    public async Task The_mail_password_is_kept_encrypted_and_never_shown()
    {
        using var factory = new FolioFactory();
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/admin/settings/email/test", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/admin/settings/email", new { host = "mail.example.com", from = "" })).StatusCode);

        var saved = await admin.PutAsJsonAsync("/api/admin/settings/email", new { host = "mail.example.com", port = 465, username = "me", password = "s3cret-word", from = "Folio <f@example.com>" });
        saved.EnsureSuccessStatusCode();
        var text = await saved.Content.ReadAsStringAsync();
        Assert.DoesNotContain("s3cret-word", text);
        Assert.Contains("\"hasPassword\":true", text);

        // Saved again without a password: the old one stays.
        (await admin.PutAsJsonAsync("/api/admin/settings/email", new { host = "mail.example.com", port = 587, username = "me", from = "f@example.com" })).EnsureSuccessStatusCode();
        using var scope = factory.Services.CreateScope();
        var smtp = await scope.ServiceProvider.GetRequiredService<ServerSettings>().SmtpAsync();
        Assert.Equal(("s3cret-word", 587), (smtp.Password, smtp.Port));
        Assert.DoesNotContain(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().AppSettings.ToList(), s => s.Value?.Contains("s3cret-word") == true);
    }

    [Fact]
    public async Task A_mail_server_that_does_not_answer_is_reported()
    {
        using var factory = new FolioFactory();
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        (await admin.PutAsJsonAsync("/api/admin/settings/email", new { host = "127.0.0.1", port = 1, from = "f@example.com" })).EnsureSuccessStatusCode();
        var res = await admin.PostAsJsonAsync("/api/admin/settings/email/test", new { });
        Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
        Assert.Contains("mail server", await res.Content.ReadAsStringAsync());

        // It can't stop account emails' callers (signing up, a password reset), and shows on the health page.
        await factory.Services.GetRequiredService<EmailSender>().SendEmailAsync("x@example.com", "Hello", "Hi");
        Assert.Contains("Couldn't send the email", JsonDocument.Parse(await admin.GetStringAsync("/api/admin/health")).RootElement.GetProperty("problems")[0].GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_work_gate_can_be_widened_while_things_wait()
    {
        var gate = new WorkGate();
        await gate.EnterAsync(1);
        var second = gate.EnterAsync(1);
        Assert.False(second.IsCompleted);
        var third = gate.EnterAsync(2);          // now two at once: the one waiting goes first
        await second.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(third.IsCompleted);
        gate.Exit();
        await third.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
