using System.Security.Claims;
using System.Text.Json;
using Folio.Web.Data;
using Folio.Web.Domain;
using Microsoft.EntityFrameworkCore;

namespace Folio.Web.Api;

/// <summary>
/// Character voices for a book, per reader. The browser owns the shape of the settings
/// (narrator, dialogue voice, voice per character, speaker fixes); the server keeps them as JSON.
/// </summary>
public static class CastEndpoints
{
    public const int MaxBytes = 256 * 1024;

    public static void MapCastApi(this IEndpointRouteBuilder app)
    {
        // Your own listening defaults, kept on the server so they follow you to any device and sign-in.
        var me = app.MapApi("/api/me");
        me.MapGet("/listen", async (ClaimsPrincipal user, ApplicationDbContext db) =>
        {
            var userId = user.UserId();
            var json = await db.UserPreferences.Where(p => p.UserId == userId).Select(p => p.ListenJson).FirstOrDefaultAsync();
            return Results.Content(json ?? "{}", "application/json");
        });
        me.MapPut("/listen", async (HttpRequest request, ClaimsPrincipal user, ApplicationDbContext db) =>
        {
            var (body, problem) = await ReadObjectAsync(request, 16 * 1024);
            if (problem is not null) return problem;
            var userId = user.UserId();
            var pref = await db.UserPreferences.FirstOrDefaultAsync(p => p.UserId == userId);
            if (pref is null) db.UserPreferences.Add(pref = new UserPreference { UserId = userId });
            pref.ListenJson = body;
            await db.SaveChangesAsync();
            return Results.NoContent();
        });

        var api = app.MapApi("/api/books");
        api.MapGet("/{id:guid}/cast", async (Guid id, ClaimsPrincipal user, ApplicationDbContext db) =>
        {
            var userId = user.UserId();
            if (!await db.Books.AnyAsync(b => b.Id == id && (b.OwnerId == userId || b.Shared))) return Results.NotFound();
            var json = await db.BookCasts.Where(c => c.UserId == userId && c.BookId == id).Select(c => c.Json).FirstOrDefaultAsync();
            return Results.Content(json ?? "{}", "application/json");
        });

        api.MapPut("/{id:guid}/cast", async (Guid id, HttpRequest request, ClaimsPrincipal user, ApplicationDbContext db) =>
        {
            var userId = user.UserId();
            if (!await db.Books.AnyAsync(b => b.Id == id && (b.OwnerId == userId || b.Shared))) return Results.NotFound();
            var (body, problem) = await ReadObjectAsync(request, MaxBytes);
            if (problem is not null) return problem;

            var cast = await db.BookCasts.FirstOrDefaultAsync(c => c.UserId == userId && c.BookId == id);
            if (cast is null) db.BookCasts.Add(cast = new BookCast { UserId = userId, BookId = id, Json = body! });
            cast.Json = body!;
            cast.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            return Results.NoContent();
        });
    }

    /// <summary>Reads a JSON object from the body, refusing anything else or anything too big.</summary>
    internal static async Task<(string? Body, IResult? Problem)> ReadObjectAsync(HttpRequest request, int maxBytes)
    {
        var tooBig = Results.BadRequest(new { error = "Too many settings." });
        if (request.ContentLength > maxBytes) return (null, tooBig);
        using var reader = new StreamReader(request.Body);
        var body = await reader.ReadToEndAsync();
        if (body.Length > maxBytes) return (null, tooBig);
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, Results.BadRequest(new { error = "Send a JSON object." }));
        }
        catch (JsonException) { return (null, Results.BadRequest(new { error = "Send a JSON object." })); }
        return (body, null);
    }
}
