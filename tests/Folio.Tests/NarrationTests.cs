using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Folio.Web.Services;

namespace Folio.Tests;

public class NarrationTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly byte[] FakeMp3 = [0xFF, 0xFB, 0x90, 0x00, 1, 2, 3, 4];

    private static async Task<HttpClient> SignedIn(FolioFactory factory, string email = "me@example.com")
    {
        var client = factory.CreateClient();
        (await client.PostAsJsonAsync("/api/auth/register", new { email, password = "Correct-horse-1" })).EnsureSuccessStatusCode();
        var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password = "Correct-horse-1" });
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>A pretend Kokoro server that counts the speech it makes.</summary>
    private sealed class FakeKokoro
    {
        public int SpeechCalls;
        public string? LastVoice, LastText, LastLang;
        public bool Down;

        public HttpResponseMessage Handle(HttpRequestMessage req)
        {
            if (Down || req.RequestUri!.Host != "kokoro") return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            if (req.RequestUri.AbsolutePath == "/v1/audio/voices")
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"voices":[{"id":"af_heart"},{"id":"bm_george"},{"id":"zf_xiaoxiao"}]}""", Encoding.UTF8, "application/json"),
                };
            if (req.RequestUri.AbsolutePath == "/v1/audio/speech")
            {
                Interlocked.Increment(ref SpeechCalls);
                using var doc = JsonDocument.Parse(req.Content!.ReadAsStringAsync().Result);
                LastVoice = doc.RootElement.GetProperty("voice").GetString();
                LastText = doc.RootElement.GetProperty("input").GetString();
                LastLang = doc.RootElement.TryGetProperty("lang_code", out var l) ? l.GetString() : null;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(FakeMp3) };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    [Fact]
    public async Task Voices_are_listed_and_speech_is_cached()
    {
        var kokoro = new FakeKokoro();
        using var factory = new FolioFactory { KokoroUrl = "http://kokoro:8880", Web = kokoro.Handle };
        var client = await SignedIn(factory);

        var status = (await client.GetFromJsonAsync<NarrationStatus>("/api/tts", Json))!;
        Assert.True(status.Available);
        Assert.Equal("af_heart", status.DefaultVoice);
        var george = Assert.Single(status.Voices, v => v.Id == "bm_george");
        Assert.Equal("George", george.Name);
        Assert.Equal("English (UK)", george.Language);
        Assert.Equal("male", george.Gender);

        var res = await client.PostAsJsonAsync("/api/tts/speech", new { text = "  Call me   Ishmael.  ", voice = "bm_george" });
        res.EnsureSuccessStatusCode();
        Assert.Equal("audio/mpeg", res.Content.Headers.ContentType!.MediaType);
        Assert.Equal(FakeMp3, await res.Content.ReadAsByteArrayAsync());
        Assert.Equal("Call me Ishmael.", kokoro.LastText);
        Assert.Equal("bm_george", kokoro.LastVoice);

        // The same passage again comes from the cache; another voice is a new clip.
        (await client.PostAsJsonAsync("/api/tts/speech", new { text = "Call me Ishmael.", voice = "bm_george" })).EnsureSuccessStatusCode();
        Assert.Equal(1, kokoro.SpeechCalls);
        (await client.PostAsJsonAsync("/api/tts/speech", new { text = "Call me Ishmael." })).EnsureSuccessStatusCode();
        Assert.Equal(2, kokoro.SpeechCalls);
        Assert.Equal("af_heart", kokoro.LastVoice);

        Assert.Null(kokoro.LastLang);

        // A character's touch of the narrator: a little of another voice, and the British accent.
        (await client.PostAsJsonAsync("/api/tts/speech", new { text = "Call me Ishmael.", voice = "af_heart(17)+bm_george(3)@b" })).EnsureSuccessStatusCode();
        Assert.Equal(("af_heart(17)+bm_george(3)", "b"), (kokoro.LastVoice, kokoro.LastLang));
        Assert.Equal(3, kokoro.SpeechCalls);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/tts/speech", new { text = "Hi", voice = "af_heart@x" })).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/tts/speech", new { text = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/tts/speech", new { text = new string('a', 2001) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/tts/speech", new { text = "Hi", voice = "../../etc" })).StatusCode);

        // Signed-out people get nothing.
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.CreateClient().PostAsJsonAsync("/api/tts/speech", new { text = "Hi" })).StatusCode);
    }

    [Fact]
    public async Task Without_kokoro_narration_reports_off_and_errors_are_clear()
    {
        var kokoro = new FakeKokoro();
        using var factory = new FolioFactory { Web = kokoro.Handle };
        var admin = await SignedIn(factory);

        var status = (await admin.GetFromJsonAsync<NarrationStatus>("/api/tts", Json))!;
        Assert.False(status.Available);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await admin.PostAsJsonAsync("/api/tts/speech", new { text = "Hello" })).StatusCode);

        // The admin connects Kokoro from the admin page.
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/admin/tts", new { kokoroUrl = "ftp://nope" })).StatusCode);
        var saved = await admin.PutAsJsonAsync("/api/admin/tts", new { kokoroUrl = "http://kokoro:8880", defaultVoice = "bm_george" });
        saved.EnsureSuccessStatusCode();
        status = (await saved.Content.ReadFromJsonAsync<NarrationStatus>(Json))!;
        Assert.True(status.Available);
        Assert.Equal("bm_george", status.DefaultVoice);

        (await admin.PostAsJsonAsync("/api/tts/speech", new { text = "Hello there." })).EnsureSuccessStatusCode();
        Assert.Equal("bm_george", kokoro.LastVoice);

        // Kokoro going down gives a clear error rather than a crash.
        kokoro.Down = true;
        Assert.Equal(HttpStatusCode.BadGateway, (await admin.PostAsJsonAsync("/api/tts/speech", new { text = "A new passage." })).StatusCode);
        var down = (await (await admin.PostAsync("/api/admin/tts/test", null)).Content.ReadFromJsonAsync<NarrationStatus>(Json))!;
        Assert.False(down.Available);
        Assert.NotNull(down.Problem);

        // Clearing the address turns narration back off, and regular users can't change it.
        (await admin.PutAsJsonAsync("/api/admin/tts", new { kokoroUrl = "" })).EnsureSuccessStatusCode();
        Assert.False((await admin.GetFromJsonAsync<NarrationStatus>("/api/tts", Json))!.Available);
        (await admin.PutAsJsonAsync("/api/admin/settings", new { allowRegistration = true })).EnsureSuccessStatusCode();
        var reader = await SignedIn(factory, "reader@example.com");
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PutAsJsonAsync("/api/admin/tts", new { kokoroUrl = "http://evil:1" })).StatusCode);
    }

    [Theory]
    [InlineData("af_heart", "Heart", "English (US)", "female")]
    [InlineData("jm_kumo", "Kumo", "Japanese", "male")]
    [InlineData("custom-voice", "custom-voice", "Other", null)]
    public void Kokoro_voice_names_are_readable(string id, string name, string language, string? gender)
    {
        var v = NarrationService.Describe(id);
        Assert.Equal((name, language, gender), (v.Name, v.Language, v.Gender));
    }

    [Fact]
    public async Task Admin_can_turn_voices_off_for_everyone()
    {
        var kokoro = new FakeKokoro();
        using var factory = new FolioFactory { KokoroUrl = "http://kokoro:8880", Web = kokoro.Handle };
        var admin = await SignedIn(factory);

        var put = await admin.PutAsJsonAsync("/api/admin/tts", new { hiddenVoices = new[] { "bm_george", "zf_xiaoxiao" } });
        put.EnsureSuccessStatusCode();
        var adminView = (await put.Content.ReadFromJsonAsync<NarrationStatus>(Json))!;
        Assert.Equal(3, adminView.Voices.Count);               // the admin still sees them all
        Assert.Equal(2, adminView.HiddenVoices!.Count);

        var readerView = (await admin.GetFromJsonAsync<NarrationStatus>("/api/tts", Json))!;
        Assert.Equal(["af_heart"], readerView.Voices.Select(v => v.Id));
        var refused = await admin.PostAsJsonAsync("/api/tts/speech", new { text = "Hello", voice = "bm_george" });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        // A blend that sneaks in a turned-off voice is refused too; a blend of voices that are on is fine.
        var sneaky = await admin.PostAsJsonAsync("/api/tts/speech", new { text = "Hello", voice = "af_heart(7)+bm_george(3)" });
        Assert.Equal(HttpStatusCode.BadRequest, sneaky.StatusCode);
        Assert.Equal(0, kokoro.SpeechCalls);
        (await admin.PostAsJsonAsync("/api/tts/speech", new { text = "Hello", voice = "af_heart(7)+af_heart(3)" })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/tts/speech", new { text = "Hello", voice = "af_heart()+x" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/tts/speech", new { text = "Hello", voice = "a+b+c+d+e" })).StatusCode);

        (await admin.PutAsJsonAsync("/api/admin/tts", new { hiddenVoices = Array.Empty<string>() })).EnsureSuccessStatusCode();
        Assert.Equal(3, (await admin.GetFromJsonAsync<NarrationStatus>("/api/tts", Json))!.Voices.Count);
    }
}
