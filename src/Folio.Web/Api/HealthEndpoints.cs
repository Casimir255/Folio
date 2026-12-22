using Folio.Web.Services;
using Microsoft.AspNetCore.Http.Features;

namespace Folio.Web.Api;

/// <summary>Server health and restoring backups, for admins.</summary>
public static class HealthEndpoints
{
    public static void MapHealthApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/admin")
            .RequireAuthorization(AuthSetup.AdminPolicy)
            .AddEndpointFilter<CookieAntiforgeryFilter>()
            .DisableAntiforgery();

        api.MapGet("/health", async (HealthService health, CancellationToken ct) => Results.Ok(await health.ReportAsync(ct)));
        api.MapDelete("/health/problems", (RecentProblems problems) => { problems.Clear(); return Results.NoContent(); });

        api.MapPost("/backups/{name}/restore", async (string name, BackupService backups, RestoreService restore, ActivityLog activity) =>
            backups.PathFor(name) is { } path ? await RestoreAsync(restore, activity, path, $"Restored the backup {name}") : Results.NotFound());

        // A backup from somewhere else: the file itself is the request body.
        api.MapPost("/restore", async (HttpContext http, RestoreService restore, ActivityLog activity) =>
        {
            // A full backup holds every book, so the usual upload limit doesn't fit. Only admins get here.
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = null;
            var temp = Path.Combine(Path.GetTempPath(), $"folio-upload-{Guid.NewGuid():N}.tmp");
            try
            {
                await using (var file = File.Create(temp)) await http.Request.Body.CopyToAsync(file, http.RequestAborted);
                return await RestoreAsync(restore, activity, temp, "Restored a backup from a file");
            }
            finally { File.Delete(temp); }
        });
    }

    private static async Task<IResult> RestoreAsync(RestoreService restore, ActivityLog activity, string path, string what)
    {
        try
        {
            var result = await restore.RestoreAsync(path, CancellationToken.None);
            await activity.AdminAsync(what);   // after, or the restored database wouldn't have it
            return Results.Ok(result);
        }
        catch (RestoreException e) { return Results.BadRequest(new { error = e.Message }); }
    }
}
