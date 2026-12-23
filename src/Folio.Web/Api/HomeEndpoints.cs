using System.Security.Claims;
using Folio.Web.Services;

namespace Folio.Web.Api;

/// <summary>The home page's rows, for the website and other clients.</summary>
public static class HomeEndpoints
{
    public record HomeInput(List<HomeRowChoice>? Rows);

    public static void MapHomeApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapApi("/api");
        api.MapGet("/home", async (ClaimsPrincipal user, HomePage home, CancellationToken ct) =>
        {
            var (rows, choices, _, _) = await home.LoadAsync(user.UserId(), ct);
            return Results.Ok(new { rows, choices });
        });
        // The whole list, in order. Rows that don't exist are left out; built-in rows left out come back at the end.
        api.MapPut("/me/home", async (HomeInput body, ClaimsPrincipal user, HomePage home) =>
        {
            if (body.Rows is null || body.Rows.Count > 500 || body.Rows.Any(r => r?.Key is null)) return Results.BadRequest(new { error = "Send the rows you want, in order." });
            await home.SaveAsync(user.UserId(), body.Rows);
            return Results.NoContent();
        });
    }
}
