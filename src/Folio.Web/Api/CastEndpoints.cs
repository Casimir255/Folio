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
            if (request.ContentLength > MaxBytes) return Results.BadRequest(new { error = "Too many character settings." });

            using var reader = new StreamReader(request.Body);
            var body = await reader.ReadToEndAsync();
            if (body.Length > MaxBytes) return Results.BadRequest(new { error = "Too many character settings." });
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return Results.BadRequest(new { error = "Send a JSON object." });
            }
            catch (JsonException) { return Results.BadRequest(new { error = "Send a JSON object." }); }

            var cast = await db.BookCasts.FirstOrDefaultAsync(c => c.UserId == userId && c.BookId == id);
            if (cast is null) db.BookCasts.Add(cast = new BookCast { UserId = userId, BookId = id, Json = body });
            cast.Json = body;
            cast.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
            return Results.NoContent();
        });
    }
}
