using System.Security.Claims;
using Folio.Web.Services;

namespace Folio.Web.Api;

public static class StatsEndpoints
{
    /// <summary>Cookie the web app sets to the browser's IANA time zone, so "today" and streaks match the reader's day.</summary>
    public const string TimeZoneCookie = "folio.tz";

    public static void MapStatsApi(this IEndpointRouteBuilder app)
    {
        var books = app.MapApi("/api/books");
        books.MapPost("/{id:guid}/activity", async (Guid id, ActivityInput body, ClaimsPrincipal user, StatsService stats) =>
            await stats.RecordAsync(user.UserId(), id, body) ? Results.NoContent() : Results.NotFound());

        var api = app.MapApi("/api/stats");
        api.MapGet("/", async (int? year, string? tz, HttpRequest request, ClaimsPrincipal user, StatsService stats) =>
            Results.Ok(await stats.GetAsync(user.UserId(), year, StatsService.Zone(tz ?? request.Cookies[TimeZoneCookie]))));
        api.MapPut("/goal", async (GoalInput body, ClaimsPrincipal user, StatsService stats) =>
        {
            if (body.YearlyGoal is < 0 or > 1000) return Results.BadRequest(new { error = "Pick a goal between 1 and 1000 books." });
            await stats.SetGoalAsync(user.UserId(), body.YearlyGoal);
            return Results.Ok(new { yearlyGoal = await stats.GoalAsync(user.UserId()) });
        });
    }
}
