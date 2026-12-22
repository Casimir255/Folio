using System.Text.RegularExpressions;
using Folio.Web.Services;

namespace Folio.Web.Api;

public static partial class NarrationEndpoints
{
    public record TtsSettingsInput(string? KokoroUrl, string? DefaultVoice, List<string>? HiddenVoices);

    [GeneratedRegex(@"^[A-Za-z0-9_+().\-]{1,120}$")]
    private static partial Regex VoicePattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    /// <summary>One part of a Kokoro voice or blend: "af_heart" or "af_heart(7)".</summary>
    [GeneratedRegex(@"^([A-Za-z0-9_.\-]{1,40})(?:\((\d{1,2}(?:\.\d{1,2})?)\))?$")]
    private static partial Regex BlendPart();

    /// <summary>Kokoro's accents for English: American and British. "af_bella@b" is Bella with a British accent.</summary>
    private static readonly HashSet<string> Accents = ["a", "b"];

    /// <summary>"af_bella(17)+am_adam(3)@b" → the blend and the accent (null for the voice's own).</summary>
    public static (string Voice, string? Accent) SplitAccent(string voice)
    {
        var at = voice.LastIndexOf('@');
        return at < 0 ? (voice, null) : (voice[..at], voice[(at + 1)..]);
    }

    /// <summary>The voices in a Kokoro blend such as "af_heart(7)+af_bella(3)" (at most 4), or null if it isn't one.</summary>
    public static IReadOnlyList<string>? BlendVoices(string voice)
    {
        var (blend, accent) = SplitAccent(voice);
        if (accent is not null && !Accents.Contains(accent)) return null;
        voice = blend;
        if (!VoicePattern().IsMatch(voice)) return null;
        var parts = voice.Split('+');
        if (parts.Length > 4) return null;
        var ids = new List<string>();
        foreach (var part in parts)
        {
            var m = BlendPart().Match(part);
            if (!m.Success) return null;
            if (m.Groups[2].Success && double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture) <= 0) return null;
            ids.Add(m.Groups[1].Value);
        }
        return ids;
    }

    public static void MapNarrationApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapApi("/api/tts");
        api.MapGet("/", async (NarrationService narration, CancellationToken ct) => Results.Ok(await narration.StatusAsync(ct: ct)));
        api.MapPost("/speech", async (SpeechInput body, NarrationService narration, ListeningMonitor listening, CancellationToken ct) =>
        {
            var text = Spaces().Replace(body.Text ?? "", " ").Trim();
            if (text.Length == 0) return Results.BadRequest(new { error = "Nothing to read." });
            if (text.Length > NarrationService.MaxTextLength) return Results.BadRequest(new { error = $"Send at most {NarrationService.MaxTextLength} characters at a time." });
            if (await narration.KokoroUrlAsync() is null) return Results.Problem("Server narration isn't set up.", statusCode: 503);

            var voice = string.IsNullOrWhiteSpace(body.Voice) ? await narration.DefaultVoiceAsync() : body.Voice.Trim();
            // A blend of voices ("af_heart(7)+af_bella(3)") is fine as long as none of them is turned off.
            if (BlendVoices(voice) is not { } parts) return Results.BadRequest(new { error = "Unknown voice." });
            var hidden = await narration.HiddenVoicesAsync();
            if (hidden.Contains(SplitAccent(voice).Voice) || parts.Any(hidden.Contains)) return Results.BadRequest(new { error = "That voice is turned off on this server." });
            listening.Heard();
            try
            {
                var path = await narration.SpeechFileAsync(text, voice, ct);
                return Results.File(path, "audio/mpeg", enableRangeProcessing: true);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                return Results.Problem("The narration server didn't answer. Try again, or switch to a voice on this device.", statusCode: 502);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // The reader moved on and dropped the request; the clip still finishes and is cached.
                return Results.Empty;
            }
        });

        var admin = app.MapGroup("/api/admin/tts")
            .RequireAuthorization(AuthSetup.AdminPolicy)
            .AddEndpointFilter<CookieAntiforgeryFilter>()
            .DisableAntiforgery();
        admin.MapGet("/", async (NarrationService narration, ServerSettings settings) =>
        {
            var (files, bytes) = narration.CacheSize();
            return Results.Ok(new
            {
                kokoroUrl = (await narration.KokoroUrlAsync())?.ToString().TrimEnd('/'),
                defaultVoice = await narration.DefaultVoiceAsync(),
                cacheFiles = files,
                cacheBytes = bytes,
            });
        });
        admin.MapPut("/", async (TtsSettingsInput body, NarrationService narration, ServerSettings settings, ActivityLog activity) =>
        {
            if (body.KokoroUrl is not null)
            {
                var url = body.KokoroUrl.Trim();
                if (url.Length > 0 && !(Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"))
                    return Results.BadRequest(new { error = "Enter the Kokoro address, like http://kokoro:8880." });
                // An empty value turns server narration off, overriding appsettings.
                await settings.SetAsync(NarrationService.KokoroUrlKey, url);
                await activity.AdminAsync(url.Length == 0 ? "Turned server narration off" : $"Set the Kokoro address to {url}");
            }
            if (body.DefaultVoice is not null)
            {
                var voice = body.DefaultVoice.Trim();
                if (voice.Length > 0 && !VoicePattern().IsMatch(voice)) return Results.BadRequest(new { error = "Unknown voice." });
                await settings.SetAsync(NarrationService.DefaultVoiceKey, voice.Length == 0 ? null : voice);
                await activity.AdminAsync($"Set the default voice to {voice}");
            }
            if (body.HiddenVoices is not null)
            {
                if (body.HiddenVoices.Count > 2000 || body.HiddenVoices.Any(v => !VoicePattern().IsMatch(v))) return Results.BadRequest(new { error = "Unknown voice." });
                await narration.SetHiddenVoicesAsync(body.HiddenVoices);
                await activity.AdminAsync($"Changed which voices readers can use ({body.HiddenVoices.Count} hidden)");
            }
            return Results.Ok(await narration.StatusAsync(fresh: true, all: true));
        });
        admin.MapPost("/test", async (NarrationService narration) => Results.Ok(await narration.StatusAsync(fresh: true, all: true)));
        admin.MapDelete("/cache", (NarrationService narration) => { narration.ClearCache(); return Results.NoContent(); });
    }
}
