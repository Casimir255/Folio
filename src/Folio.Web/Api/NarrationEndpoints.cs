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

    public static void MapNarrationApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapApi("/api/tts");
        api.MapGet("/", async (NarrationService narration, CancellationToken ct) => Results.Ok(await narration.StatusAsync(ct: ct)));
        api.MapPost("/speech", async (SpeechInput body, NarrationService narration, CancellationToken ct) =>
        {
            var text = Spaces().Replace(body.Text ?? "", " ").Trim();
            if (text.Length == 0) return Results.BadRequest(new { error = "Nothing to read." });
            if (text.Length > NarrationService.MaxTextLength) return Results.BadRequest(new { error = $"Send at most {NarrationService.MaxTextLength} characters at a time." });
            if (await narration.KokoroUrlAsync() is null) return Results.Problem("Server narration isn't set up.", statusCode: 503);

            var voice = string.IsNullOrWhiteSpace(body.Voice) ? await narration.DefaultVoiceAsync() : body.Voice.Trim();
            if (!VoicePattern().IsMatch(voice)) return Results.BadRequest(new { error = "Unknown voice." });
            if ((await narration.HiddenVoicesAsync()).Contains(voice)) return Results.BadRequest(new { error = "That voice is turned off on this server." });
            try
            {
                var path = await narration.SpeechFileAsync(text, voice, ct);
                return Results.File(path, "audio/mpeg", enableRangeProcessing: true);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                return Results.Problem("The narration server didn't answer. Try again, or switch to a voice on this device.", statusCode: 502);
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
        admin.MapPut("/", async (TtsSettingsInput body, NarrationService narration, ServerSettings settings) =>
        {
            if (body.KokoroUrl is not null)
            {
                var url = body.KokoroUrl.Trim();
                if (url.Length > 0 && !(Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"))
                    return Results.BadRequest(new { error = "Enter the Kokoro address, like http://kokoro:8880." });
                // An empty value turns server narration off, overriding appsettings.
                await settings.SetAsync(NarrationService.KokoroUrlKey, url);
            }
            if (body.DefaultVoice is not null)
            {
                var voice = body.DefaultVoice.Trim();
                if (voice.Length > 0 && !VoicePattern().IsMatch(voice)) return Results.BadRequest(new { error = "Unknown voice." });
                await settings.SetAsync(NarrationService.DefaultVoiceKey, voice.Length == 0 ? null : voice);
            }
            if (body.HiddenVoices is not null)
            {
                if (body.HiddenVoices.Count > 2000 || body.HiddenVoices.Any(v => !VoicePattern().IsMatch(v))) return Results.BadRequest(new { error = "Unknown voice." });
                await narration.SetHiddenVoicesAsync(body.HiddenVoices);
            }
            return Results.Ok(await narration.StatusAsync(fresh: true, all: true));
        });
        admin.MapPost("/test", async (NarrationService narration) => Results.Ok(await narration.StatusAsync(fresh: true, all: true)));
        admin.MapDelete("/cache", (NarrationService narration) => { narration.ClearCache(); return Results.NoContent(); });
    }
}
