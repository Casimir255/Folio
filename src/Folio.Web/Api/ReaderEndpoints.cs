using System.Security.Claims;
using Folio.Web.Data;
using Folio.Web.Domain;
using Folio.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Api;

/// <summary>
/// How a person likes their pages: saved presets, the look a new device starts with, and their own fonts.
/// The browser owns the shape of the settings; the server keeps them as JSON.
/// </summary>
public static class ReaderEndpoints
{
    public static void MapReaderApi(this IEndpointRouteBuilder app)
    {
        var me = app.MapApi("/api/me");
        me.MapGet("/reader", async (ClaimsPrincipal user, ApplicationDbContext db) =>
        {
            var userId = user.UserId();
            var json = await db.UserPreferences.Where(p => p.UserId == userId).Select(p => p.ReaderJson).FirstOrDefaultAsync();
            return Results.Content(json ?? "{}", "application/json");
        });
        me.MapPut("/reader", async (HttpRequest request, ClaimsPrincipal user, ApplicationDbContext db) =>
        {
            var (body, problem) = await CastEndpoints.ReadObjectAsync(request, 64 * 1024);
            if (problem is not null) return problem;
            var userId = user.UserId();
            var pref = await db.UserPreferences.FirstOrDefaultAsync(p => p.UserId == userId);
            if (pref is null) db.UserPreferences.Add(pref = new UserPreference { UserId = userId });
            pref.ReaderJson = body;
            await db.SaveChangesAsync();
            return Results.NoContent();
        });

        me.MapGet("/fonts", async (ClaimsPrincipal user, ReaderFonts fonts) => Results.Ok(await fonts.ListAsync(user.UserId())));
        // Send the font file as the request body, with its name in ?name=.
        me.MapPost("/fonts", async (string? name, HttpRequest request, ClaimsPrincipal user, ReaderFonts fonts, CancellationToken ct) =>
        {
            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await request.Body.ReadAsync(buffer, ct)) > 0)
            {
                ms.Write(buffer, 0, read);
                if (ms.Length > ReaderFonts.MaxBytes) break;
            }
            var (font, error) = await fonts.AddAsync(user.UserId(), name ?? "", ms.ToArray(), ct);
            return font is null ? Results.BadRequest(new { error }) : Results.Ok(font);
        });
        me.MapGet("/fonts/{id:guid}", async (Guid id, ClaimsPrincipal user, ReaderFonts fonts, HttpContext http) =>
        {
            if (await fonts.FileAsync(user.UserId(), id) is not { } file) return Results.NotFound();
            http.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
            return Results.File(file.Path, file.ContentType);
        });
        me.MapDelete("/fonts/{id:guid}", async (Guid id, ClaimsPrincipal user, ReaderFonts fonts) =>
            await fonts.RemoveAsync(user.UserId(), id) ? Results.NoContent() : Results.NotFound());
    }
}
