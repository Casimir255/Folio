using System.Security.Claims;
using System.Text.Json;
using Folio.Web.Services;

namespace Folio.Web.Api;

/// <summary>The library by series and by author. Names go in the query, because they can hold slashes.</summary>
public static class SeriesEndpoints
{
    public record SeriesName(string? Name);

    public static void MapSeriesApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapApi("/api");
        api.MapGet("/series", async (string? name, ClaimsPrincipal user, SeriesService series) =>
            name is null ? Results.Ok(await series.ListAsync(user.UserId()))
                : await series.GetAsync(user.UserId(), name) is { } one ? Results.Ok(one) : Results.NotFound());
        api.MapGet("/authors", async (ClaimsPrincipal user, SeriesService series) => Results.Ok(await series.AuthorsAsync(user.UserId())));

        // Only when someone asks: this sends the series' name and first author to Open Library.
        api.MapPost("/series/check", async (SeriesName body, ClaimsPrincipal user, SeriesService series, CancellationToken ct) =>
        {
            if (Text.Clean(body.Name) is not { } name) return Results.BadRequest(new { error = "Which series?" });
            try
            {
                return await series.CheckAsync(user.UserId(), name, ct) is { } view ? Results.Ok(view) : Results.NotFound();
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException || ex is TaskCanceledException && !ct.IsCancellationRequested)
            {
                return Results.Json(new { error = "Open Library didn't answer. Try again in a minute." }, statusCode: StatusCodes.Status502BadGateway);
            }
        });
    }
}
