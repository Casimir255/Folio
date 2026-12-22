using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Folio.Web.Api;
using Folio.Web.Data;
using Folio.Web.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Folio.Tests;

/// <summary>Invites, storage limits, two-factor for admins and the activity log.</summary>
public class AccessTests
{
    private const string Password = "Correct-horse-1";

    private static async Task<HttpClient> LogIn(FolioFactory factory, string email)
    {
        var client = factory.CreateClient();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password = Password });
        login.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = new("Bearer", (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString());
        return client;
    }

    private static async Task<string> InviteAsync(HttpClient admin, string note = "Friend") =>
        (await (await admin.PostAsJsonAsync("/api/admin/invites", new { note, days = 7 })).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("path").GetString()!;

    [Fact]
    public async Task An_invite_makes_one_account_while_sign_up_is_closed()
    {
        using var factory = new FolioFactory();
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        var path = await InviteAsync(admin);
        var token = path["/join/".Length..];
        Assert.DoesNotContain(token, await admin.GetStringAsync("/api/admin/invites"));

        var anon = factory.CreateClient();
        Task<HttpResponseMessage> Register(string email, string? invite, string password = Password) =>
            anon.PostAsJsonAsync("/api/auth/register" + (invite is null ? "" : "?invite=" + invite), new { email, password });
        Assert.Equal(HttpStatusCode.Forbidden, (await Register("a@example.com", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Register("a@example.com", token + "x")).StatusCode);
        // A refused password or a taken email doesn't use the invite up.
        Assert.Equal(HttpStatusCode.BadRequest, (await Register("a@example.com", token, "short")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Register("admin@example.com", token)).StatusCode);

        // Several people race for the same link: one gets in.
        var tries = await Task.WhenAll(Enumerable.Range(0, 5).Select(i => Register($"racer{i}@example.com", token)));
        Assert.Single(tries, r => r.IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Register("late@example.com", token)).StatusCode);
        var users = (await admin.GetFromJsonAsync<List<AdminUserDto>>("/api/admin/users"))!;
        Assert.Equal(2, users.Count);
        Assert.False(users.Single(u => u.Email != "admin@example.com").IsAdmin);

        // Taken back, it stops working.
        var second = await InviteAsync(admin);
        var id = (await admin.GetFromJsonAsync<JsonElement>("/api/admin/invites"))[0].GetProperty("id").GetGuid();
        (await admin.DeleteAsync($"/api/admin/invites/{id}")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await Register("b@example.com", second["/join/".Length..])).StatusCode);
    }

    [Fact]
    public async Task The_link_opens_the_sign_up_page()
    {
        using var factory = new FolioFactory();
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        var path = await InviteAsync(admin);

        var browser = factory.CreateClient();
        var page = await browser.GetAsync(path);
        Assert.EndsWith("/Identity/Account/Register", page.RequestMessage!.RequestUri!.AbsolutePath);
        var html = await page.Content.ReadAsStringAsync();
        var csrf = System.Text.RegularExpressions.Regex.Matches(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Last().Groups[1].Value;
        var done = await browser.PostAsync("/Identity/Account/Register", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Input.Email"] = "guest@example.com", ["Input.Password"] = Password, ["Input.ConfirmPassword"] = Password, ["__RequestVerificationToken"] = csrf,
        }));
        Assert.Equal("/", done.RequestMessage!.RequestUri!.AbsolutePath);
        Assert.Equal("guest@example.com", (await admin.GetFromJsonAsync<JsonElement>("/api/admin/invites"))[0].GetProperty("usedBy").GetString());

        var late = await factory.CreateClient().GetAsync(path);
        Assert.Contains("expired or was already used", await late.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Storage_limits_stop_uploads_but_not_for_admins()
    {
        using var factory = new FolioFactory();
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        (await admin.PostAsJsonAsync("/api/admin/users", new { email = "kid@example.com", password = Password, isAdmin = false })).EnsureSuccessStatusCode();
        var kid = await LogIn(factory, "kid@example.com");
        (await admin.PutAsJsonAsync("/api/admin/settings", new { storageLimitMb = 1 })).EnsureSuccessStatusCode();

        // Random words, so the file stays big when it is zipped.
        static byte[] Big(int seed) { var b = new byte[700_000]; new Random(seed).NextBytes(b); return TestEpub.Create("Big " + seed, salt: Convert.ToBase64String(b)); }
        async Task<JsonElement> Upload(HttpClient c, int seed)
        {
            var form = new MultipartFormDataContent { { new ByteArrayContent(Big(seed)), "files", $"{seed}.epub" } };
            return (await (await c.PostAsync("/api/books", form)).Content.ReadFromJsonAsync<JsonElement>())[0];
        }
        Assert.Equal("Added", (await Upload(kid, 1)).GetProperty("status").GetString());
        Assert.Contains("library is full", (await Upload(kid, 2)).GetProperty("error").GetString());
        Assert.Equal("Added", (await Upload(admin, 3)).GetProperty("status").GetString());
        Assert.Equal("Added", (await Upload(admin, 4)).GetProperty("status").GetString());

        var id = (await admin.GetFromJsonAsync<List<AdminUserDto>>("/api/admin/users"))!.Single(u => u.Email == "kid@example.com").Id;
        (await admin.PutAsJsonAsync($"/api/admin/users/{id}/storage", new { mb = 5 })).EnsureSuccessStatusCode();
        Assert.Equal("Added", (await Upload(kid, 2)).GetProperty("status").GetString());
        Assert.Equal(5, (await admin.GetFromJsonAsync<List<AdminUserDto>>("/api/admin/users"))!.Single(u => u.Id == id).EffectiveLimitMb);
    }

    [Fact]
    public async Task Admins_can_be_made_to_use_two_factor()
    {
        using var factory = new FolioFactory();
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        // Not before you have it yourself.
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync("/api/admin/settings", new { adminTwoFactor = true })).StatusCode);

        async Task SetTwoFactor(bool on)
        {
            using var scope = factory.Services.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
            await users.SetTwoFactorEnabledAsync((await users.FindByEmailAsync("admin@example.com"))!, on);
        }
        await SetTwoFactor(true);
        (await admin.PutAsJsonAsync("/api/admin/settings", new { adminTwoFactor = true })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/admin/users")).StatusCode);

        await SetTwoFactor(false);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/admin/users")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/books")).StatusCode);   // reading is not affected
        var web = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        (await web.PostAsJsonAsync("/api/auth/login?useCookies=true", new { email = "admin@example.com", password = Password })).EnsureSuccessStatusCode();
        foreach (var page in new[] { "/admin", "/Admin/Jobs", "/admin/health" })
        {
            var res = await web.GetAsync(page);
            Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
            Assert.Contains("TwoFactorAuthentication", res.Headers.Location!.ToString());
        }
    }

    [Fact]
    public async Task The_activity_log_has_sign_ins_and_admin_changes_but_no_secrets()
    {
        using var factory = new FolioFactory();
        var admin = await JobTests.SignedIn(factory, "admin@example.com");
        var anon = factory.CreateClient();
        await anon.PostAsJsonAsync("/api/auth/login", new { email = "admin@example.com", password = "wrong-guess-1" });
        await anon.PostAsJsonAsync("/api/auth/login", new { email = "typed-my-password-here", password = "x" });
        await admin.PutAsJsonAsync("/api/admin/settings", new { backupHours = 12 });
        await admin.PutAsJsonAsync("/api/admin/settings/email", new { host = "mail.example.com", username = "me", password = "s3cret-word", from = "f@example.com" });
        await admin.PutAsJsonAsync("/api/admin/ai", new { features = new { moods = false } });

        var text = await admin.GetStringAsync("/api/admin/activity");
        foreach (var secret in new[] { "wrong-guess-1", "typed-my-password-here", "s3cret-word" }) Assert.DoesNotContain(secret, text);
        var all = JsonDocument.Parse(text).RootElement.EnumerateArray().ToList();
        string What(JsonElement e) => e.GetProperty("what").GetString()!;
        Assert.Contains(all, e => What(e) == "Signed in" && e.GetProperty("who").GetString() == "admin@example.com");
        Assert.Contains(all, e => What(e) == "Wrong password");
        Assert.Contains(all, e => What(e).Contains("account that doesn't exist"));
        Assert.Contains(all, e => What(e) == "Hours between backups: 24 changed to 12" && e.GetProperty("who").GetString() == "admin@example.com");
        Assert.Contains(all, e => What(e) == "Switched the AI feature Moods off");
        Assert.DoesNotContain((await admin.GetFromJsonAsync<JsonElement>("/api/admin/activity?kind=signin")).EnumerateArray(), e => e.GetProperty("kind").GetString() == "Admin");

        // Nobody else can read it.
        (await admin.PostAsJsonAsync("/api/admin/users", new { email = "kid@example.com", password = Password, isAdmin = false })).EnsureSuccessStatusCode();
        var kid = await LogIn(factory, "kid@example.com");
        foreach (var url in new[] { "activity", "invites", "health", "settings" })
            Assert.Equal(HttpStatusCode.Forbidden, (await kid.GetAsync($"/api/admin/{url}")).StatusCode);
    }
}
