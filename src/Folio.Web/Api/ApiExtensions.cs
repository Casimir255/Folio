using System.Security.Claims;

namespace Folio.Web.Api;

public static class ApiExtensions
{
    /// <summary>A route group that needs a signed-in user and checks CSRF on cookie-authenticated writes.</summary>
    public static RouteGroupBuilder MapApi(this IEndpointRouteBuilder app, string prefix) =>
        app.MapGroup(prefix)
            .RequireAuthorization(AuthSetup.ApiPolicy)
            .AddEndpointFilter<CookieAntiforgeryFilter>()
            .DisableAntiforgery(); // validated by CookieAntiforgeryFilter, which lets bearer-token clients through

    public static string UserId(this ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException("No user id.");

    public static void MapFolioApi(this IEndpointRouteBuilder app)
    {
        app.MapBookApi();
        app.MapShelfApi();
        app.MapAnnotationApi();
        app.MapLibraryApi();
        app.MapStatsApi();
        app.MapNarrationApi();
        app.MapCastApi();
        app.MapReaderApi();
        app.MapSeriesApi();
        app.MapHomeApi();
        app.MapJobApi();
        app.MapListenAiApi();
        app.MapStoryApi();
        app.MapLibraryAiApi();
        app.MapSettingsApi();
        app.MapHealthApi();
    }
}
